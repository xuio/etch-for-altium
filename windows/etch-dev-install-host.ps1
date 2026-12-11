[CmdletBinding()]
param(
    # Source tarball of tools/altium-automation (native/, windows/, config/, vendor/nuget, fixtures/ipc schema) copied from the developer machine.
    [Parameter(Mandatory)][string]$Archive,
    # Receipt / evidence JSON. Default: %ProgramData%\Etch\receipts\etch-dev (admin-only; this script runs elevated).
    [string]$WorkRoot = '',
    # Health-check URL; the client passes its target URL. Default = the plugin's generated local listener.
    [string]$BaseUri = 'http://127.0.0.1:8766',
    [string]$TaskName = 'EtchPluginLaunch',
    [int]$WaitSeconds = 240,
    # Per-instance host install: only this instance gets the new build (a host pin, install-plugin.ps1 -InstanceId) and
    # only its Altium restarts (its planned-stop marker, its scheduled task, its X2 process id from $BaseUri health).
    # The registry, the other instances and their server.json stay as they are. $BaseUri must be this instance's URL.
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId = '',
    # With -InstanceId: put the instance back on its previous host build (or the shared one); nothing is built.
    [switch]$Previous
)
# Dev loop for host-side changes: unpack onto local NTFS, build, planned stop of Altium,
# install the new extension release, start Altium through the watchdog task, wait ready.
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
if (-not $InstanceId -and @(Get-Process -Name X2 -ErrorAction SilentlyContinue).Count -gt 1) { throw 'Shared host install requires all secondary instances closed; no process was stopped.' }
# Health probe of the client's target URL. Over https this host need not trust its own listener certificate (a
# renew replaces it; the client pins its CA file): trust exactly the certificate HTTP.sys binds to the target
# ip:port now, the same certificate the client verifies. Any other certificate is refused; no blanket skip.
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
public static class EtchPinnedProbe
{
    public static bool Accept(X509Certificate certificate, SslPolicyErrors errors, string pinnedThumbprint)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate == null || string.IsNullOrEmpty(pinnedThumbprint)) return false;
        return string.Equals(new X509Certificate2(certificate).Thumbprint, pinnedThumbprint, StringComparison.OrdinalIgnoreCase);
    }
    public static string Get(string uri, string pinnedThumbprint, int timeoutMs)
    {
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.Timeout = timeoutMs;
        request.ReadWriteTimeout = timeoutMs;
        request.Proxy = null;
        request.ServerCertificateValidationCallback = (sender, certificate, chain, errors) => Accept(certificate, errors, pinnedThumbprint);
        try
        {
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                return reader.ReadToEnd();
        }
        catch (WebException e)
        {
            // C# 5 (Windows PowerShell's Add-Type): no exception filters or pattern matching here.
            var refused = e.Response as HttpWebResponse;
            if (refused == null) throw;
            var status = (int)refused.StatusCode;   // read before the response is disposed
            // The host answered with an error status: report it with its (bounded) error body, never as "no answer".
            string body;
            using (refused)
            using (var reader = new StreamReader(refused.GetResponseStream()))
                body = reader.ReadToEnd();
            if (body.Length > 300) body = body.Substring(0, 300);
            throw new WebException("HTTP " + status + " " + body.Trim(), null, e.Status, null);   // no inner: GetBaseException() must return this message
        }
    }
}
'@
function Get-EtchBoundListenerThumbprint([string]$Uri){
    $target = [Uri]$Uri
    if ($target.Scheme -ne 'https') { return '' }
    $addresses = @($target.Host)
    if (-not [Net.IPAddress]::TryParse($target.Host, [ref]$null)) {
        $addresses = @([Net.Dns]::GetHostAddresses($target.Host) | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | ForEach-Object { "$_" })
    }
    foreach ($address in @($addresses) + @('0.0.0.0')) {
        # netsh labels are localised; the certificate hash is the only 40-hex-digit value (the app id is a braced GUID).
        $output = & netsh http show sslcert ipport="${address}:$($target.Port)" 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { continue }
        $match = [regex]::Match($output, '(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])')
        if ($match.Success) { return $match.Value.ToUpperInvariant() }
    }
    ''
}
function Invoke-EtchProbe([string]$Uri){
    if (([Uri]$Uri).Scheme -ne 'https') { return Invoke-RestMethod -Uri $Uri -TimeoutSec 2 }
    # Re-read the binding on every probe: Altium's start may come before or after a listener certificate change.
    [EtchPinnedProbe]::Get($Uri, (Get-EtchBoundListenerThumbprint $Uri), 2000) | ConvertFrom-Json
}
function Get-EtchProbeError($ErrorRecord){
    # http (Invoke-RestMethod): the WebException carries the response; https (pinned probe): the base exception's
    # message already reads "HTTP <status> <body>". Anything else (timeout, refused connection) keeps its message.
    $response = $ErrorRecord.Exception.Response
    if ($null -ne $response -and $null -ne $response.StatusCode) { return "HTTP $([int]$response.StatusCode) $($ErrorRecord.ErrorDetails.Message)".Trim() }
    $ErrorRecord.Exception.GetBaseException().Message
}

