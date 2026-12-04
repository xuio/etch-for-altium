[CmdletBinding(SupportsShouldProcess)]
param(
    # Folder holding Altium's ExtensionsRegistry.xml (etch setup passes the detected one).
    [Parameter(Mandatory=$true)][string]$AltiumExtensionRoot,
    [string]$Hrid = 'Etch.Plugin',
    # Admin-only (install-plugin.ps1 protects %ProgramData%\Etch): the backup is copied back over the registry, elevated.
    [string]$BackupRoot = 'C:\ProgramData\Etch\backups\managed-plugin',
    # Also delete <extension root>\<Hrid>-releases (the immutable release folders).
    [switch]$RemoveReleases
)
# Counterpart of install-plugin.ps1 (etch uninstall): removes only the plugin's own
# registry entry, after a timestamped backup. Altium must be closed. -WhatIf changes nothing.
$ErrorActionPreference = 'Stop'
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
if (-not $WhatIfPreference -and (Get-Process -Name X2 -ErrorAction SilentlyContinue)) { throw 'Close Altium before removing the etch plugin.' }
$registry = Join-Path $AltiumExtensionRoot 'ExtensionsRegistry.xml'
if (-not (Test-Path -LiteralPath $registry)) { throw "Altium extension registry not found: $registry" }
$xml = [System.Xml.XmlDocument]::new()
$xml.Load($registry)
$items = @($xml.Extensions.Item | Where-Object { $_.HRID -eq $Hrid })
$releases = Join-Path $AltiumExtensionRoot "$Hrid-releases"
$result = [ordered]@{
    schema = 'org.etch.plugin-uninstall'; version = '1.0.0'; registry_path = $registry; entries = $items.Count
    releases = $releases; what_if = [bool]$WhatIfPreference; registry_backup = $null; removed_releases = $false
}
if ($items.Count -gt 0 -and $PSCmdlet.ShouldProcess($registry, "remove $($items.Count) $Hrid entry/entries")) {
    $backup = Join-Path $BackupRoot ('ExtensionsRegistry-uninstall-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff') + '.xml')
    $null = Copy-EtchFileNoFollow $registry $backup                           # etch-nofollow: no planted link is followed
    try {
        foreach ($item in $items) { [void]$xml.Extensions.RemoveChild($item) }
        $settings = [System.Xml.XmlWriterSettings]::new(); $settings.Indent = $true; $settings.Encoding = [Text.UTF8Encoding]::new($false)
        $buffer = [IO.MemoryStream]::new(); $writer = [System.Xml.XmlWriter]::Create($buffer, $settings); $xml.Save($writer); $writer.Close()
        $null = Write-EtchFileNoFollow $registry $buffer.ToArray()
        $validation = [System.Xml.XmlDocument]::new(); $validation.Load($registry)
    } catch {
        $null = Copy-EtchFileNoFollow $backup $registry
        throw
    }
    $result.registry_backup = $backup
}
if ($RemoveReleases -and (Test-Path -LiteralPath $releases) -and $PSCmdlet.ShouldProcess($releases, 'remove the plugin release folders')) {
    # rd /s never follows a junction inside the tree (it removes the link); a linked release folder itself is refused.
    $null = Assert-EtchNoLink $releases
    & cmd.exe /d /c rd /s /q "`"$releases`""
    if (Test-Path -LiteralPath $releases) { throw "Could not remove $releases" }
    $result.removed_releases = $true
}
$result | ConvertTo-Json -Depth 4
