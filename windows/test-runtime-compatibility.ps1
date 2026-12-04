[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$BaseUri='',
    [string]$ConfigPath='C:\ProgramData\Etch\Plugin\server.json',
    [string]$EvidencePath='C:\Etch\evidence\runtime-compatibility.json',
    [int]$WaitSeconds=240
)
$ErrorActionPreference='Stop';$compatibility=Get-Content -Raw -LiteralPath (Join-Path $SourceRoot 'distribution\compatibility.json')|ConvertFrom-Json
$config=Get-Content -Raw -LiteralPath $ConfigPath|ConvertFrom-Json;$headers=@{Authorization="Bearer $($config.bearerToken)"}
if(-not$BaseUri){$BaseUri=([string]$config.prefixes[0]).TrimEnd('/')}
$capabilities=Invoke-RestMethod -Uri "$BaseUri/v1/capabilities" -Headers $headers
$ping=& (Join-Path $SourceRoot 'windows\invoke-managed-action.ps1') -Action system.ping -ParamsJson '{}'|ConvertFrom-Json
$deadline=(Get-Date).AddSeconds($WaitSeconds);$servers=$null
do{$servers=& (Join-Path $SourceRoot 'windows\invoke-managed-action.ps1') -Action system.servers -ParamsJson '{}'|ConvertFrom-Json;if($servers.status-eq'succeeded'){break};if($servers.error.code-ne'SERVER_REGISTRY_WARMUP'){throw "Native compatibility probe failed: $($servers.error.code)"};Start-Sleep -Seconds ([Math]::Min(5,[Math]::Max(1,[int]$servers.error.details.retry_after_seconds)))}while((Get-Date)-lt$deadline)
if($null-eq$servers-or$servers.status-ne'succeeded'){throw "Native server registry did not become safe within $WaitSeconds seconds."}
foreach($job in $ping,$servers){if($job.status-ne'succeeded'){throw "Native compatibility probe failed: $($job.error.code)"}}
$missingActions=@($compatibility.required_actions|Where-Object{$_-notin@($capabilities.actions.action)})
$serverNames=@($servers.result.servers.name);$missingServers=@($compatibility.required_servers|Where-Object{$_-notin$serverNames})
$x2=Get-Process -Name X2|Select-Object -First 1;if($null-eq$x2){throw 'Altium process is not running.'};$runtime=(Get-Item -LiteralPath $x2.Path).VersionInfo.ProductVersion;$major=[int](($runtime-split'\.')[0]);$passed=$major-eq[int]$compatibility.host.major_family-and-not$missingActions-and-not$missingServers
$receipt=[ordered]@{schema='org.etch.altium-automation.runtime-compatibility';version='1.0.0';status=$(if($passed){'pass'}else{'fail'});runtime_version=$runtime;compatibility_strategy=$compatibility.host.strategy;major_family=$major;required_major_family=$compatibility.host.major_family;missing_actions=$missingActions;missing_servers=$missingServers;checked_utc=[DateTime]::UtcNow.ToString('o')}
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $EvidencePath)|Out-Null;$receipt|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $EvidencePath -Encoding UTF8;$receipt|ConvertTo-Json -Depth 8;if(-not$passed){exit 1}
