[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    # Default %ProgramData%\Etch\receipts\managed-plugin-install-run.json: admin-only, never C:\Etch (runtime-user writable).
    [string]$ResultPath='',
    [string]$LaunchTaskName='EtchPluginLaunch',
    [switch]$ForceClose,
    # DEV ONLY: run install-plugin.ps1 (elevated) from a SourceRoot that a non-admin can change. Prints a warning.
    [switch]$AllowWritableSourceRoot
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
# install-plugin.ps1 runs elevated from SourceRoot: refuse a tree a non-admin could swap before or while it runs.
$writable=@(Get-EtchNonAdminWriters $SourceRoot)
if($writable.Count -gt 0){
    if(-not $AllowWritableSourceRoot){throw "Refusing SourceRoot ${SourceRoot}: a non-admin can change it ($($writable -join '; ')). Install from an admin-only folder (install-release.ps1 does), or pass -AllowWritableSourceRoot on a dev host."}
    Write-Warning "DEV: -AllowWritableSourceRoot: running install-plugin.ps1 elevated from $SourceRoot, which a non-admin can change ($($writable -join '; ')). Anyone who can write there runs code as administrator."
}
if(-not $ResultPath){$ResultPath=Join-Path (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\receipts') 'managed-plugin-install-run.json'}
$result=[ordered]@{schema='org.etch.altium-managed-plugin-install-run';version='1.0.0';started_utc=(Get-Date).ToUniversalTime().ToString('o');status='running';output=$null;error=$null}
try {
    $processes=@(Get-Process -Name X2 -ErrorAction SilentlyContinue)
    if($processes -and -not $ForceClose){throw 'Altium is running; use -ForceClose for an authorized controlled reinstall.'}
    if($ForceClose){$null=Write-EtchFileNoFollow 'C:\Etch\evidence\managed-watchdog\planned-stop.requested' ([byte[]]@()) -KeepExisting;Stop-ScheduledTask -TaskName $LaunchTaskName -ErrorAction SilentlyContinue}
    if($processes){$processes|Stop-Process -Force; $processes|Wait-Process -Timeout 20 -ErrorAction SilentlyContinue}
    $deadline=(Get-Date).AddSeconds(20)
    while((Get-Process -Name X2 -ErrorAction SilentlyContinue) -and (Get-Date)-lt $deadline){Start-Sleep -Milliseconds 250}
    if(Get-Process -Name X2 -ErrorAction SilentlyContinue){throw 'Altium did not remain stopped before plugin installation.'}
    $output=& (Join-Path $SourceRoot 'windows\install-plugin.ps1') -SourceRoot $SourceRoot 2>&1|Out-String
    $result['status']='pass';$result['output']=$output.Trim()
} catch {
    $failure=$_
    $result['status']='fail'
    $result['error']=[ordered]@{
        message=$failure.Exception.Message
        type=$failure.Exception.GetType().FullName
        position=$failure.InvocationInfo.PositionMessage
        script_stack=$failure.ScriptStackTrace
    }
} finally {
    $result['completed_utc']=(Get-Date).ToUniversalTime().ToString('o')
    $null=Write-EtchTextNoFollow $ResultPath ($result|ConvertTo-Json -Depth 10)
    $result|ConvertTo-Json -Depth 10
}
if($result.status -ne 'pass'){exit 1}
