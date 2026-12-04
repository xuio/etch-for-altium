[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$Executable='C:\Program Files\Altium\AD26\X2.EXE',
    [string]$TaskName='EtchPluginLaunch',
    [string]$MarkerRoot='C:\ProgramData\Etch\Plugin',
    [string]$BaseUri='http://127.0.0.1:8766',
    [int]$WaitSeconds=90,
    [int]$Attempts=2,
    [int]$MaximumWatchdogRestarts=3,
    [switch]$ForceClose,
    # The Windows account that runs Altium. Without it: the runtime_user of an admin-owned install receipt, else the
    # only desktop user; several candidates are refused (never the lowest session's owner).
    [string]$RuntimeUser=''
)
$ErrorActionPreference='Stop'
# >>> etch-nofollow (the same block in every script that writes while elevated; a test keeps the copies identical)
# An elevated write never goes through a link that the runtime user (Modify on C:\Etch and %ProgramData%\Etch\Plugin)
# planted: the target and every ancestor up to the drive root must not be a junction, symbolic link or other reparse
# point (checked before and after), missing folders are created one level at a time and checked, and a file is only
# ever created new (CreateNew, never opened through an existing name) and then moved over the old one.
function Get-EtchPathAttributes([string]$Path){try{[IO.File]::GetAttributes($Path)}catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException]{$null}}
function Assert-EtchNoLink([string]$Path){
    $full=[IO.Path]::GetFullPath($Path);$p=$full
    while($p){
        $attributes=Get-EtchPathAttributes $p
        if($null -ne $attributes -and ($attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Refusing ${full}: $p is a junction, symbolic link or other reparse point; nothing was written there."}
        $p=[IO.Path]::GetDirectoryName($p)
    }
    $full
}
function New-EtchDirectoryNoLink([string]$Path){
    $full=Assert-EtchNoLink $Path;$missing=@();$p=$full
    while($p -and $null -eq (Get-EtchPathAttributes $p)){$missing=@($p)+$missing;$p=[IO.Path]::GetDirectoryName($p)}
    foreach($folder in $missing){$null=[IO.Directory]::CreateDirectory($folder);$null=Assert-EtchNoLink $folder}
    if(-not ((Get-EtchPathAttributes $full) -band [IO.FileAttributes]::Directory)){throw "Refusing ${full}: it is not a folder."}
    $full
}
function New-EtchFileNoFollow([string]$Path,[byte[]]$Bytes){
    $full=Assert-EtchNoLink $Path
    $stream=[IO.File]::Open($full,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{if($Bytes.Length -gt 0){$stream.Write($Bytes,0,$Bytes.Length)}}finally{$stream.Dispose()}
    Assert-EtchNoLink $full
}
# The final move is MoveFileEx (a rename): it replaces a link itself, never its target, and fails on a folder or
# junction. File.Replace (ReplaceFileW) and Move-Item -Force are never used on a runtime-user-writable path: the first
# follows a planted link, the second moves the file into a planted folder or junction.
if(-not ('EtchNoFollow.Native' -as [type])){Add-Type -Namespace EtchNoFollow -Name Native -MemberDefinition '[DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern bool MoveFileExW(string existingFileName,string newFileName,int flags);'}
function Move-EtchFileNoFollow([string]$Source,[string]$Destination){
    $full=Assert-EtchNoLink $Destination;$null=Assert-EtchNoLink $Source
    $attributes=Get-EtchPathAttributes $full
    if($null -ne $attributes -and ($attributes -band [IO.FileAttributes]::Directory)){throw "Refusing ${full}: it is a folder; nothing was written there."}
    # MOVEFILE_REPLACE_EXISTING (1) | MOVEFILE_WRITE_THROUGH (8); no MOVEFILE_COPY_ALLOWED, so it stays a same-volume rename.
    if(-not [EtchNoFollow.Native]::MoveFileExW($Source,$full,9)){
        $code=[Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [IO.IOException]::new("Could not move $Source over ${full}: "+([ComponentModel.Win32Exception]::new($code)).Message,$code)
    }
    Assert-EtchNoLink $full
}
function Write-EtchFileNoFollow([string]$Path,[byte[]]$Bytes,[switch]$KeepExisting){
    $full=Assert-EtchNoLink $Path
    $folder=New-EtchDirectoryNoLink ([IO.Path]::GetDirectoryName($full))
    if($KeepExisting -and $null -ne (Get-EtchPathAttributes $full)){return $full}
    $temporary=Join-Path $folder ('.etch-'+[Guid]::NewGuid().ToString('N')+'.tmp')
    $null=New-EtchFileNoFollow $temporary $Bytes
    try{$null=Move-EtchFileNoFollow $temporary $full}
    finally{if($null -ne (Get-EtchPathAttributes $temporary)){[IO.File]::Delete($temporary)}}
    Assert-EtchNoLink $full
}
function Write-EtchTextNoFollow([string]$Path,[string]$Text){Write-EtchFileNoFollow $Path ([Text.UTF8Encoding]::new($false).GetBytes($Text))}
function Copy-EtchFileNoFollow([string]$Source,[string]$Destination){Write-EtchFileNoFollow $Destination ([IO.File]::ReadAllBytes($Source))}
# <<< etch-nofollow
if(-not(Test-Path -LiteralPath $Executable)){throw "Altium executable not found: $Executable"}
function Resolve-AltiumUser([string]$Requested){
    if($Requested){return $Requested}
    $etch=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'
    $receipts=@(Join-Path $etch 'receipts\managed-plugin-install.json')
    $activePath=Join-Path $etch 'active.json'
    if(Test-Path -LiteralPath $activePath){$plugin=[string](Get-Content -Raw -LiteralPath $activePath|ConvertFrom-Json).plugin_receipt;if($plugin){$receipts+=$plugin}}
    foreach($receiptPath in $receipts){
        if(-not(Test-Path -LiteralPath $receiptPath)){continue}
        $owner=(Get-Acl -LiteralPath $receiptPath).GetOwner([Security.Principal.SecurityIdentifier]).Value
        $fromReceipt=[string](Get-Content -Raw -LiteralPath $receiptPath|ConvertFrom-Json).runtime_user
        if($fromReceipt -and @('S-1-5-18','S-1-5-32-544') -contains $owner){return $fromReceipt}
    }
    $users=@(Get-Process -Name explorer -IncludeUserName -ErrorAction SilentlyContinue|Where-Object UserName|ForEach-Object UserName|Sort-Object -Unique)
    if($users.Count -ne 1){throw "Pass -RuntimeUser <DOMAIN\user>, the account that runs Altium ($(if($users.Count){'several desktop users: '+($users -join ', ')}else{'no desktop user found'}))."}
    return $users[0]
}
$user=Resolve-AltiumUser $RuntimeUser
function Get-Sid([string]$Name){try{([Security.Principal.NTAccount]$Name).Translate([Security.Principal.SecurityIdentifier]).Value}catch{$Name}}
$userSid=Get-Sid $user
$sessions=@(Get-Process -Name explorer -IncludeUserName -ErrorAction SilentlyContinue|Where-Object{$_.UserName -and (Get-Sid $_.UserName) -eq $userSid}|ForEach-Object SessionId|Sort-Object -Unique)
if($sessions.Count -ne 1){throw "$user needs exactly one unlocked interactive desktop session to run Altium (found $($sessions.Count))."}
$activeSession=$sessions[0]

function Stop-Altium {
    # etch setup may run this elevated: the marker is created new, never through a link (etch-nofollow).
    $null=Write-EtchFileNoFollow 'C:\Etch\evidence\managed-watchdog\planned-stop.requested' ([byte[]]@()) -KeepExisting
    $processes=@(Get-Process -Name X2 -ErrorAction SilentlyContinue)
    foreach($process in $processes){if(-not $ForceClose){[void]$process.CloseMainWindow()}}
    if($processes -and -not $ForceClose){try{$processes|Wait-Process -Timeout 10 -ErrorAction Stop}catch{}}
    $remaining=@(Get-Process -Name X2 -ErrorAction SilentlyContinue)
    if($remaining){$remaining|Stop-Process -Force; $remaining|Wait-Process -Timeout 20 -ErrorAction SilentlyContinue}
    $deadline=(Get-Date).AddSeconds(20)
    while((Get-Process -Name X2 -ErrorAction SilentlyContinue) -and (Get-Date)-lt $deadline){Start-Sleep -Milliseconds 250}
    if(Get-Process -Name X2 -ErrorAction SilentlyContinue){throw 'X2.exe did not exit before managed restart.'}
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    $taskDeadline=(Get-Date).AddSeconds(10)
    while((Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue).State -eq 'Running' -and (Get-Date)-lt $taskDeadline){Start-Sleep -Milliseconds 250}
    if(-not$processes){Remove-Item -LiteralPath (Join-Path $watchdogStateRoot 'planned-stop.requested') -Force -ErrorAction SilentlyContinue}
}
function Read-Marker([string]$Name){
    $path=Join-Path $MarkerRoot $Name
    if(-not(Test-Path -LiteralPath $path)){return $null}
    try{return Get-Content -LiteralPath $path -Raw|ConvertFrom-Json}catch{return $null}
}

for($attempt=1;$attempt -le $Attempts;$attempt++){
    Stop-Altium
    foreach($name in @('loaded.txt','http-listening.txt','http-start-error.txt')){$path=Join-Path $MarkerRoot $name;if(Test-Path -LiteralPath $path){Remove-Item -LiteralPath $path -Force}}
    $watchdog=Join-Path $SourceRoot 'windows\run-managed-altium-watchdog.ps1'
    if(-not(Test-Path -LiteralPath $watchdog)){throw "Managed watchdog not found: $watchdog"}
    $watchdogArguments='-NoProfile -ExecutionPolicy Bypass -File "{0}" -Executable "{1}" -BaseUri "{2}" -MaximumRestarts {3} -StateRoot "C:\Etch\evidence\managed-watchdog"' -f $watchdog,$Executable,$BaseUri,$MaximumWatchdogRestarts
    $action=New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $watchdogArguments
    $trigger=New-ScheduledTaskTrigger -AtLogOn -User $user
    $principal=New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    # This task owns the interactive Altium process for the lifetime of the
    # automation session. A finite task execution limit silently terminates X2
    # even while the managed HTTP endpoint is healthy (Task Scheduler result
    # 0x41306), so explicitly disable the limit.
    $settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'Interactive Altium automation host with bounded crash recovery; starts at user logon and is safe to invoke on demand.' -Force|Out-Null
    Start-ScheduledTask -TaskName $TaskName
    $deadline=(Get-Date).AddSeconds($WaitSeconds)
    do{
        $process=Get-Process -Name X2 -ErrorAction SilentlyContinue|Where-Object SessionId -eq $activeSession|Select-Object -First 1
        $loaded=Read-Marker 'loaded.txt';$listener=Read-Marker 'http-listening.txt'
        $health=$null;try{$health=Invoke-RestMethod -Uri "$BaseUri/v1/health" -TimeoutSec 2}catch{}
        if($process -and $loaded.process_id -eq $process.Id -and $listener.process_id -eq $process.Id -and $health.process_id -eq $process.Id){
            [ordered]@{schema='org.etch.altium-managed-start';version='1.0.0';status='pass';attempt=$attempt;process_id=$process.Id;session_id=$process.SessionId;responding=$process.Responding;health=$health;loaded=$loaded;listener=$listener}|ConvertTo-Json -Depth 8
            exit 0
        }
        Start-Sleep -Milliseconds 500
    }while((Get-Date)-lt $deadline)
}
$diagnostics=[ordered]@{schema='org.etch.altium-managed-start';version='1.0.0';status='fail';active_session=$activeSession;processes=@(Get-Process -Name X2 -ErrorAction SilentlyContinue|Select Id,SessionId,Responding,StartTime);loaded=(Read-Marker 'loaded.txt');listener=(Read-Marker 'http-listening.txt');start_error=$(if(Test-Path (Join-Path $MarkerRoot 'http-start-error.txt')){Get-Content (Join-Path $MarkerRoot 'http-start-error.txt') -Raw}else{$null});task=(Get-ScheduledTaskInfo -TaskName $TaskName|Select LastRunTime,LastTaskResult)}
$diagnostics|ConvertTo-Json -Depth 8
throw "Managed Altium did not become ready after $Attempts attempts."
