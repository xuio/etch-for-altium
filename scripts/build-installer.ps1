<#
.SYNOPSIS
Build the unsigned Windows installer etch-for-altium-setup-<version>.exe (Inno Setup 6).

.DESCRIPTION
Inputs are the release wheel and plugin zip of one version, each with its attestation sidecar
(<file>.attestation.jsonl from `gh attestation download <file> --repo <owner>/<repo>`). In order:
  1. copy the four files into a fresh private staging folder (SYSTEM, Administrators and this account only);
  2. scripts/check_installer_inputs.py on the staged copies: the wheel must embed the zip's sha256 and version,
     and each sidecar must name its file's sha256; refused otherwise (no override);
  3. `gh attestation verify --bundle <sidecar> --repo <Repo>` on both staged files (signatures and workflow);
  4. bundle Python: a copy of this machine's CPython (same minor version as -PythonVersion; on CI the pinned
     actions/setup-python) without tests, IDLE, Tk and its own site-packages, then the dependencies from
     windows/installer/requirements-installer.txt (exact versions and sha256, pip --require-hashes, binary wheels
     only) and the staged wheel without dependencies;
  5. check the bundled etch imports and pins the same zip digest, re-hash the staged zip, then run ISCC.
Nothing is downloaded except the hash-pinned dependency wheels from PyPI in step 4 (build machine only).