# Per instance: which process to stop is read from the instance's own health BEFORE anything is unpacked, so a
# wrong or unreachable URL stops nothing.
if ($Previous -and -not $InstanceId) { throw '-Previous goes with -InstanceId; no process was stopped.' }
$instanceArgs = @{}
if ($Previous) { $instanceArgs.Previous = $true }
$keysTarget = @{ AllInstances = $true }
$launchTask = $TaskName
$instanceProcessId = $null
if ($InstanceId) {
    $instanceArgs.InstanceId = $InstanceId
    $programDataEtch = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'
    $instanceConfig = if ($InstanceId -eq 'default') { Join-Path $programDataEtch 'Plugin\server.json' } else { Join-Path $programDataEtch "Plugin\instances\$InstanceId\server.json" }
    if (-not (Test-Path -LiteralPath $instanceConfig -PathType Leaf)) { throw "Instance '$InstanceId' has no server.json ($instanceConfig); no process was stopped." }
    $keysTarget = @{ Path = @($instanceConfig) }
    if ($InstanceId -ne 'default') { $launchTask = "EtchInstance-$InstanceId" }
    $null = Get-ScheduledTask -TaskName $launchTask -ErrorAction Stop
    $before = $null; $probeError = $null
    try { $before = Invoke-EtchProbe "$BaseUri/v1/health" } catch { $probeError = Get-EtchProbeError $_ }
    if ($before) {
        if ($before.instance_id -and $before.instance_id -ne $InstanceId) { throw "$BaseUri is instance '$($before.instance_id)', not '$InstanceId'; no process was stopped." }
        $instanceProcessId = [int]$before.process_id
        if (-not (Get-Process -Id $instanceProcessId -ErrorAction SilentlyContinue | Where-Object Name -eq 'X2')) { throw "Health of $BaseUri names process $instanceProcessId, which is not a running X2; no process was stopped." }
        # Only a pin-aware registered build reports host_build and honours a pin (install-plugin.ps1 checks it again).
        if (-not $Previous -and $null -eq $before.PSObject.Properties['host_build']) { throw "Instance '$InstanceId' runs a host build without per-instance pins (no host_build in $BaseUri/v1/health), so the registered shared build would ignore a pin; do one shared install of a pin-aware build first. No process was stopped." }
        # A registered build from before HOSTPIN-NONDEFAULT (no load_context in health) that Altium loads outside the default
        # load context takes itself for the pinned copy: it never loads a pin and reports source instance-pin with no
        # registered build (HOSTPIN-LOAD, par2). Only the registered build reads the pin, so a per-instance install cannot help.
        if (-not $Previous -and $null -eq $before.host_build.PSObject.Properties['load_context'] -and $before.host_build.source -eq 'instance-pin' -and -not $before.host_build.registered_release_id) { throw "Instance '$InstanceId' runs its registered shared build $($before.host_build.release_id) outside the default load context, and that build predates the host pin load-context fix: it never loads a host pin (health: source instance-pin, no registered build, no load_context), so a new pin would not be loaded either; do one shared install of a current build first. No process was stopped." }
    } elseif ((Get-ScheduledTask -TaskName $launchTask).State -eq 'Running') {
        throw "Instance '$InstanceId' runs (task $launchTask) but $BaseUri/v1/health failed ($probeError), so its X2 process is unknown; no process was stopped. Restart its scheduled task $launchTask (Stop-ScheduledTask, then Start-ScheduledTask), wait for $BaseUri/v1/health, then re-run."
    }
    if ($Previous) {
        $pinFolder = Join-Path $programDataEtch 'host-pins'
        if (-not (Test-Path -LiteralPath (Join-Path $pinFolder "$InstanceId.json")) -and -not (Test-Path -LiteralPath (Join-Path $pinFolder "$InstanceId.previous.json"))) { throw "Instance '$InstanceId' has no host pin to roll back; it runs the shared build. No process was stopped." }
    }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$watch = [Diagnostics.Stopwatch]::StartNew()
# Elevated outputs go below the admin-only %ProgramData%\Etch (Protect-EtchTree RX), never into C:\Etch where the
# runtime user could swap a folder for a junction; any path is written without following links (etch-nofollow).
if (-not $WorkRoot) { $WorkRoot = Join-Path (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\receipts') 'etch-dev' }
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
$env:ETCH_BUILD_KIND = 'host-install'   # worker.build.kind (build-plugin.ps1)
$privateArchive=Join-Path $stage 'etch-dev.tar.gz'
Copy-Item -LiteralPath $Archive -Destination $privateArchive
$archiveSha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $privateArchive).Hash.ToLowerInvariant()
if((Get-FileHash -Algorithm SHA256 -LiteralPath $Archive).Hash.ToLowerInvariant() -ne $archiveSha256){throw "$Archive changed while it was copied; nothing was unpacked."}
$source = Join-Path $stage 'tree'
New-Item -ItemType Directory -Path $source | Out-Null
tar -xzf $privateArchive -C $source
if ($LASTEXITCODE -ne 0) { throw "Could not unpack $Archive" }
$releaseId = $null
if (-not $Previous) {
    & (Join-Path $source 'windows\build-plugin.ps1') -SourceRoot $source | Out-Null
    # The build compiles for the .NET runtime of the Altium it targets (net10.0-windows against 26.12): take the newest build folder.
    $releaseBin = Join-Path $source 'native\managed-plugin\src\Etch.Plugin\bin\Release'
    $built = @(Get-ChildItem -LiteralPath $releaseBin -Directory -Filter 'net*-windows' -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll') } | Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll')).LastWriteTimeUtc } -Descending)
    $pluginOut = if ($built.Count -gt 0) { $built[0].FullName } else { Join-Path $releaseBin 'net8.0-windows' }
    $dll = Join-Path $pluginOut 'Etch.Plugin.dll'
    $releaseId = 'etch-dev-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash.Substring(0, 12).ToLowerInvariant()
}

