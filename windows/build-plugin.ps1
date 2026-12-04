[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    # .NET 8 SDK: -Dotnet, else $env:ETCH_DOTNET, else dotnet.exe on PATH.
    [string]$Dotnet = $env:ETCH_DOTNET,
    # Altium's System folder (the SDK assemblies): default = the newest C:\Program Files\Altium\AD*\System.
    [string]$AltiumSystem = '',
    # Optional DOTNET_CLI_HOME for this build (for example a machine-wide folder when building elevated).
    [string]$DotnetCliHome = '',
    # Release profile: keeps an overlay, never the test-only host approval channel (EtchReleaseBuild=true).
    [switch]$Release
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
& $Dotnet build $project -c Release --no-incremental --disable-build-servers -m:1 -p:UseSharedCompilation=false -p:AltiumSystem=$AltiumSystem -p:RestoreIgnoreFailedSources=true "-p:EtchReleaseBuild=$(if($Release){'true'}else{'false'})"
if ($LASTEXITCODE -ne 0) { throw "Managed plugin build failed with exit code $LASTEXITCODE" }
$output = Join-Path (Split-Path -Parent $project) 'bin\Release\net8.0-windows'
Get-ChildItem -LiteralPath $output -File | Select-Object Name,Length,@{n='sha256';e={(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()}}
