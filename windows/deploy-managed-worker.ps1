[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$BuildOutput='',
    [switch]$SkipBuild,
    [switch]$StageOnly,
    # Default: elevated %ProgramData%\Etch\receipts[\instances\<id>]\managed-worker-reload.json (admin-only), otherwise C:\Etch\evidence\... or the instance folder
    [string]$EvidencePath='',
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId='default',
    # DEV ONLY: when elevated, build and run scripts from a SourceRoot a non-admin can change. Prints a warning.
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
if(-not $BuildOutput){$BuildOutput=Join-Path $SourceRoot 'native\managed-plugin\src\Etch.Plugin\bin\Release\net8.0-windows'}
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
$params=@{expected_sha256=$hash}|ConvertTo-Json -Compress
$response=& (Join-Path $SourceRoot 'windows\invoke-managed-action.ps1') -Action system.worker.reload -ParamsJson $params -InstanceId $InstanceId -ConfigPath (Join-Path $configRoot 'server.json') -OutputPath $EvidencePath|ConvertFrom-Json
if($response.status-ne 'succeeded'){throw "Worker reload action failed: $($response.error.code) $($response.error.message)"}
$response|ConvertTo-Json -Depth 100