# Planned stop: the watchdog sees the marker and exits instead of restarting Altium.
$marker = if ($InstanceId -and $InstanceId -ne 'default') { Join-Path (Split-Path -Parent $instanceConfig) 'watchdog\planned-stop.requested' } else { 'C:\Etch\evidence\managed-watchdog\planned-stop.requested' }
# The watchdog (runtime user) deletes the marker, so it stays in its runtime-writable folder: created new, never through a link.
$null = Write-EtchFileNoFollow $marker ([byte[]]@()) -KeepExisting
$waitTask = $launchTask
# A per-instance install never leaves that instance stopped: any failure from the stop through the install output is
# caught once, the instance is started again, and the message says which build its pin names now (install-plugin.ps1
# may have failed before or after writing the pin).
$pinFile = if ($InstanceId) { Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) "Etch\host-pins\$InstanceId.json" } else { $null }
function Get-EtchPinRelease {
    if (-not $pinFile -or -not (Test-Path -LiteralPath $pinFile -PathType Leaf)) { return 'none (shared build)' }
    try { return "$((Get-Content -Raw -LiteralPath $pinFile | ConvertFrom-Json).release_id)" } catch { return 'an unreadable pin' }
}
$pinBefore = Get-EtchPinRelease
try {
    if ($InstanceId) {
        # Only this instance's X2; every other Altium keeps running.
        if ($instanceProcessId) { Stop-Process -Id $instanceProcessId -Force -ErrorAction SilentlyContinue }
        $stillRunning = { $instanceProcessId -and (Get-Process -Id $instanceProcessId -ErrorAction SilentlyContinue) }
    } else {
        Get-Process -Name X2 -ErrorAction SilentlyContinue | Stop-Process -Force
        $stillRunning = { Get-Process -Name X2 -ErrorAction SilentlyContinue }
    }
    $deadline = (Get-Date).AddSeconds(30)
    while ((& $stillRunning) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
    if (& $stillRunning) { throw 'X2.exe did not exit.' }
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-ScheduledTask -TaskName $waitTask).State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
    if ((Get-ScheduledTask -TaskName $waitTask).State -eq 'Running') { Stop-ScheduledTask -TaskName $waitTask }

    $installOutput = & (Join-Path $source 'windows\install-plugin.ps1') -SourceRoot $source -ReleaseId $releaseId -ReceiptPath (Join-Path $WorkRoot $(if ($InstanceId) { "last-install-$InstanceId.json" } else { 'last-install.json' })) @instanceArgs | Out-String
    # -Previous: the release to wait for is the restored pin's (none = back on the shared build).
    if ($Previous) { $releaseId = (ConvertFrom-Json $installOutput).release_id }
} catch {
    if (-not $InstanceId) { throw }
    $failure = $_.Exception.Message
    $pinAfter = Get-EtchPinRelease
    try { Start-ScheduledTask -TaskName $waitTask }
    catch { throw "The install for instance '$InstanceId' failed after the stop ($failure), and starting its task $waitTask again failed too: $($_.Exception.Message)" }
    $build = if ($pinAfter -eq $pinBefore) { "its previous host build (pin: $pinBefore)" } else { "the build its pin names now ($pinAfter; before: $pinBefore)" }
    throw "The install for instance '$InstanceId' failed after the stop; the instance was started again on ${build}: $failure"
}

