[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$BundlePath,
    [string]$Python='C:\Program Files\Python312\python.exe',
    [ValidateSet('Loopback','HostOnly')][string]$ListenerMode='Loopback',
    [string]$ListenAddress='127.0.0.1',
    [int]$Port=8766,
    [string[]]$AllowedClientAddresses=@(),
    [string[]]$AllowedRoots=@('C:\Etch'),
    # Admin-only (this runs elevated); never C:\Etch, where the runtime user could swap a folder for a junction.
    [string]$EvidenceRoot='C:\ProgramData\Etch\receipts\offline-install',
    [switch]$VerifyOnly,
    # sha256 of the bundle from a channel the bundle does not control: the release page, checked on a connected
    # machine with `gh attestation verify` (SECURITY.md). The bundle's own offline-bundle.json is checked after this.
    [string]$ExpectedBundleSha256='',
    # DEV ONLY: install a bundle without an expected digest (one you built yourself). Prints a warning.
    [switch]$AllowUnverified,
    # The Windows account that runs Altium (credential ACL, URL ACL).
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
# Nothing is written into, imported from or run from a folder a non-admin can write (N1, N2): the bundle is unpacked
# in a fresh private folder, %ProgramData%\Etch and the data root are protected before anything lands below them,
# every script is re-hashed against release.json right before it runs, and the API certificate goes into the
# machine's trusted roots straight from the certificate store, never from a file.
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
if(-not(Test-Path -LiteralPath $BundlePath)){throw "Offline bundle not found: $BundlePath"}
if(-not $ExpectedBundleSha256 -and -not $AllowUnverified){throw 'Pass -ExpectedBundleSha256 <sha256 from the release page, checked with gh attestation verify>; the bundle cannot vouch for itself. -AllowUnverified is for bundles you built yourself.'}
if($ExpectedBundleSha256 -and $ExpectedBundleSha256 -notmatch '^[0-9A-Fa-f]{64}$'){throw '-ExpectedBundleSha256 must be a 64-digit hex sha256.'}
$work=Join-Path ([IO.Path]::GetTempPath()) ('altium-offline-install-'+[guid]::NewGuid().ToString('N'))
$stage=Join-Path $work 'bundle'
try{
    # Hash and unpack the SAME bytes (a private copy), before anything from the bundle is read or run.
    New-EtchPrivateFolder $work
    $verifiedBundle=Join-Path $work 'bundle.zip'
    Copy-Item -LiteralPath $BundlePath -Destination $verifiedBundle
    $bundleSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $verifiedBundle).Hash.ToLowerInvariant()
    if($ExpectedBundleSha256){
        if($bundleSha256-ne$ExpectedBundleSha256.ToLowerInvariant()){throw "Bundle sha256 $bundleSha256 does not match -ExpectedBundleSha256 $ExpectedBundleSha256; nothing was extracted."}
    }else{Write-Warning 'UNVERIFIED offline bundle (-AllowUnverified): anyone who could replace it runs code here, elevated. Use only for a bundle you built yourself.'}
    Expand-Archive -LiteralPath $verifiedBundle -DestinationPath $stage
    $manifest=Get-Content -Raw -LiteralPath (Join-Path $stage 'offline-bundle.json')|ConvertFrom-Json
    if($manifest.schema-notin@('org.etch.altium-automation.offline-workstation-bundle')-or$manifest.version-ne'1.0.0'){throw 'Unsupported offline bundle manifest.'}
    foreach($file in @($manifest.files)){
        $path=Join-Path $stage ([string]$file.path).Replace('/','\')
        if(-not(Test-Path -LiteralPath $path)){throw "Offline bundle file missing: $($file.path)"}
        if((Get-Item -LiteralPath $path).Length-ne[long]$file.length-or(Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()-ne$file.sha256){throw "Offline bundle verification failed: $($file.path)"}
    }
    $release=Join-Path $stage 'release.zip'
    if((Get-FileHash -Algorithm SHA256 -LiteralPath $release).Hash.ToLowerInvariant()-ne$manifest.release_sha256){throw 'Offline bundle release hash does not match its manifest.'}
    $releaseStage=Join-Path $stage 'release-expanded';Expand-Archive -LiteralPath $release -DestinationPath $releaseStage
    $source=Join-Path $releaseStage 'payload'
    $releaseManifest=Get-Content -Raw -LiteralPath (Join-Path $releaseStage 'release.json')|ConvertFrom-Json
    if($VerifyOnly){
        $stageReceipt=& (Get-EtchVerifiedScript $source $releaseManifest 'windows/install-release.ps1') -PackagePath $release -ExpectedPackageSha256 $manifest.release_sha256 -InstallRoot (Join-Path $stage 'verified-install') -StageOnly|ConvertFrom-Json
        if($stageReceipt.status-ne'staged'){throw 'Embedded release verification failed.'}
        [ordered]@{schema='org.etch.altium-automation.offline-workstation-install';version='1.0.0';status='verified';bundle_sha256=$bundleSha256;bundle_verified=[bool]$ExpectedBundleSha256;release_id=$manifest.release_id;wheel_count=@(Get-ChildItem -LiteralPath (Join-Path $stage 'wheels') -Filter '*.whl' -File).Count;native_state_changed=$false}|ConvertTo-Json -Depth 8
        exit 0
    }
    if(-not(Test-Path -LiteralPath $Python)){throw "Python not found: $Python"}
    & $Python -m pip install --disable-pip-version-check --no-index --find-links (Join-Path $stage 'wheels') @($manifest.python_packages)
    if($LASTEXITCODE-ne 0){throw 'Offline Python dependency installation failed.'}
    if($ListenerMode-eq'HostOnly' -and $AllowedClientAddresses.Count-eq 0){throw 'HostOnly installation requires exact AllowedClientAddresses.'}
    # Protect %ProgramData%\Etch and the data root (C:\Etch) BEFORE any evidence, certificate or release is written.
    $null=& (Get-EtchVerifiedScript $source $releaseManifest 'windows/install-plugin.ps1') -ProtectRootsOnly -RuntimeUser $RuntimeUser
    $certificateThumbprint=''
    if($ListenerMode-eq'HostOnly'){
        # Receipt and public file go to the private work folder; the trusted root comes from the machine store itself.
        $certReceipt=Join-Path $work 'api-certificate.json';$certPath=Join-Path $work 'api-certificate.cer'
        & (Get-EtchVerifiedScript $source $releaseManifest 'windows/new-managed-api-certificate.ps1') -ListenAddress $ListenAddress -PublicCertificatePath $certPath -ReceiptPath $certReceipt|Out-Null
        $certificateThumbprint=[string](Get-Content -Raw -LiteralPath $certReceipt|ConvertFrom-Json).thumbprint
        if($certificateThumbprint -notmatch '^[0-9A-Fa-f]{40}$'){throw 'The API certificate receipt has no valid thumbprint.'}
        $machineCertificate=Get-Item -LiteralPath "Cert:\LocalMachine\My\$certificateThumbprint" -ErrorAction Stop
        if($machineCertificate.Subject -ne "CN=$ListenAddress" -or -not $machineCertificate.HasPrivateKey){throw "Certificate $certificateThumbprint in LocalMachine\My is not the API certificate for $ListenAddress."}
        $rootStore=New-Object Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine')
        $rootStore.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        try{$rootStore.Add((New-Object Security.Cryptography.X509Certificates.X509Certificate2(,$machineCertificate.RawData)))}finally{$rootStore.Close()}
    }
    Get-Process -Name X2 -ErrorAction SilentlyContinue|Stop-Process -Force
    & (Get-EtchVerifiedScript $source $releaseManifest 'windows/install-release.ps1') -PackagePath $release -ExpectedPackageSha256 $manifest.release_sha256 -RuntimeUser $RuntimeUser -ListenerMode $ListenerMode -ListenAddress $ListenAddress -Port $Port -AllowedClientAddresses $AllowedClientAddresses -AllowedRoots $AllowedRoots -CertificateThumbprint $certificateThumbprint -RequireSignedRequests:($ListenerMode-eq'HostOnly')|Out-Null
    $active=Get-Content -Raw -LiteralPath 'C:\ProgramData\Etch\active.json'|ConvertFrom-Json
    $base=if($ListenerMode-eq'HostOnly'){"https://${ListenAddress}:$Port"}else{"http://127.0.0.1:$Port"}
    & (Join-Path $active.release_root 'windows\start-managed-altium.ps1') -SourceRoot $active.release_root -BaseUri $base -RuntimeUser $RuntimeUser -ForceClose -Attempts 2|Out-Null
    $compat=& (Join-Path $active.release_root 'windows\test-runtime-compatibility.ps1') -SourceRoot $active.release_root|ConvertFrom-Json
    if($compat.status-ne'pass'){throw 'Runtime compatibility gate failed.'}
    if($certificateThumbprint){foreach($name in 'api-certificate.json','api-certificate.cer'){$null=Copy-EtchFileNoFollow (Join-Path $work $name) (Join-Path $EvidenceRoot $name)}}
    $receipt=[ordered]@{schema='org.etch.altium-automation.offline-workstation-install';version='1.0.0';status='installed';bundle_sha256=$bundleSha256;bundle_verified=[bool]$ExpectedBundleSha256;release_id=$active.release_id;listener_mode=$ListenerMode;listen_address=$ListenAddress;allowed_clients=$AllowedClientAddresses;allowed_roots=$AllowedRoots;runtime_compatibility='pass';completed_utc=[DateTime]::UtcNow.ToString('o')}
    $null=Write-EtchTextNoFollow (Join-Path $EvidenceRoot 'install.json') (($receipt|ConvertTo-Json -Depth 8).Replace("`r`n","`n")+"`n");$receipt|ConvertTo-Json -Depth 8
}finally{if(Test-Path -LiteralPath $work){Remove-Item -LiteralPath $work -Recurse -Force}}
