[CmdletBinding()]
param(
    # Source tarball of tools/altium-automation (native/, windows/, config/, vendor/nuget, fixtures/ipc schema) copied from the developer machine.
    [Parameter(Mandatory)][string]$Archive,
    # Evidence JSON. Default: elevated %ProgramData%\Etch\receipts\etch-dev[\instances\<id>] (admin-only),
    # otherwise C:\Etch\incoming\etch-dev (or C:\Etch\incoming-instances\<id>).
    [string]$WorkRoot = '',
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId = 'default'
)
# Dev loop: unpack onto local NTFS (never build from a share), build, hot-reload the
# worker. Host-side changes (dispatcher, HTTP host, lifecycle, dialog monitor, save
# hook) still need windows\install-plugin.ps1 and an Altium restart.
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
# Pre-R2 dev installs unpacked a full source tree into <incoming>\src, which the runtime user can change. Nothing runs
# from it any more; it is removed so that no script can ever pick it up. rd /s never follows a junction (it removes the
# link itself), and the folders above it must not be links.
function Remove-EtchLegacyDevStage{
    $roots=@('C:\Etch\incoming\etch-dev')+@(Get-ChildItem -LiteralPath 'C:\Etch\incoming-instances' -Directory -Force -ErrorAction SilentlyContinue|Where-Object{-not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)}|ForEach-Object FullName)
    foreach($root in $roots){
        $legacy=Join-Path $root 'src'
        if($null -eq (Get-EtchPathAttributes $legacy)){continue}
        $null=Assert-EtchNoLink $root
        & cmd.exe /d /c rd /s /q "$legacy" 2>&1|Out-Null
        if($null -ne (Get-EtchPathAttributes $legacy)){throw "Could not remove the stale dev staging tree $legacy (left by an earlier etch dev install); remove it, then re-run."}
        Write-Warning "Removed the stale dev staging tree $legacy."
    }
}
Remove-EtchLegacyDevStage
if (-not $WorkRoot) {
    # Elevated outputs never go into C:\Etch, where the runtime user could swap a folder for a junction.
    $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $WorkRoot = if ($elevated) { Join-Path (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\receipts') $(if ($InstanceId -eq 'default') { 'etch-dev' } else { "etch-dev\instances\$InstanceId" }) }
                elseif ($InstanceId -eq 'default') { 'C:\Etch\incoming\etch-dev' } else { "C:\Etch\incoming-instances\$InstanceId" }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
# The archive is copied into a fresh private folder (SYSTEM + Administrators + this account, created with that ACL),
# hashed, unpacked, built and run only from there.
function New-EtchPrivateFolder([string]$Path){
    if(Test-Path -LiteralPath $Path){throw "Refusing ${Path}: the private staging folder already exists."}
    $allowed=@('S-1-5-18','S-1-5-32-544',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)|Select-Object -Unique
    $security=New-Object Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true,$false)
    foreach($sid in $allowed){$security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier $sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow')))}
    $info=New-Object IO.DirectoryInfo $Path
    if($PSVersionTable.PSEdition -eq 'Core'){[IO.FileSystemAclExtensions]::Create($info,$security)}else{$info.Create($security)}
    $acl=Get-Acl -LiteralPath $Path
    $other=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])|Where-Object{$allowed -notcontains $_.IdentityReference.Value})
    $linked=(Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint
    if($linked -or -not $acl.AreAccessRulesProtected -or $other.Count -gt 0 -or $allowed -notcontains $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value){throw "Private staging folder $Path is not SYSTEM + Administrators + the installing user only; nothing was unpacked."}
}
# The stage lives in this (elevated) account's own %TEMP% under a fresh random name, never below $WorkRoot: the runtime
# user has Modify on C:\Etch\incoming and could rename $WorkRoot and put its own scripts in place between unpack and
# run. $WorkRoot keeps only non-executable outputs (the receipt / evidence JSON). The stage is removed afterwards.
if(-not $env:TEMP -or -not [IO.Path]::IsPathRooted($env:TEMP)){throw 'TEMP is not set to an absolute folder; nothing was unpacked.'}
$stage=Join-Path $env:TEMP ('etch-dev-' + [Guid]::NewGuid().ToString('N'))
New-EtchPrivateFolder $stage
try {
$null = New-EtchDirectoryNoLink $WorkRoot   # outputs only (receipt / evidence JSON)
# The full build output outlives the stage (removed below); build-plugin.ps1 names the first errors in the reply.
# One build log per instance (BATCH-FIX24 F35): parallel installs/reloads of two instances never share a log.
$env:ETCH_BUILD_LOG = Join-Path $WorkRoot $(if ($InstanceId -and $InstanceId -ne 'default') { "last-build-$InstanceId.log" } else { 'last-build.log' })
$env:ETCH_BUILD_KIND = 'dev-reload'   # worker.build.kind (build-plugin.ps1)
$privateArchive=Join-Path $stage 'etch-dev.tar.gz'
Copy-Item -LiteralPath $Archive -Destination $privateArchive
$archiveSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $privateArchive).Hash.ToLowerInvariant()
if((Get-FileHash -Algorithm SHA256 -LiteralPath $Archive).Hash.ToLowerInvariant() -ne $archiveSha256){throw "$Archive changed while it was copied; nothing was unpacked."}
$source = Join-Path $stage 'tree'
New-Item -ItemType Directory -Path $source | Out-Null
tar -xzf $privateArchive -C $source
if ($LASTEXITCODE -ne 0) { throw "Could not unpack $Archive" }
$watch = [Diagnostics.Stopwatch]::StartNew()
$deployed = @(& (Join-Path $source 'windows\deploy-managed-worker.ps1') -SourceRoot $source -InstanceId $InstanceId -EvidencePath (Join-Path $WorkRoot 'last-reload.json'))
$deployed
# A dev reload past the retained-generation budget recycles X2 through the watchdog (deploy-managed-worker.ps1).
$autoRecycled = ($deployed -join "`n") -match '"schema":\s*"org\.etch\.worker-auto-recycle"'
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}
[ordered]@{ status = $(if ($autoRecycled) { 'recycled' } else { 'reloaded' }); auto_recycled = [bool]$autoRecycled; archive_sha256 = $archiveSha256; seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1) } | ConvertTo-Json