# Dev host: hot reload of the worker (etch dev reload) is opt-in per server.json; release installs keep it off.
# Set before Altium starts, in the default and every named instance config; all other keys stay as they are.
# Site policy keys staged by the client (dev_server_keys, e.g. governedCandidateRoots) go in the same step,
# so the new plugin never runs on its defaults. A failure here is reported but never leaves Altium stopped.
$keysScript = Join-Path $source 'windows\set-server-json-keys.ps1'
$siteKeys = Join-Path $source 'etch-dev-server-keys.json'
# Private overlay builds stage the pre-rename key map: migrate old server.json key names in place first.
$legacyKeys = Join-Path $source 'etch-overlay\etch-re-overlay\config\legacy-server-json-keys.json'
$renameConfigs = @('none')
try {
    if (Test-Path -LiteralPath $legacyKeys -PathType Leaf) {
        $renameResult = (& $keysScript @keysTarget -RenameFile $legacyKeys -Apply 6>$null | Select-Object -Last 1) | ConvertFrom-Json
        $renameConfigs = @($renameResult.files | ForEach-Object { "$($_.status)" })
    }
} catch { $renameConfigs = @('error: ' + $_.Exception.Message) }
$siteConfigs = $null
try {
    $keysResult = (& $keysScript @keysTarget -Json '{"developmentWorkerReload":true}' -Apply 6>$null | Select-Object -Last 1) | ConvertFrom-Json
    $reloadConfigs = @($keysResult.files | ForEach-Object { "$($_.status)" })
    if (Test-Path -LiteralPath $siteKeys -PathType Leaf) {
        $siteResult = (& $keysScript @keysTarget -JsonFile $siteKeys -Apply 6>$null | Select-Object -Last 1) | ConvertFrom-Json
        # set-server-json-keys.ps1 drops (and lists) additionalWorkRoots outside each instance's allowedRoots.
        $siteConfigs = @($siteResult.files | ForEach-Object { if (@($_.dropped_work_roots).Count -gt 0) { "$($_.status) (dropped additionalWorkRoots outside allowedRoots: $(@($_.dropped_work_roots) -join '; '))" } else { "$($_.status)" } })
    } else { $siteConfigs = @('none') }
} catch {
    $reloadConfigs = @('error: ' + $_.Exception.Message)
    if (-not $siteConfigs) { $siteConfigs = @('skipped') }
}
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}