.EXAMPLE
pwsh scripts/build-installer.ps1 -Version 1.9.0 -Wheel dist\etch_for_altium-1.9.0-py3-none-any.whl `
  -PluginZip dist\etch-plugin-1.9.0.zip -Repo xuio/etch-for-altium
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory=$true)][string]$Wheel,
    [Parameter(Mandatory=$true)][string]$PluginZip,
    # owner/repo whose release workflow must have attested both files.
    [Parameter(Mandatory=$true)][ValidatePattern('^[\w.-]+/[\w.-]+$')][string]$Repo,
    [string]$OutputDir=(Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'),
    [string]$Python='python',
    [string]$PythonVersion='3.12',
    [string]$Iscc=(Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$toolRoot=Split-Path -Parent $PSScriptRoot
$sidecarSuffix='.attestation.jsonl'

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
    if($linked -or -not $acl.AreAccessRulesProtected -or $other.Count -gt 0){throw "Private staging folder $Path is not SYSTEM + Administrators + this account only; nothing was staged."}
}
function Get-Sha256([string]$Path){(Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()}
function Invoke-Checked([string]$What,[scriptblock]$Command){
    & $Command
    if($LASTEXITCODE -ne 0){throw "$What failed (exit code $LASTEXITCODE); no installer was built."}
}

foreach($path in @($Wheel,$PluginZip,($Wheel+$sidecarSuffix),($PluginZip+$sidecarSuffix))){
    if(-not(Test-Path -LiteralPath $path -PathType Leaf)){throw "Missing input $path (each file needs its $sidecarSuffix attestation sidecar); no installer was built."}
}
if(-not(Test-Path -LiteralPath $Iscc -PathType Leaf)){throw "Inno Setup 6 compiler not found: $Iscc"}
if(-not(Get-Command gh -ErrorAction SilentlyContinue)){throw 'The GitHub CLI (gh) is required to verify the attestations; no installer was built.'}

$work=Join-Path ([IO.Path]::GetTempPath()) ('etch-installer-'+[guid]::NewGuid().ToString('N'))
try{
    New-EtchPrivateFolder $work
    $inputs=Join-Path $work 'inputs'; $payload=Join-Path $work 'payload'
    New-Item -ItemType Directory -Path $inputs,$payload,(Join-Path $payload 'plugin')|Out-Null
    foreach($path in @($Wheel,$PluginZip,($Wheel+$sidecarSuffix),($PluginZip+$sidecarSuffix))){Copy-Item -LiteralPath $path -Destination $inputs}
    $stagedWheel=Join-Path $inputs (Split-Path -Leaf $Wheel)
    $stagedZip=Join-Path $inputs (Split-Path -Leaf $PluginZip)

    # 2. Embedded digest, names, sidecars (no override).
    $checked=& $Python -I (Join-Path $PSScriptRoot 'check_installer_inputs.py') --version $Version --wheel $stagedWheel --plugin-zip $stagedZip --requirements (Join-Path $toolRoot 'windows\installer\requirements-installer.txt')
    if($LASTEXITCODE -ne 0){throw "Installer inputs refused (see REFUSED above); no installer was built."}
    $checked=($checked -join "`n")|ConvertFrom-Json
    # 3. Signatures: both files were attested by this repository's release workflow.
    foreach($file in @($stagedWheel,$stagedZip)){
        Invoke-Checked "gh attestation verify $(Split-Path -Leaf $file)" {gh attestation verify $file --bundle ($file+$sidecarSuffix) --repo $Repo}
    }

    # 4. Bundled Python: this machine's CPython, trimmed, plus the staged wheel and its dependencies.
    $pyFacts=(& $Python -I -c "import sys,json;print(json.dumps({'home':sys.base_prefix,'version':'%d.%d.%d'%sys.version_info[:3],'bits':sys.maxsize>2**32}))")|ConvertFrom-Json
    if(-not $pyFacts.version.StartsWith("$PythonVersion.")){throw "Python $($pyFacts.version) is not $PythonVersion.x"}
    if(-not $pyFacts.bits){throw 'A 64-bit Python is required.'}
    $bundled=Join-Path $payload 'python'
    & robocopy $pyFacts.home $bundled /E /NFL /NDL /NJH /NJS /NP /XJ `
        /XD (Join-Path $pyFacts.home 'Lib\site-packages') (Join-Path $pyFacts.home 'Lib\test') (Join-Path $pyFacts.home 'Lib\idlelib') `
            (Join-Path $pyFacts.home 'Lib\tkinter') (Join-Path $pyFacts.home 'Lib\turtledemo') (Join-Path $pyFacts.home 'tcl') `
            (Join-Path $pyFacts.home 'Tools') (Join-Path $pyFacts.home 'Doc') (Join-Path $pyFacts.home 'Scripts') `
            (Join-Path $pyFacts.home 'include') (Join-Path $pyFacts.home 'libs') __pycache__ `
        /XF _tkinter.pyd tcl86t.dll tk86t.dll *.pdb|Out-Null
    if($LASTEXITCODE -ge 8){throw "Copying Python from $($pyFacts.home) failed (robocopy $LASTEXITCODE)."}
    $global:LASTEXITCODE=0
    $sitePackages=Join-Path $bundled 'Lib\site-packages'
    # Dependencies: exact versions and sha256 only (check_installer_inputs.py refused an unpinned file in step 2);
    # pip refuses any wheel whose hash differs. Then the checked etch wheel itself, without resolving anything.
    $requirements=Join-Path $toolRoot 'windows\installer\requirements-installer.txt'
    Invoke-Checked 'pip install (hash-pinned dependencies)' {& $Python -I -m pip install --disable-pip-version-check --no-cache-dir --require-hashes --no-deps --only-binary=:all: --no-warn-script-location --target $sitePackages -r $requirements}
    Invoke-Checked 'pip install (etch wheel)' {& $Python -I -m pip install --disable-pip-version-check --no-cache-dir --no-deps --no-index --only-binary=:all: --no-warn-script-location --target $sitePackages $stagedWheel}
    $scripts=Join-Path $sitePackages 'bin'
    if(Test-Path -LiteralPath $scripts){Remove-Item -LiteralPath $scripts -Recurse -Force}    # build-machine paths; bin\etch.cmd replaces them
    $bundledPython=Join-Path $bundled 'python.exe'
    $pinned=& $bundledPython -I -c "import json,importlib.resources as r,PIL,resvg_py,etch_for_altium.etch_cli;print(json.loads(r.files('etch_for_altium').joinpath('release-pin.json').read_text())['sha256'])"
    if($LASTEXITCODE -ne 0 -or "$pinned".Trim() -ne $checked.plugin_zip.sha256){throw 'The bundled etch does not import or does not pin the checked plugin zip; no installer was built.'}

    # 5. Re-hash the staged zip right before it is bundled (the bytes bundled = the bytes checked).
    if((Get-Sha256 $stagedZip) -ne $checked.plugin_zip.sha256){throw "$(Split-Path -Leaf $stagedZip) changed after verification; no installer was built."}
    Copy-Item -LiteralPath $stagedZip -Destination (Join-Path $payload 'plugin')
    if((Get-Sha256 (Join-Path $payload "plugin\etch-plugin-$Version.zip")) -ne $checked.plugin_zip.sha256){throw 'The bundled plugin zip differs from the checked one; no installer was built.'}
    $record=[ordered]@{schema='org.etch.installer-inputs';version='1.0.0';etch_version=$Version;repository=$Repo;
        wheel=$checked.wheel;plugin_zip=$checked.plugin_zip;python=$pyFacts.version;created_utc=[DateTime]::UtcNow.ToString('o')}
    [IO.File]::WriteAllText((Join-Path $payload 'installer-inputs.json'),(($record|ConvertTo-Json -Depth 6).Replace("`r`n","`n")+"`n"),[Text.UTF8Encoding]::new($false))

    New-Item -ItemType Directory -Force -Path $OutputDir|Out-Null
    Invoke-Checked 'ISCC' {& $Iscc /Q "/DAppVersion=$Version" "/DPayloadDir=$payload" "/O$OutputDir" (Join-Path $toolRoot 'windows\installer\etch-for-altium.iss')}
    $exe=Join-Path $OutputDir "etch-for-altium-setup-$Version.exe"
    [ordered]@{status='built';installer=$exe;sha256=(Get-Sha256 $exe);bytes=(Get-Item -LiteralPath $exe).Length;
        plugin_zip_sha256=$checked.plugin_zip.sha256;wheel_sha256=$checked.wheel.sha256;python=$pyFacts.version}|ConvertTo-Json
}finally{if(Test-Path -LiteralPath $work){Remove-Item -LiteralPath $work -Recurse -Force}}
