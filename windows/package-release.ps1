[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$OutputRoot='C:\Etch\packages',
    [string]$ReleaseId='',
    [string]$Python='python.exe',
    # The pinned Altium reference set for the build (-AltiumRefs; default ETCH_ALTIUM_REFS or C:\Etch\altium-refs\<version>).
    [string]$AltiumRefs='',
    [switch]$SkipBuild
)
$ErrorActionPreference='Stop'
# Markers that never belong in a release build: the test-only host approval channel and the pre-rename names
# (etch_setup.TEST_CHANNEL_MARKERS + LEGACY_NAME_MARKERS):
# ASCII metadata names and UTF-16 string literals (both byte alignments).
function Get-EtchTestChannelHits([string[]]$Paths){
    foreach($path in $Paths){
        $bytes=[IO.File]::ReadAllBytes($path)
        $texts=@([Text.Encoding]::ASCII.GetString($bytes),[Text.Encoding]::Unicode.GetString($bytes),[Text.Encoding]::Unicode.GetString($bytes,1,$bytes.Length-1))
        foreach($marker in 'test.host.','RequirePermitted',('org.bal'+'dower')){if(@($texts|Where-Object{$_.Contains($marker)}).Count -gt 0){"$(Split-Path -Leaf $path): $marker"}}
    }
}
# Release profile: the overlay stays (ECO apply), the test-only approval channel never ships.
if(-not $SkipBuild){$refs=@{};if($AltiumRefs){$refs.AltiumRefs=$AltiumRefs};$null=& (Join-Path $SourceRoot 'windows\build-plugin.ps1') -SourceRoot $SourceRoot -Release -BuildKind release @refs;if($LASTEXITCODE-ne0){throw 'Managed extension build failed.'}}
& $Python (Join-Path $SourceRoot 'scripts\generate_api_surface.py') --check;if($LASTEXITCODE-ne0){throw 'Generated API artifacts are stale.'}
$project=Get-Content -Raw -LiteralPath (Join-Path $SourceRoot 'pyproject.toml')
$version=[regex]::Match($project,'(?m)^version\s*=\s*"([^"]+)"').Groups[1].Value
if(-not $version){throw 'Could not read package version from pyproject.toml.'}
$build=Join-Path $SourceRoot 'native\managed-plugin\src\Etch.Plugin\bin\Release\net8.0-windows'
$extension=Join-Path $build 'Etch.Plugin.dll';$worker=Join-Path $build 'Etch.Worker.dll';$provider=Join-Path $build 'Etch.ProviderData.dll'
foreach($path in $extension,$worker,$provider){if(-not(Test-Path -LiteralPath $path)){throw "Required build artifact is missing: $path"}}
$testChannel=@(Get-EtchTestChannelHits @($extension,$worker,$provider))
if($testChannel.Count -gt 0){throw "The build is not a release build: test-only approval channel or pre-rename names ($($testChannel -join '; ')); rebuild with build-plugin.ps1 -Release."}
$extensionHash=(Get-FileHash -Algorithm SHA256 -LiteralPath $extension).Hash.ToLowerInvariant()
if(-not $ReleaseId){$ReleaseId="$version-$($extensionHash.Substring(0,12))"}
if($ReleaseId-notmatch'^[A-Za-z0-9_.-]{1,96}$'){throw 'ReleaseId contains unsupported characters.'}
New-Item -ItemType Directory -Force -Path $OutputRoot|Out-Null
$stage=Join-Path $OutputRoot ".$ReleaseId-$([guid]::NewGuid().ToString('N')).staging";$payload=Join-Path $stage 'payload'
New-Item -ItemType Directory -Force -Path $payload,(Join-Path $payload 'plugin')|Out-Null
try{
    foreach($directory in 'config','distribution','fixtures','generated','schemas','src'){
        Copy-Item -LiteralPath (Join-Path $SourceRoot $directory) -Destination $payload -Recurse -Force
    }
    # scripts/ and windows/: an explicit allowlist (what the installed release and src/ call), so internal
    # campaign or lab scripts never reach a release zip.
    $shipped=@{
        'scripts'=@('action_params.py','generate_api_surface.py','stamp_release_pin.py')
        'windows'=@('configure-managed-http-listener.ps1','dismiss-altium-dialog.ps1','dismiss-altium-dialog.vbs',
            'install-offline-workstation.ps1','install-plugin.ps1','install-release.ps1','invoke-managed-action.ps1',
            'new-managed-api-certificate.ps1','rollback-managed-plugin.ps1','rollback-release.ps1',
            'run-managed-altium-watchdog.ps1','start-managed-altium.ps1','test-runtime-compatibility.ps1',
            'uninstall-managed-plugin.ps1')
    }
    foreach($directory in $shipped.Keys){
        $target=Join-Path $payload $directory;New-Item -ItemType Directory -Force -Path $target|Out-Null
        foreach($name in $shipped[$directory]){Copy-Item -LiteralPath (Join-Path (Join-Path $SourceRoot $directory) $name) -Destination $target -Force}
    }
    New-Item -ItemType Directory -Force -Path (Join-Path $payload 'docs')|Out-Null
    Copy-Item -Path (Join-Path $SourceRoot 'docs\*.md') -Destination (Join-Path $payload 'docs') -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $payload 'native\managed-plugin\manifest')|Out-Null
    Copy-Item -Path (Join-Path $SourceRoot 'native\managed-plugin\manifest\*') -Destination (Join-Path $payload 'native\managed-plugin\manifest') -Force
    Copy-Item -LiteralPath (Join-Path $SourceRoot 'README.md'),(Join-Path $SourceRoot 'pyproject.toml'),(Join-Path $SourceRoot 'LICENSE') -Destination $payload
    Copy-Item -LiteralPath $extension,$worker,$provider -Destination (Join-Path $payload 'plugin')
    foreach($name in 'Etch.Plugin.pdb','Etch.Worker.pdb','Etch.ProviderData.pdb'){$path=Join-Path $build $name;if(Test-Path -LiteralPath $path){Copy-Item -LiteralPath $path -Destination (Join-Path $payload 'plugin')}}
    $files=@(Get-ChildItem -LiteralPath $payload -File -Recurse|Sort-Object FullName|ForEach-Object{
        [ordered]@{path=$_.FullName.Substring($payload.Length+1).Replace('\','/');length=$_.Length;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()}
    })
    $manifest=[ordered]@{schema='org.etch.altium-automation.release';version='1.0.0';release_id=$ReleaseId;package_version=$version;created_utc=[DateTime]::UtcNow.ToString('o');extension_sha256=$extensionHash;test_host_approvals=$false;legacy_names=$false;compatibility='distribution/compatibility.json';files=$files}
    $manifest|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $stage 'release.json') -Encoding UTF8
    $zip=Join-Path $OutputRoot "altium-automation-$ReleaseId.zip";if(Test-Path -LiteralPath $zip){throw "Immutable package already exists: $zip"}
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
    $receipt=[ordered]@{schema='org.etch.altium-automation.package-receipt';version='1.0.0';status='packaged';release_id=$ReleaseId;package_version=$version;path=$zip;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant();file_count=$files.Count;extension_sha256=$extensionHash}
    $receipt|ConvertTo-Json -Depth 6
}finally{if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}}