Start-ScheduledTask -TaskName $launchTask
$deadline = (Get-Date).AddSeconds($WaitSeconds)
do {
    $health = $null; $ready = $null; $probeError = $null
    try { $health = Invoke-EtchProbe "$BaseUri/v1/health" } catch { $probeError = Get-EtchProbeError $_ }
    try { $ready = Invoke-EtchProbe "$BaseUri/v1/ready" } catch { $probeError = Get-EtchProbeError $_ }
    # Per instance: ready only once this instance's health reports the pinned build as loaded (a pin load failure
    # falls back to the shared build and would otherwise look like success).
    $pinned = (-not $InstanceId) -or $(if ($releaseId) { $health.host_build.release_id -eq $releaseId -and $health.host_build.source -eq 'instance-pin' } else { $health.host_build.source -eq 'shared' -and -not $health.host_build.pin })
    if ($health.status -eq 'ok' -and $ready.status -eq 'ready' -and $pinned) {
        [ordered]@{ status = 'installed'; release_id = $releaseId; instance_id = $(if ($InstanceId) { $InstanceId } else { $null }); host_build = $health.host_build; archive_sha256 = $archiveSha256; seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1); process_id = $ready.process_id; development_worker_reload = ($reloadConfigs -join ','); site_server_keys = ($siteConfigs -join ','); legacy_key_renames = ($renameConfigs -join ',') } | ConvertTo-Json
        exit 0
    }
    # The registered build tries the pin once, at Altium start, before it serves health: a pin that reports not loaded
    # with an error stays that way, so fail now instead of waiting for the timeout (HOSTPIN-NONDEFAULT).
    if ($InstanceId -and $releaseId -and $health.status -eq 'ok' -and $health.host_build.pin -and -not $health.host_build.pin.loaded -and $health.host_build.pin.error) {
        throw "Instance '$InstanceId' started but its host pin $releaseId was not loaded: $($health.host_build.pin.error) (running $($health.host_build.release_id), source $($health.host_build.source), load context '$($health.host_build.load_context)'; last probe: $probeError); roll back with etch dev install --instance $InstanceId --previous."
    }
    Start-Sleep -Seconds 2
} while ((Get-Date) -lt $deadline)
if ($InstanceId) { throw "Instance '$InstanceId' did not become ready on host build $releaseId (host_build: $($health.host_build | ConvertTo-Json -Compress -Depth 4); last probe: $probeError); roll back with etch dev install --instance $InstanceId --previous." }
throw "Altium did not become ready after installing $releaseId (last probe: $probeError; roll back with windows\rollback-release.ps1)."
