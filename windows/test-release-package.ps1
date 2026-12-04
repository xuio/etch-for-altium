[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$WorkRoot='C:\Etch\canaries\release-package',
    [string]$EvidencePath='C:\Etch\evidence\release-package.json',
    [switch]$SkipBuild
)
$ErrorActionPreference='Stop';New-Item -ItemType Directory -Force -Path $WorkRoot,(Split-Path -Parent $EvidencePath)|Out-Null
$package=& (Join-Path $SourceRoot 'windows\package-release.ps1') -SourceRoot $SourceRoot -OutputRoot $WorkRoot -ReleaseId "canary-$([guid]::NewGuid().ToString('N'))" -SkipBuild:$SkipBuild|ConvertFrom-Json
$installRoot=Join-Path $WorkRoot "install-$([guid]::NewGuid().ToString('N'))"
$install=& (Join-Path $SourceRoot 'windows\install-release.ps1') -PackagePath $package.path -InstallRoot $installRoot -StageOnly|ConvertFrom-Json
$release=Join-Path $install.release_root 'release.json';$compatibility=Join-Path $install.release_root 'distribution\compatibility.json';$actions=Join-Path $install.release_root 'generated\actions.json';$dialogPolicy=Join-Path $install.release_root 'config\dialog-policy-registry.json';$plugin=Join-Path $install.release_root 'plugin'
$checks=[ordered]@{package_exists=(Test-Path -LiteralPath $package.path);package_hash_matches=((Get-FileHash -Algorithm SHA256 -LiteralPath $package.path).Hash.ToLowerInvariant()-eq$package.sha256);staged=($install.status-eq'staged');compatibility_present=(Test-Path -LiteralPath $compatibility);actions_present=(Test-Path -LiteralPath $actions);dialog_policy_present=(Test-Path -LiteralPath $dialogPolicy);extension_present=(Test-Path -LiteralPath (Join-Path $plugin 'Etch.Plugin.dll'));worker_present=(Test-Path -LiteralPath (Join-Path $plugin 'Etch.Worker.dll'));provider_data_present=(Test-Path -LiteralPath (Join-Path $plugin 'Etch.ProviderData.dll'));immutable_release=(Test-Path -LiteralPath $install.release_root)}
$passed=$checks.Values-notcontains$false;$receipt=[ordered]@{schema='org.etch.altium-automation.release-package-canary';version='1.0.0';status=$(if($passed){'pass'}else{'fail'});package=$package;install=$install;checks=$checks;completed_utc=[DateTime]::UtcNow.ToString('o')}
$receipt|ConvertTo-Json -Depth 12|Set-Content -LiteralPath $EvidencePath -Encoding UTF8;$receipt|ConvertTo-Json -Depth 12;if(-not$passed){exit 1}
