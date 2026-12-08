[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$BuildOutput='',
    [switch]$SkipBuild,
    # With -SkipBuild: the System folder of the Altium this instance runs. The deployed build must target its .NET
    # runtime (net8.0 for 26.10, net10.0 for 26.12). Default: the installed Altium versions, if they all agree.
    [string]$AltiumSystem='',
    [switch]$StageOnly,
    # Default: elevated %ProgramData%\Etch\receipts[\instances\<id>]\managed-worker-reload.json (admin-only), otherwise C:\Etch\evidence\... or the instance folder
    [string]$EvidencePath='',
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId='default',
    # DEV ONLY: when elevated, build and run scripts from a SourceRoot a non-admin can change. Prints a warning.
    [switch]$AllowWritableSourceRoot,
    # Dev installs only (server.json developmentWorkerReload=true): when the retained-generation budget is exhausted,
    # recycle this instance's Altium through its watchdog (which loads the staged build at start) instead of failing.
    [switch]$NoAutoRecycle,
    [ValidateRange(60,1800)][int]$RecycleTimeoutSeconds=600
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
function Test-EtchElevated{([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)}
# Who besides SYSTEM/Administrators (and this elevated account) can change the tree we are about to run elevated:
# a foreign owner, a write/delete/ACL right on the root or anything below it, a link, or (on EVERY ancestor up to the
# drive root) a foreign owner, a link, or a delete/delete-child/ACL right that would let someone rename the path away
# and put their own tree in its place. TrustedInstaller may own system ancestors such as C:\.
function Get-EtchNonAdminWriters([string]$Root){
    $admins=@('S-1-5-18','S-1-5-32-544',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
    $system=$admins+@('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $tree=[Security.AccessControl.FileSystemRights]'WriteData,AppendData,WriteAttributes,WriteExtendedAttributes,DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership'
    $ancestorRights=[Security.AccessControl.FileSystemRights]'DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership'
    $full=[IO.Path]::GetFullPath($Root)
    $items=@()
    $up=Split-Path -Parent $full
    while($up){$items+=@{item=(Get-Item -LiteralPath $up -Force);rights=$ancestorRights;owners=$system};$next=Split-Path -Parent $up;if($next -eq $up){break};$up=$next}
    $items+=@(@(Get-Item -LiteralPath $full -Force)+@(Get-ChildItem -LiteralPath $full -Recurse -Force)|ForEach-Object{@{item=$_;rights=$tree;owners=$admins}})
    @($items|ForEach-Object{
        $item=$_.item;$rights=$_.rights;$owners=$_.owners
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){"$($item.FullName): link";return}
        $acl=Get-Acl -LiteralPath $item.FullName
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if($owners -notcontains $owner){"$($item.FullName): owner $owner"}
        foreach($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
            if($rule.AccessControlType -eq 'Allow' -and ($rule.FileSystemRights -band $rights) -ne 0 -and -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and $owners -notcontains $rule.IdentityReference.Value){"$($item.FullName): $($rule.IdentityReference.Value) can change it"}
        }
    }|Select-Object -First 5)
}
# Elevated, this runs build-plugin.ps1 and invoke-managed-action.ps1 from SourceRoot: refuse a non-admin-writable tree.
if(Test-EtchElevated){
    # The refusal names the folder(s) that are actually writable (SourceRoot and/or -BuildOutput).
    $sourceWriters=@(Get-EtchNonAdminWriters $SourceRoot)
    $writable=$sourceWriters;$checked=@(if($sourceWriters.Count -gt 0){"SourceRoot $SourceRoot"})
    # An external -BuildOutput supplies the DLLs that get deployed: the same rule.
    if($BuildOutput){$outputWriters=@(Get-EtchNonAdminWriters $BuildOutput);$writable+=$outputWriters;if($outputWriters.Count -gt 0){$checked+="-BuildOutput $BuildOutput"}}
    if($writable.Count -gt 0){
        if(-not $AllowWritableSourceRoot){throw "Refusing $($checked -join ' and ') in an elevated session: a non-admin can change it ($($writable -join '; ')). Use etch-dev-reload.ps1 (private staging) or pass -AllowWritableSourceRoot on a dev host."}
        Write-Warning "DEV: -AllowWritableSourceRoot: running elevated build/reload scripts from $SourceRoot, which a non-admin can change ($($writable -join '; '))."
    }
}
if(-not $SkipBuild){& (Join-Path $SourceRoot 'windows\build-plugin.ps1') -SourceRoot $SourceRoot;if($LASTEXITCODE-ne 0){throw 'Managed build failed.'}}
# >>> etch-runtime-pick (tests/test_deploy_runtime_pick.py runs this block)
# The build compiles for the .NET runtime of the Altium it targets (AltiumRuntime.props reads the same attribute).
function Get-EtchAltiumRuntime([string]$System){
    $sdk=Join-Path $System 'Altium.SDK.dll'
    if(-not(Test-Path -LiteralPath $sdk -PathType Leaf)){return $null}
    $m=[regex]::Match([IO.File]::ReadAllText($sdk,[Text.Encoding]::GetEncoding(28591)),'\.NETCoreApp,Version=v(\d+)\.(\d+)')
    if($m.Success){"net$($m.Groups[1].Value).$($m.Groups[2].Value)"}else{'net8.0'}
}
function Resolve-EtchTargetRuntime([string]$AltiumSystem,[string]$AltiumRoot){
    if($AltiumSystem){
        $runtime=Get-EtchAltiumRuntime $AltiumSystem
        if(-not $runtime){throw "-AltiumSystem ${AltiumSystem}: Altium.SDK.dll not found."}
        return $runtime
    }
    $found=@(Get-ChildItem -LiteralPath $AltiumRoot -Directory -Filter 'AD*' -ErrorAction SilentlyContinue | ForEach-Object {
        $system=Join-Path $_.FullName 'System';$runtime=Get-EtchAltiumRuntime $system
        if($runtime){[pscustomobject]@{System=$system;Runtime=$runtime}}
    })
    $distinct=@($found | ForEach-Object { $_.Runtime } | Sort-Object -Unique)
    if($distinct.Count -eq 1){return $distinct[0]}
    if($distinct.Count -eq 0){throw "-SkipBuild: no Altium under $AltiumRoot to check the build's .NET runtime against; pass -AltiumSystem <the target Altium's System folder>."}
    throw "-SkipBuild: the installed Altium versions run on different .NET runtimes ($(($found | ForEach-Object { "$($_.System)=$($_.Runtime)" }) -join '; ')); pass -AltiumSystem <the target Altium's System folder>."
}
function Select-EtchBuildOutput([string]$ReleaseBin,[string]$BuildOutput,[bool]$SkipBuild,[string]$AltiumSystem,[string]$AltiumRoot){
    if($BuildOutput -and -not $SkipBuild){return $BuildOutput}
    if($BuildOutput){
        # An explicit folder: refuse a build for a newer runtime than the target (a net10 build does not load on .NET 8).
        $leaf=[regex]::Match((Split-Path -Leaf $BuildOutput.TrimEnd('\','/')),'^net(\d+)\.\d+-windows$')
        if($leaf.Success){
            $target=Resolve-EtchTargetRuntime $AltiumSystem $AltiumRoot
            if([int]$leaf.Groups[1].Value -gt [int]([regex]::Match($target,'\d+').Value)){throw "-SkipBuild: $BuildOutput targets a newer .NET than the target Altium ($target); it would not load. Rebuild with windows\build-plugin.ps1 -AltiumSystem <that Altium's System folder>."}
        }
        return $BuildOutput
    }
    $built=@(Get-ChildItem -LiteralPath $ReleaseBin -Directory -Filter 'net*-windows' -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll') } | Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll')).LastWriteTimeUtc } -Descending)
    if(-not $SkipBuild){
        # build-plugin.ps1 just rebuilt (--no-incremental), so the newest folder is the one it wrote.
        if($built.Count -gt 0){return $built[0].FullName}
        return (Join-Path $ReleaseBin 'net8.0-windows')
    }
    # -SkipBuild: an older build may exist for several runtimes; take the one for the target Altium, never the newest.
    $target=Resolve-EtchTargetRuntime $AltiumSystem $AltiumRoot
    $match=@($built | Where-Object { $_.Name -ieq "$target-windows" })
    $names=if($built.Count -gt 0){(@($built | ForEach-Object { $_.Name })) -join ', '}else{'none'}
    if($match.Count -eq 0){throw "-SkipBuild: no build for the target Altium's runtime $target in $ReleaseBin (found: $names). Build with windows\build-plugin.ps1 -AltiumSystem <that Altium's System folder> or drop -SkipBuild."}
    return $match[0].FullName
}
# <<< etch-runtime-pick
$BuildOutput=Select-EtchBuildOutput (Join-Path $SourceRoot 'native\managed-plugin\src\Etch.Plugin\bin\Release') $BuildOutput ([bool]$SkipBuild) $AltiumSystem 'C:\Program Files\Altium'
$source=Join-Path $BuildOutput 'Etch.Worker.dll'
if(-not(Test-Path -LiteralPath $source)){throw "Worker build output not found: $source"}
$providerSource=Join-Path $BuildOutput 'Etch.ProviderData.dll'
if(-not(Test-Path -LiteralPath $providerSource)){throw "Provider data-plane build output not found: $providerSource"}
$hash=(Get-FileHash -Algorithm SHA256 -LiteralPath $source).Hash.ToLowerInvariant()
$configRoot=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\Plugin'
if($InstanceId-ne 'default'){$configRoot=Join-Path $configRoot "instances\$InstanceId"}
if(-not(Test-Path -LiteralPath (Join-Path $configRoot 'server.json'))){throw 'Selected instance must already have its own configuration.'}
# Elevation is checked before any default is picked: an elevated run never defaults into a runtime-user-writable
# folder (C:\Etch or the Plugin tree), only into the admin-only %ProgramData%\Etch\receipts.
$elevated=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if(-not $EvidencePath){
    $EvidencePath=if($elevated){
        $receipts=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\receipts'
        if($InstanceId-ne'default'){$receipts=Join-Path $receipts "instances\$InstanceId"}
        Join-Path $receipts 'managed-worker-reload.json'
    }elseif($InstanceId-ne'default'){Join-Path $configRoot 'managed-worker-reload.json'}else{'C:\Etch\evidence\managed-worker-reload.json'}
}
# The runtime user has Modify on the Plugin tree: every write below it goes through etch-nofollow (no links, created
# new, then moved over the old file).
$current=Join-Path $configRoot 'worker\current'
$destination=Join-Path $current 'Etch.Worker.dll'
$bytes=[IO.File]::ReadAllBytes($source)
if(([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes))-replace '-','').ToLowerInvariant()-ne $hash){throw 'Staged worker hash changed during copy.'}
$null=Write-EtchFileNoFollow $destination $bytes
if((Get-FileHash -Algorithm SHA256 -LiteralPath $destination).Hash.ToLowerInvariant()-ne $hash){throw 'Deployed worker hash changed during replacement.'}
$null=Copy-EtchFileNoFollow $providerSource (Join-Path $current 'Etch.ProviderData.dll')
$pdb=Join-Path $BuildOutput 'Etch.Worker.pdb'
if(Test-Path -LiteralPath $pdb){$null=Copy-EtchFileNoFollow $pdb (Join-Path $current 'Etch.Worker.pdb')}
if($StageOnly){[ordered]@{status='staged';sha256=$hash;destination=$destination;restart_required=$true}|ConvertTo-Json;exit 0}
# Auto-recycle (dev installs only): a reload past the retained-generation budget needs a fresh X2. The staged worker
# above is what X2 loads at start, so a planned watchdog recycle IS the reload. Release installs (hot reload off) never
# get here with a recycle: the plugin refuses the reload first and nothing below restarts Altium.
$serverConfig=Get-Content -LiteralPath (Join-Path $configRoot 'server.json') -Raw|ConvertFrom-Json
$healthUri=([string]$serverConfig.prefixes[0]).TrimEnd('/')+'/v1/health'
$watchdogRoot=if($InstanceId-ne'default'){Join-Path $configRoot 'watchdog'}else{'C:\Etch\evidence\managed-watchdog'}
function Get-EtchWorkerHealth{try{Invoke-RestMethod -Uri $healthUri -Headers @{'X-Etch-Instance'=$InstanceId} -TimeoutSec 10}catch{$null}}
function Test-EtchBudgetExhausted($Job){
    if($Job.error.code-eq'WORKER_RESTART_REQUIRED'){return $true}
    $Job.error.code-eq'LIFECYCLE_PREFLIGHT_FAILED'-and(@($Job.error.details.findings|ForEach-Object{$_.code})-contains'WORKER_RELOAD_BUDGET_EXHAUSTED')
}
function Invoke-EtchWorkerRecycle([string]$Reason){
    if($serverConfig.developmentWorkerReload-ne$true){throw "Worker reload budget exhausted ($Reason) and this is not a dev install (developmentWorkerReload is not true): restart Altium."}
    $before=Get-EtchWorkerHealth
    if(-not $before -or -not $before.process_id){throw "Worker reload budget exhausted ($Reason) and the instance health cannot be read: restart Altium."}
    # The watchdog records its own process id in state.json; without a live watchdog nobody would act on the request.
    $watchdog=$null;try{$watchdog=Get-Content -LiteralPath (Join-Path $watchdogRoot 'state.json') -Raw|ConvertFrom-Json}catch{}
    if(-not $watchdog -or -not $watchdog.process_id -or -not (Get-Process -Id ([int]$watchdog.process_id) -ErrorAction SilentlyContinue)){throw "Worker reload budget exhausted ($Reason) and no watchdog runs for instance $InstanceId to recycle Altium: restart Altium."}
    $started=[DateTimeOffset]::UtcNow;$watch=[Diagnostics.Stopwatch]::StartNew()
    # The watchdog stops X2 only when /v1/ready reports idle (never mid-job) and logs a planned-recycle, which does
    # not count against its unexpected-exit restart budget.
    $null=Write-EtchFileNoFollow (Join-Path $watchdogRoot 'recycle-after-job.requested') ([byte[]]@()) -KeepExisting
    $deadline=(Get-Date).AddSeconds($RecycleTimeoutSeconds);$after=$null
    do{Start-Sleep -Seconds 3;$after=Get-EtchWorkerHealth}until(($after -and $after.process_id -and $after.process_id-ne$before.process_id -and $after.worker.ready -and $after.worker.sha256-eq$hash) -or (Get-Date)-gt$deadline)
    if(-not ($after -and $after.process_id-ne$before.process_id -and $after.worker.ready -and $after.worker.sha256-eq$hash)){throw "Auto-recycle of instance $InstanceId requested ($Reason) but X2 was not back with worker $hash after $RecycleTimeoutSeconds s; the watchdog recycles it once Altium is idle (request file $(Join-Path $watchdogRoot 'recycle-after-job.requested'))."}
    $receipt=[ordered]@{schema='org.etch.worker-auto-recycle';version='1.0.0';status='succeeded';action='system.worker.reload';instance_id=$InstanceId
        auto_recycle=[ordered]@{reason=$Reason;requested_utc=$started.ToString('o');seconds=[Math]::Round($watch.Elapsed.TotalSeconds,1);previous_process_id=$before.process_id;process_id=$after.process_id
            previous_generation=$before.worker.generation;previous_retained=$before.worker.retained_context_count;reload_budget=$before.worker.reload_budget;method='watchdog planned recycle'}
        result=[ordered]@{ready=$after.worker.ready;generation=$after.worker.generation;sha256=$after.worker.sha256;version=$after.worker.version;process_id=$after.process_id}}
    $json=$receipt|ConvertTo-Json -Depth 20
    $null=Write-EtchTextNoFollow $EvidencePath $json
    $json
}
$health=Get-EtchWorkerHealth
if(-not $NoAutoRecycle -and $health.worker.restart_required-eq$true){Invoke-EtchWorkerRecycle 'health restart_required';exit 0}
$params=@{expected_sha256=$hash}|ConvertTo-Json -Compress
$response=& (Join-Path $SourceRoot 'windows\invoke-managed-action.ps1') -Action system.worker.reload -ParamsJson $params -InstanceId $InstanceId -ConfigPath (Join-Path $configRoot 'server.json') -OutputPath $EvidencePath|ConvertFrom-Json
if($response.status-ne 'succeeded' -and -not $NoAutoRecycle -and (Test-EtchBudgetExhausted $response)){Invoke-EtchWorkerRecycle $response.error.code;exit 0}
if($response.status-ne 'succeeded'){throw "Worker reload action failed: $($response.error.code) $($response.error.message)"}
$response|ConvertTo-Json -Depth 100
