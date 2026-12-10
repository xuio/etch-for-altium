# Runs the etch-runtime-pick block of windows/deploy-managed-worker.ps1 against fake Altium installs and fake build
# folders under -Root, and prints one JSON line per case: {"case":..., "result":<leaf or "refused">, "message":...}.
# Usage: powershell -NoProfile -File runtime-pick-harness.ps1 -Script <deploy-managed-worker.ps1> -Root <empty folder>
param([Parameter(Mandatory)][string]$Script,[Parameter(Mandatory)][string]$Root)
$ErrorActionPreference='Stop'
$text=[IO.File]::ReadAllText($Script)
$start=$text.IndexOf('# >>> etch-runtime-pick');$end=$text.IndexOf('# <<< etch-runtime-pick')
if($start -lt 0 -or $end -le $start){throw 'etch-runtime-pick block not found'}
. ([scriptblock]::Create($text.Substring($start,$end-$start)))

function New-FakeAltium([string]$Root,[string]$Name,[string]$Version){
    $system=Join-Path (Join-Path $Root $Name) 'System';$null=New-Item -ItemType Directory -Force -Path $system
    $bytes=[Text.Encoding]::ASCII.GetBytes("MZ`0`0 .NETCoreApp,Version=v$Version`0 tail")
    [IO.File]::WriteAllBytes((Join-Path $system 'Altium.SDK.dll'),$bytes);$system
}
function New-FakeBuild([string]$Bin,[string]$Leaf,[datetime]$WrittenUtc){
    $folder=Join-Path $Bin $Leaf;$null=New-Item -ItemType Directory -Force -Path $folder
    $dll=Join-Path $folder 'Etch.Plugin.dll';[IO.File]::WriteAllText($dll,'x');[IO.File]::SetLastWriteTimeUtc($dll,$WrittenUtc);$folder
}
function Invoke-Case([string]$Name,[scriptblock]$Pick){
    try{$picked=& $Pick;[ordered]@{case=$Name;result=(Split-Path -Leaf $picked);message=''}|ConvertTo-Json -Compress}
    catch{[ordered]@{case=$Name;result='refused';message=$_.Exception.Message}|ConvertTo-Json -Compress}
}

$bin=Join-Path $Root 'bin\Release'
$null=New-FakeBuild $bin 'net8.0-windows' ([datetime]::UtcNow.AddHours(-2))
$null=New-FakeBuild $bin 'net10.0-windows' ([datetime]::UtcNow)   # newest: built against 26.12
$mixed=Join-Path $Root 'mixed';$sys2610=New-FakeAltium $mixed 'AD25' '8.0';$sys2612=New-FakeAltium $mixed 'AD26' '10.0'
$only2610=Join-Path $Root 'only2610';$null=New-FakeAltium $only2610 'AD25' '8.0'
$none=Join-Path $Root 'none';$null=New-Item -ItemType Directory -Force -Path $none

Invoke-Case 'skipbuild_target_2610_takes_net8' { Select-EtchBuildOutput $bin '' $true $sys2610 $mixed }
Invoke-Case 'skipbuild_target_2612_takes_net10' { Select-EtchBuildOutput $bin '' $true $sys2612 $mixed }
Invoke-Case 'skipbuild_single_install_2610_takes_net8' { Select-EtchBuildOutput $bin '' $true '' $only2610 }
Invoke-Case 'skipbuild_mixed_installs_refused' { Select-EtchBuildOutput $bin '' $true '' $mixed }
Invoke-Case 'skipbuild_no_altium_refused' { Select-EtchBuildOutput $bin '' $true '' $none }
Invoke-Case 'skipbuild_explicit_net10_for_2610_refused' { Select-EtchBuildOutput $bin (Join-Path $bin 'net10.0-windows') $true $sys2610 $mixed }
Invoke-Case 'skipbuild_explicit_net8_for_2612_allowed' { Select-EtchBuildOutput $bin (Join-Path $bin 'net8.0-windows') $true $sys2612 $mixed }
$only10=Join-Path $Root 'only10\bin\Release';$null=New-FakeBuild $only10 'net10.0-windows' ([datetime]::UtcNow)
Invoke-Case 'skipbuild_missing_target_build_refused' { Select-EtchBuildOutput $only10 '' $true $sys2610 $mixed }
Invoke-Case 'fresh_build_takes_newest' { Select-EtchBuildOutput $bin '' $false '' $mixed }
