[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    # .NET 8 SDK: -Dotnet, else $env:ETCH_DOTNET, else dotnet.exe on PATH.
    [string]$Dotnet = $env:ETCH_DOTNET,
    # Pinned Altium reference set: a folder with X2.EXE and System\ copied from the OLDEST supported Altium
    # ($CompileTarget below). Default: $env:ETCH_ALTIUM_REFS, else C:\Etch\altium-refs\<CompileTarget> if present.
    # Altium's binaries are proprietary: the set lives outside the repository and is never committed.
    [string]$AltiumRefs = '',
    # Development only: compile against another System folder (for example the installed Altium's). A release
    # build refuses it. Default (no reference set found) = the newest C:\Program Files\Altium\AD*\System.
    [string]$AltiumSystem = '',
    # Optional DOTNET_CLI_HOME for this build (for example a machine-wide folder when building elevated).
    [string]$DotnetCliHome = '',
    # Release profile: keeps an overlay, never the test-only host approval channel (EtchReleaseBuild=true).
    [switch]$Release,
    # Where the full dotnet output is kept. Default: $env:ETCH_BUILD_LOG (the dev install/reload scripts point it
    # at their admin-only receipts folder, which outlives the staged tree), else the plugin's obj\build-plugin.log.
    [string]$BuildLog = $env:ETCH_BUILD_LOG,
    # Build identity stamped into the plugin and worker (system.ping / /v1/health worker.build): the kind
    # (dev-reload, host-install, release; default $env:ETCH_BUILD_KIND, else ci under GitHub Actions, else unknown).
    # The commit and dirty flag come from etch-build-identity.json in SourceRoot (written by `etch dev` from the
    # developer's checkout), else from git when SourceRoot is a checkout, else unknown.
    [ValidateSet('', 'dev-reload', 'host-install', 'ci', 'release', 'unknown')][string]$BuildKind = $env:ETCH_BUILD_KIND
)
$ErrorActionPreference = 'Stop'
if ($DotnetCliHome) { $env:DOTNET_CLI_HOME = $DotnetCliHome }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$project = Join-Path $SourceRoot 'native\managed-plugin\src\Etch.Plugin\Etch.Plugin.csproj'
if (-not $Dotnet -or -not (Test-Path -LiteralPath $Dotnet)) {
    $installed = Get-Command dotnet.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $installed) { throw "No .NET 8 SDK found: pass -Dotnet <path\dotnet.exe>, set ETCH_DOTNET, or put dotnet.exe on PATH." }
    $Dotnet = $installed.Source
}
# The SDK of a release is pinned here, not in a repo global.json (which would bind every developer and gate build;
# DET-BUILD7): -Release builds only with this SDK, selected through a global.json (rollForward disable) in a private
# working folder, and fails without it. Keep equal to scripts/check_deterministic_build.sh (tests check it). The build
# stamp records the SDK used (EtchBuildSdk, system.ping worker.build.sdk).
$PinnedSdk = '8.0.424'
$sdkPinDir = $null
if ($Release) {
    $sdkPinDir = Join-Path ([IO.Path]::GetTempPath()) "etch-sdk-pin-$PID"
    New-Item -ItemType Directory -Force -Path $sdkPinDir | Out-Null
    Set-Content -LiteralPath (Join-Path $sdkPinDir 'global.json') -Value ('{"sdk":{"version":"' + $PinnedSdk + '","rollForward":"disable"}}') -Encoding ascii
    Push-Location -LiteralPath $sdkPinDir
}
# Windows PowerShell 5.1 turns native stderr into a terminating error under 'Stop': probe with 'Continue'.
$ErrorActionPreference = 'Continue'
$buildSdk = "$(@(& $Dotnet --version 2>$null) | Select-Object -First 1)".Trim()
$sdkExit = $LASTEXITCODE
$haveSdks = (@(& $Dotnet --list-sdks 2>$null) | ForEach-Object { "$_".Split(' ')[0] }) -join ', '
$ErrorActionPreference = 'Stop'
if ($Release -and ($sdkExit -ne 0 -or $buildSdk -ne $PinnedSdk)) {
    Pop-Location; Remove-Item -LiteralPath $sdkPinDir -Recurse -Force -ErrorAction SilentlyContinue
    throw "A release build needs .NET SDK $PinnedSdk; $Dotnet has: $haveSdks. Install it and pass -Dotnet <root>\dotnet.exe or set ETCH_DOTNET."
}
Write-Host "ETCH_BUILD_SDK: $buildSdk$(if ($Release) { ' (pinned)' } else { '' }) $Dotnet"
# One build serves every supported Altium: it compiles against the oldest one. Keep equal to
# etch_product.ALTIUM_COMPILE_TARGET (tests check it).
$CompileTarget = '26.10.1.5'
$refsHelp = "Copy X2.EXE and the System folder of Altium $CompileTarget to C:\Etch\altium-refs\$CompileTarget (or pass -AltiumRefs <folder> / set ETCH_ALTIUM_REFS); see docs/RELEASING.md."
# Draftsman is an Altium extension, not part of System. Its document-model assembly is pinned on its own: the
# reference set also carries Extensions\Draftsman\Altium.Designer.PcbDrawing.dll copied from Altium $DraftsmanTarget
# (the extension's file version says nothing, so the pin is its sha256). Keep both equal to
# etch_product.ALTIUM_DRAFTSMAN_REFERENCE / ALTIUM_DRAFTSMAN_SHA256 (tests check it).
$DraftsmanTarget = '26.12.2.9'
$DraftsmanSha256 = 'c3d578334439087903d2ec8a32b158870c881d31ce376d53a8a13fe7b3c35e0f'
$draftsmanHelp = "Copy Extensions\Draftsman\Altium.Designer.PcbDrawing.dll of Altium $DraftsmanTarget into the reference set (<set>\Extensions\Draftsman\); see docs/RELEASING.md."
$draftsmanArgs = @()
if ($AltiumRefs -and $AltiumSystem) { throw '-AltiumRefs and -AltiumSystem exclude each other.' }
if (-not $AltiumRefs -and -not $AltiumSystem) {
    if ($env:ETCH_ALTIUM_REFS) { $AltiumRefs = $env:ETCH_ALTIUM_REFS }
    elseif (Test-Path -LiteralPath "C:\Etch\altium-refs\$CompileTarget\System") { $AltiumRefs = "C:\Etch\altium-refs\$CompileTarget" }
}
if ($AltiumRefs) {
    $refsExe = Join-Path $AltiumRefs 'X2.EXE'
    $AltiumSystem = Join-Path $AltiumRefs 'System'
    if (-not (Test-Path -LiteralPath $refsExe) -or -not (Test-Path -LiteralPath (Join-Path $AltiumSystem 'Altium.SDK.dll'))) {
        throw "The Altium reference set '$AltiumRefs' is missing or incomplete (needs X2.EXE and System\Altium.SDK.dll). $refsHelp"
    }
    $info = (Get-Item -LiteralPath $refsExe).VersionInfo
    $refsVersion = '{0}.{1}.{2}.{3}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart
    if ($Release -and $refsVersion -ne $CompileTarget) {
        throw "A release build compiles against Altium $CompileTarget; the reference set '$AltiumRefs' is Altium $refsVersion. $refsHelp"
    }
    Write-Host "Compiling against the Altium $refsVersion reference set in $AltiumRefs"
    $draftsman = Join-Path $AltiumRefs 'Extensions\Draftsman\Altium.Designer.PcbDrawing.dll'
    if (Test-Path -LiteralPath $draftsman) {
        $draftsmanSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $draftsman).Hash.ToLowerInvariant()
        if ($Release -and $draftsmanSha -ne $DraftsmanSha256) {
            throw "The reference set's Draftsman extension ($draftsman) is not the pinned one of Altium $DraftsmanTarget (sha256 $draftsmanSha). $draftsmanHelp"
        }
        $draftsmanArgs = @("-p:EtchDraftsmanAssembly=$draftsman")
        Write-Host "Draftsman extension: $draftsman"
    } elseif ($Release) {
        throw "A release build compiles against the pinned Draftsman extension of Altium $DraftsmanTarget, and the reference set has none. $draftsmanHelp"
    }
} elseif ($Release) {
    throw "A release build compiles against the pinned Altium $CompileTarget reference set, not an installed Altium, and none was found. $refsHelp"
}
if (-not $AltiumSystem) {
    $AltiumSystem = Get-ChildItem -LiteralPath 'C:\Program Files\Altium' -Directory -Filter 'AD*' -ErrorAction SilentlyContinue |
        Sort-Object { [int]('0' + ($_.Name -replace '\D', '')) } -Descending |
        ForEach-Object { Join-Path $_.FullName 'System' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $AltiumSystem) { throw "Altium's System folder was not found under C:\Program Files\Altium; pass -AltiumSystem <folder>." }
}
if (-not (Test-Path -LiteralPath $project)) { throw "Project not found: $project" }
# Single-node build without the persistent Roslyn build server: keeps memory use low next to a running Altium.
# --no-incremental: the reloadable worker links source files from the plugin project, and MSBuild does not
# always notice an edit to a linked file. A stale worker would advertise a hash that does not match its source.
if (-not $BuildLog) { $BuildLog = Join-Path (Split-Path -Parent $project) 'obj\build-plugin.log' }
$buildLogFolder = Split-Path -Parent $BuildLog
if ($buildLogFolder -and -not (Test-Path -LiteralPath $buildLogFolder)) { New-Item -ItemType Directory -Path $buildLogFolder | Out-Null }
if (-not $BuildKind) { $BuildKind = if ($env:GITHUB_ACTIONS -eq 'true') { 'ci' } else { 'unknown' } }
$buildCommit = 'unknown'; $buildDirty = 'unknown'; $buildTime = 'unknown'
$identityFile = Join-Path $SourceRoot 'etch-build-identity.json'
if (Test-Path -LiteralPath $identityFile) {
    $identity = Get-Content -LiteralPath $identityFile -Raw | ConvertFrom-Json
    if ("$($identity.commit)" -match '^[0-9a-f]{40}$') { $buildCommit = "$($identity.commit)" }
    if ($identity.dirty -is [bool]) { $buildDirty = "$($identity.dirty)".ToLowerInvariant() }
    # OBS2: built_at = committer time of the commit (UTC), deterministic (DET-BUILD1); never the wall clock.
    if ("$($identity.built_at)" -match '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$') { $buildTime = "$($identity.built_at)" }
} elseif ((Test-Path -LiteralPath (Join-Path $SourceRoot '.git')) -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    $head = (& git.exe -C $SourceRoot rev-parse HEAD 2>$null | Select-Object -First 1)
    if ("$head" -match '^[0-9a-f]{40}$') {
        $buildCommit = "$head"
        $buildDirty = if (@(& git.exe -C $SourceRoot status --porcelain 2>$null).Count -gt 0) { 'true' } else { 'false' }
        $epoch = (& git.exe -C $SourceRoot log -1 --format=%ct HEAD 2>$null | Select-Object -First 1)
        if ("$epoch" -match '^\d+$') { $buildTime = [DateTimeOffset]::FromUnixTimeSeconds([long]"$epoch").UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ') }
    }
}
$identityArgs = @("-p:EtchBuildCommit=$buildCommit", "-p:EtchBuildDirty=$buildDirty", "-p:EtchBuildKind=$BuildKind", "-p:EtchBuildTimeUtc=$buildTime")
& $Dotnet build $project -c Release --no-incremental --disable-build-servers -m:1 -p:UseSharedCompilation=false -p:AltiumSystem=$AltiumSystem -p:RestoreIgnoreFailedSources=true "-p:EtchReleaseBuild=$(if($Release){'true'}else{'false'})" @draftsmanArgs @identityArgs | Tee-Object -FilePath $BuildLog
$buildExit = $LASTEXITCODE
if ($sdkPinDir) { Pop-Location; Remove-Item -LiteralPath $sdkPinDir -Recurse -Force -ErrorAction SilentlyContinue }
if ($buildExit -ne 0) {
    # Callers capture or drop this script's output (dev install: | Out-Null; dev reload: @(...)), so the first
    # compiler errors and the kept log go to the host stream, which reaches the client's reply (VM-BUILD-SILENT).
    $rootPrefix = $SourceRoot.TrimEnd('\') + '\'
    $errors = @(Select-String -LiteralPath $BuildLog -Pattern ':\s*(fatal )?error [A-Z]+[0-9]+' -ErrorAction SilentlyContinue |
        ForEach-Object { $line = $_.Line.Trim().Replace($rootPrefix, '') -replace '\s+\[[^\]]+\.csproj\]$', ''; $line.Substring(0, [Math]::Min(300, $line.Length)) } |
        Select-Object -Unique | Select-Object -First 20)
    foreach ($e in $errors) { Write-Host "ETCH_BUILD_ERROR: $e" }
    Write-Host "ETCH_BUILD_LOG: $BuildLog"
    throw "Managed plugin build failed with exit code $buildExit ($($errors.Count) compiler error line(s) above; full log: $BuildLog)"
}
# The build compiles for the .NET runtime of the Altium it targets (net10.0-windows against 26.12): take the newest build folder.
$releaseBin = Join-Path (Split-Path -Parent $project) 'bin\Release'
$built = @(Get-ChildItem -LiteralPath $releaseBin -Directory -Filter 'net*-windows' -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll') } | Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll')).LastWriteTimeUtc } -Descending)
$output = if ($built.Count -gt 0) { $built[0].FullName } else { Join-Path $releaseBin 'net8.0-windows' }
Get-ChildItem -LiteralPath $output -File | Select-Object Name,Length,@{n='sha256';e={(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()}}
