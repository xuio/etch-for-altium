[CmdletBinding(SupportsShouldProcess=$true)]
param(
    [Parameter(Mandatory=$true)][string]$PackagePath,
    [string]$InstallRoot='C:\ProgramData\Etch',
    [string[]]$AllowedRoots=@('C:\Etch'),
    [ValidateSet('Loopback','HostOnly')][string]$ListenerMode='Loopback',
    [string]$ListenAddress='127.0.0.1',
    [int]$Port=8766,
    [string[]]$AllowedClientAddresses=@(),
    [string]$CertificateThumbprint='',
    [switch]$RequireSignedRequests,
    [switch]$StageOnly,
    # sha256 of the package from a channel the package does not control (the release page checked with
    # `gh attestation verify`, or the verified offline bundle manifest). The package's own release.json only proves
    # integrity, never authenticity, so it is checked AFTER this.
    [string]$ExpectedPackageSha256='',
    # DEV ONLY: install a package without an expected digest (a package you built yourself). Prints a warning.
    [switch]$AllowUnverified,
    # The Windows account that runs Altium (credential ACL, URL ACL); passed to install-plugin and the listener.
    [string]$RuntimeUser='',
    # Per-instance host install (host pin, see install-plugin.ps1 -InstanceId): this release becomes the host build of
    # ONE instance. Altium may keep running; the registry, the shared listener, active.json and the other instances stay
    # as they are. Restart only that instance afterwards (its scheduled task EtchInstance-<id>: Stop-ScheduledTask, then Start-ScheduledTask). An already installed release
    # folder is reused after its files are verified again.
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId=''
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
# Nothing is written into, imported from or run from a folder a non-admin can write (N2). The package is hashed and
# unpacked in a fresh private folder (SYSTEM + Administrators + the installing user, created with that ACL); a real
# install protects %ProgramData%\Etch and the data root (install-plugin.ps1 -ProtectRootsOnly, run from the verified
# extraction) BEFORE it creates releases\<id>; every script is re-hashed against release.json right before it runs.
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
# Re-hash a payload file against the verified release.json right before it is run (the bytes that run = the bytes checked).
function Get-EtchVerifiedScript([string]$Root,$Manifest,[string]$RelativePath){
    $entry=@($Manifest.files|Where-Object{$_.path -eq $RelativePath})
    if($entry.Count -ne 1){throw "$RelativePath is not listed in release.json; nothing was run."}
    $path=Join-Path $Root $RelativePath.Replace('/','\')
    if((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant() -ne $entry[0].sha256){throw "$RelativePath changed after verification; nothing was run."}
    return $path
}
function Assert-EtchNotLinked([string]$Path){
    if((Test-Path -LiteralPath $Path) -and ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Refusing ${Path}: it is a junction or symbolic link."}
}
if(-not(Test-Path -LiteralPath $PackagePath)){throw "Package not found: $PackagePath"}
if(-not $ExpectedPackageSha256 -and -not $AllowUnverified){throw 'Pass -ExpectedPackageSha256 <sha256 from the release page or the verified bundle manifest>; the package cannot vouch for itself. -AllowUnverified is for packages you built yourself.'}
if($ExpectedPackageSha256 -and $ExpectedPackageSha256 -notmatch '^[0-9A-Fa-f]{64}$'){throw '-ExpectedPackageSha256 must be a 64-digit hex sha256.'}
if($InstanceId -and $StageOnly){throw '-InstanceId installs a host build for one instance; it does not go with -StageOnly.'}
if(-not $StageOnly -and -not $InstanceId -and (Get-Process -Name X2 -ErrorAction SilentlyContinue)){throw 'Close Altium before activating a release.'}
$programDataEtch=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'
if(-not $StageOnly -and [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') -ne [IO.Path]::GetFullPath($programDataEtch).TrimEnd('\')){throw "A real install goes to $programDataEtch (the root install-plugin.ps1 protects); -InstallRoot elsewhere is for -StageOnly."}
$work=Join-Path ([IO.Path]::GetTempPath()) "altium-automation-$([guid]::NewGuid().ToString('N'))"
New-EtchPrivateFolder $work
try{
    # Hash and unpack the SAME bytes: a private copy, so the package cannot be swapped between check and use.
    $verifiedPackage=Join-Path $work 'package.zip'
    Copy-Item -LiteralPath $PackagePath -Destination $verifiedPackage
    $packageSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $verifiedPackage).Hash.ToLowerInvariant()
    if($ExpectedPackageSha256){
        if($packageSha256-ne$ExpectedPackageSha256.ToLowerInvariant()){throw "Package sha256 $packageSha256 does not match -ExpectedPackageSha256 $ExpectedPackageSha256; nothing was extracted."}
    }else{Write-Warning 'UNVERIFIED package (-AllowUnverified): anyone who could replace it runs code here, elevated. Use only for a package you built yourself.'}
    $extract=Join-Path $work 'expanded'
    Expand-Archive -LiteralPath $verifiedPackage -DestinationPath $extract
    $manifestPath=Join-Path $extract 'release.json';if(-not(Test-Path -LiteralPath $manifestPath)){throw 'Package has no release.json.'}
    $manifest=Get-Content -Raw -LiteralPath $manifestPath|ConvertFrom-Json
    if($manifest.schema-notin@('org.etch.altium-automation.release')-or$manifest.version-ne'1.0.0'){throw 'Unsupported release manifest.'}
    if($manifest.release_id-notmatch'^[A-Za-z0-9_.-]{1,96}$'){throw 'Invalid release id.'}
    $payload=Join-Path $extract 'payload';foreach($file in @($manifest.files)){
        $path=Join-Path $payload ([string]$file.path).Replace('/','\')
        if(-not(Test-Path -LiteralPath $path)){throw "Package file is missing: $($file.path)"}
        $actual=(Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
        if($actual-ne$file.sha256-or(Get-Item -LiteralPath $path).Length-ne[long]$file.length){throw "Package file verification failed: $($file.path)"}
    }
    $compatibility=Get-Content -Raw -LiteralPath (Join-Path $payload $manifest.compatibility)|ConvertFrom-Json
    $actions=Get-Content -Raw -LiteralPath (Join-Path $payload 'generated\actions.json')|ConvertFrom-Json
    $available=@($actions.actions.action);$missing=@($compatibility.required_actions|Where-Object{$_-notin$available})
    if($missing){throw "Package omits required actions: $($missing-join', ')"}
    # A per-instance host build must be pin-aware (the same marker install-plugin.ps1 checks): an older release runs
    # its own installer, which knows no -InstanceId, and pinned it would break the host lookups. Refuse before any change.
    $payloadReadsPins=[Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $payload 'plugin\Etch.Plugin.dll'))).Contains('AbandonFailedStart')
    if($InstanceId -and -not $payloadReadsPins){throw "Release $($manifest.release_id) predates per-instance host pins; it can only be installed as the shared build. Nothing was changed."}
    # A shared install of an older release runs that release's own install-plugin.ps1, which knows no pins: the registered
    # build would ignore every pin and the pinned instances would silently run it. Refused while any instance has a pin
    # (host-pins\<id>.json; set-aside and previous pins have a dot in the name and do not count).
    if(-not $InstanceId -and -not $StageOnly -and -not $payloadReadsPins){
        $pinned=@(Get-ChildItem -LiteralPath (Join-Path $programDataEtch 'host-pins') -Filter '*.json' -File -ErrorAction SilentlyContinue|Where-Object{$_.BaseName -notmatch '\.'}|ForEach-Object BaseName)
        if($pinned.Count){throw "Instance(s) $($pinned -join ', ') have a host pin, and release $($manifest.release_id) predates per-instance host pins: as the shared build it would silently drop every pin. Unpin them first (install-plugin.ps1 -InstanceId <id> -Unpin) or install a pin-aware release. Nothing was changed."}
    }
    if(-not $StageOnly){
        # Protect %ProgramData%\Etch and the data root BEFORE anything is written below them (refuses a foreign owner).
        $null=& (Get-EtchVerifiedScript $payload $manifest 'windows/install-plugin.ps1') -ProtectRootsOnly -RuntimeUser $RuntimeUser
    }
    $releases=Join-Path $InstallRoot 'releases';$destination=Join-Path $releases $manifest.release_id
    Assert-EtchNotLinked $InstallRoot;Assert-EtchNotLinked $releases
    $null=New-EtchDirectoryNoLink $releases
    Assert-EtchNotLinked $releases
    $reuse=[bool]($InstanceId -and (Test-Path -LiteralPath $destination))
    if((Test-Path -LiteralPath $destination) -and -not $reuse){throw "Immutable release already exists: $destination"}
    if($PSCmdlet.ShouldProcess($destination,'Install verified immutable release')){
        if($reuse){$null=Assert-EtchNoLink $destination}
        else{$null=Assert-EtchNoLink $destination;Copy-Item -LiteralPath $payload -Destination $destination -Recurse;$null=Assert-EtchNoLink $destination;Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $destination 'release.json')}
        foreach($file in @($manifest.files)){
            $path=Join-Path $destination ([string]$file.path).Replace('/','\')
            if((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()-ne$file.sha256){throw "Installed file differs from the verified package: $($file.path)"}
        }
    }
    $activePath=Join-Path $InstallRoot 'active.json';$previous=$null;if(Test-Path -LiteralPath $activePath){$previous=Get-Content -Raw -LiteralPath $activePath|ConvertFrom-Json}
    $receipt=[ordered]@{schema='org.etch.altium-automation.install-receipt';version='1.0.0';status=$(if($StageOnly){'staged'}else{'installed'});release_id=$manifest.release_id;package_version=$manifest.package_version;release_root=$destination;package_sha256=$packageSha256;package_verified=[bool]$ExpectedPackageSha256;previous_release_id=$previous.release_id;previous_release_root=$previous.release_root;plugin_receipt=$null;installed_utc=[DateTime]::UtcNow.ToString('o')}
    if(-not $StageOnly){
        $pluginReceipt=Join-Path $InstallRoot $(if($InstanceId){"receipts\plugin-$($manifest.release_id)-$InstanceId.json"}else{"receipts\plugin-$($manifest.release_id).json"})
        $instanceArgs=@{};if($InstanceId){$instanceArgs.InstanceId=$InstanceId}
        # The installer scripts run from the verified private extraction, never from the destination.
        & (Get-EtchVerifiedScript $payload $manifest 'windows/install-plugin.ps1') -SourceRoot $destination -BuildOutput (Join-Path $destination 'plugin') -ReleaseId $manifest.release_id -ExpectedDllSha256 $manifest.extension_sha256 -ReceiptPath $pluginReceipt -RuntimeUser $RuntimeUser @instanceArgs
        if($InstanceId){
            # One instance's host build only: the shared listener and the active (registered) release stay as they are.
            $receipt.plugin_receipt=$pluginReceipt;$receipt.instance_id=$InstanceId
        }else{
        & (Get-EtchVerifiedScript $payload $manifest 'windows/configure-managed-http-listener.ps1') `
            -Mode $ListenerMode `
            -ListenAddress $ListenAddress `
            -Port $Port `
            -AllowedClientAddresses $AllowedClientAddresses `
            -AllowedRoots $AllowedRoots `
            -CertificateThumbprint $CertificateThumbprint `
            -RuntimeUser $RuntimeUser `
            -RequireSignedRequests:$RequireSignedRequests
        $receipt.plugin_receipt=$pluginReceipt
        $active=[ordered]@{schema='org.etch.altium-automation.active-release';version='1.0.0';release_id=$manifest.release_id;release_root=$destination;plugin_receipt=$pluginReceipt;activated_utc=[DateTime]::UtcNow.ToString('o')}
        $null=Write-EtchTextNoFollow $activePath ($active|ConvertTo-Json -Depth 6)
        }
    }
    # Receipts and active.json never go through a planted link (etch-nofollow), also for -StageOnly roots.
    $receiptPath=Join-Path (Join-Path $InstallRoot 'receipts') "install-$($manifest.release_id).json";$null=Write-EtchTextNoFollow $receiptPath ($receipt|ConvertTo-Json -Depth 8)
    $receipt|Add-Member -NotePropertyName receipt_path -NotePropertyValue $receiptPath;$receipt|ConvertTo-Json -Depth 8
}finally{if(Test-Path -LiteralPath $work){Remove-Item -LiteralPath $work -Recurse -Force}}
