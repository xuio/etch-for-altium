[CmdletBinding()]
param(
    [string]$SourceRoot=(Split-Path -Parent $PSScriptRoot),
    [Parameter(Mandatory=$true)][string]$Wheelhouse,
    [string]$OutputRoot='C:\Etch\offline-bundles',
    [string]$ReleaseId=''
)
$ErrorActionPreference='Stop'
if(-not(Test-Path -LiteralPath $Wheelhouse)){throw "Wheelhouse not found: $Wheelhouse"}
$wheels=@(Get-ChildItem -LiteralPath $Wheelhouse -File -Filter '*.whl'|Sort-Object Name)
if($wheels.Count-eq 0){throw 'Wheelhouse contains no .whl files.'}
# The bundle installs etch itself (install.ps1 pip-installs python_packages from this wheelhouse, offline): the etch
# wheel and its runtime dependencies must be here.
foreach($pattern in 'etch_for_altium-*.whl','pillow-*.whl','resvg_py-*.whl'){if(-not($wheels|Where-Object{$_.Name -like $pattern})){throw "Wheelhouse has no $pattern (pip download etch-for-altium into it)."}}
$packageRoot=Join-Path $OutputRoot 'release-packages';New-Item -ItemType Directory -Force -Path $packageRoot|Out-Null
$args=@{SourceRoot=$SourceRoot;OutputRoot=$packageRoot}
if($ReleaseId){$args.ReleaseId=$ReleaseId}
$releaseReceipt=& (Join-Path $SourceRoot 'windows\package-release.ps1') @args|ConvertFrom-Json
if($releaseReceipt.status-ne'packaged'){throw 'Release packaging failed.'}
$stage=Join-Path ([IO.Path]::GetTempPath()) ('altium-offline-'+[guid]::NewGuid().ToString('N'))
try{
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'wheels')|Out-Null
    Copy-Item -LiteralPath $releaseReceipt.path -Destination (Join-Path $stage 'release.zip')
    Copy-Item -LiteralPath (Join-Path $SourceRoot 'windows\install-offline-workstation.ps1') -Destination (Join-Path $stage 'install.ps1')
    foreach($wheel in $wheels){Copy-Item -LiteralPath $wheel.FullName -Destination (Join-Path (Join-Path $stage 'wheels') $wheel.Name)}
    $files=@(Get-ChildItem -LiteralPath $stage -Recurse -File|Sort-Object FullName|ForEach-Object{
        [ordered]@{path=$_.FullName.Substring($stage.Length+1).Replace('\','/');length=[int64]$_.Length;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()}
    })
    $manifest=[ordered]@{schema='org.etch.altium-automation.offline-workstation-bundle';version='1.0.0';release_id=$releaseReceipt.release_id;release_sha256=$releaseReceipt.sha256;python_packages=@('etch-for-altium');files=$files;created_utc=[DateTime]::UtcNow.ToString('o')}
    [IO.File]::WriteAllText((Join-Path $stage 'offline-bundle.json'),(($manifest|ConvertTo-Json -Depth 8).Replace("`r`n","`n")+"`n"),[Text.UTF8Encoding]::new($false))
    New-Item -ItemType Directory -Force -Path $OutputRoot|Out-Null
    $output=Join-Path $OutputRoot ("altium-automation-offline-{0}.zip"-f$releaseReceipt.release_id)
    if(Test-Path -LiteralPath $output){Remove-Item -LiteralPath $output -Force}
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $output -CompressionLevel Optimal
    [ordered]@{schema=$manifest.schema;version='1.0.0';status='packaged';release_id=$releaseReceipt.release_id;path=$output;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $output).Hash.ToLowerInvariant();bytes=(Get-Item -LiteralPath $output).Length;wheel_count=$wheels.Count;release_sha256=$releaseReceipt.sha256}|ConvertTo-Json -Depth 6
}finally{if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force}}
