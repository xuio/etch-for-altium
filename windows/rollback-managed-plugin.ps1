[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ReceiptPath,
    [string]$OutputReceipt='C:\ProgramData\Etch\receipts\managed-plugin-rollback.json'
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
if(Get-Process -Name X2 -ErrorAction SilentlyContinue){throw 'Close Altium before rollback.'}
# This script runs elevated and copies receipt-named files, so the receipt and the backup must be files that only
# SYSTEM/Administrators can change (install-plugin.ps1 keeps them under %ProgramData%\Etch), the target must be an
# Altium ExtensionsRegistry.xml and the backup must sit in the protected backup folder.
$programData=[Environment]::GetFolderPath('CommonApplicationData')
$backupRoot=[IO.Path]::GetFullPath((Join-Path $programData 'Etch\backups\managed-plugin'))+'\'
function Assert-AdminOnlyFile([string]$Path,[string]$What){
    $item=Get-Item -LiteralPath $Path -Force
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "$What is a link: $Path"}
    $acl=Get-Acl -LiteralPath $Path
    $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if(@('S-1-5-18','S-1-5-32-544') -notcontains $owner){throw "$What is owned by $owner, not Administrators/SYSTEM: $Path (re-run etch setup, then roll back with its new receipt)"}
    $writeRights=[Security.AccessControl.FileSystemRights]'WriteData,AppendData,WriteAttributes,WriteExtendedAttributes,Delete,ChangePermissions,TakeOwnership'
    $writers=@($acl.Access|Where-Object{$_.AccessControlType -eq 'Allow' -and ($_.FileSystemRights -band $writeRights) -ne 0}|ForEach-Object{
        try{$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}catch{$_.IdentityReference.Value}}|Where-Object{@('S-1-5-18','S-1-5-32-544') -notcontains $_})
    if($writers.Count -gt 0){throw "$What can be changed by $($writers -join ', '), not only Administrators/SYSTEM: $Path"}
}
Assert-AdminOnlyFile $ReceiptPath 'Rollback receipt'
$receipt=Get-Content -LiteralPath $ReceiptPath -Raw|ConvertFrom-Json
foreach($name in 'registry_path','registry_backup'){if(-not $receipt.$name){throw "Receipt is missing $name"}}
$registry=[IO.Path]::GetFullPath([string]$receipt.registry_path)
$altiumData=[regex]::Escape([IO.Path]::GetFullPath((Join-Path $programData 'Altium'))+'\')
if($registry -notmatch "^$altiumData[^\\]+\\Extensions\\ExtensionsRegistry\.xml$"){throw "Receipt registry_path is not an Altium ExtensionsRegistry.xml under $programData\Altium: $registry"}
$backup=[IO.Path]::GetFullPath([string]$receipt.registry_backup)
if(-not $backup.StartsWith($backupRoot,[StringComparison]::OrdinalIgnoreCase) -or $backup -notmatch '\\ExtensionsRegistry-[0-9-]+\.xml$'){throw "Receipt registry_backup is not in the protected backup folder ${backupRoot}: $backup"}
if(-not (Test-Path -LiteralPath $backup)){throw "Registry backup is missing: $backup"}
Assert-AdminOnlyFile $backup 'Registry backup'
[xml](Get-Content -LiteralPath $backup -Raw)|Out-Null
# The backup's Etch.Plugin build becomes the shared build again. One that predates per-instance host pins (no
# failed-pinned-start release hook, the marker install-plugin.ps1 checks) ignores every pin, so the pinned instances would
# silently run it: refused while any instance has a pin (host-pins\<id>.json). A backup without Etch.Plugin is allowed.
$pinned=@(Get-ChildItem -LiteralPath (Join-Path $programData 'Etch\host-pins') -Filter '*.json' -File -ErrorAction SilentlyContinue|Where-Object{$_.BaseName -notmatch '\.'}|ForEach-Object BaseName)
if($pinned.Count){
    $restored=@(([xml][IO.File]::ReadAllText($backup)).Extensions.Item|Where-Object{$_.HRID -eq 'Etch.Plugin'}|ForEach-Object{"$($_.Path)"})
    if($restored.Count -gt 1){throw "The registry backup names $($restored.Count) Etch.Plugin builds and instance(s) $($pinned -join ', ') have a host pin; nothing was restored."}
    if($restored.Count -eq 1){
        $restoredDll=Join-Path $restored[0] 'Etch.Plugin.dll'
        if(-not(Test-Path -LiteralPath $restoredDll -PathType Leaf) -or -not [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($restoredDll)).Contains('AbandonFailedStart')){throw "Instance(s) $($pinned -join ', ') have a host pin, and the build this rollback restores ($($restored[0])) predates per-instance host pins or is missing: as the shared build it would silently drop every pin. Unpin them first (install-plugin.ps1 -InstanceId <id> -Unpin); nothing was restored."}
    }
}
$before=(Get-FileHash -Algorithm SHA256 -LiteralPath $registry).Hash.ToLowerInvariant()
$null=Copy-EtchFileNoFollow $backup $registry                     # never through a planted link (etch-nofollow)
[xml](Get-Content -LiteralPath $registry -Raw)|Out-Null
$result=[ordered]@{schema='org.etch.altium-managed-plugin-rollback';version='1.0.0';status='restored';rolled_back_release=$receipt.release_id;registry_path=$registry;before_sha256=$before;after_sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $registry).Hash.ToLowerInvariant();completed_utc=(Get-Date).ToUniversalTime().ToString('o')}
$null=Write-EtchTextNoFollow $OutputReceipt ($result|ConvertTo-Json -Depth 6)       # wherever -OutputReceipt points, no link is followed
$result|ConvertTo-Json -Depth 6
