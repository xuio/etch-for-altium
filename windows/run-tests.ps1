[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$Python='C:\Etch\.venv\Scripts\python.exe',
    [string]$Selection='',
    [string[]]$PytestArguments=@()
)
$ErrorActionPreference='Stop'
$env:PYTHONUTF8='1'
$env:PYTHONIOENCODING='utf-8'
$env:PYTHONPATH=(Join-Path $SourceRoot 'src') + [IO.Path]::PathSeparator + (Join-Path $SourceRoot 'tests')
$target=if($Selection){$Selection}else{Join-Path $SourceRoot 'tests'}
& $Python -m pytest -q $target @PytestArguments
if($LASTEXITCODE-ne 0){throw "Tests failed with exit code $LASTEXITCODE"}
