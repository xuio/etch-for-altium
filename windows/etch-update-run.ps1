# etch update: runs an already VERIFIED etch installer and reports the result.
#
# `etch update install` (etch_update.start_install) checks the installer's sha256 against the digest GitHub reports and
# its Ed25519 signature against the key shipped with etch, copies this script next to it (a folder in the user's own
# profile) and starts it hidden; then that etch process exits, because the installer swaps the folder it runs from.
# This script:
#   0. first writes helper.started next to -InputPath and keeps it open (etch reports UPDATE_INSTALL_NOT_STARTED when
#      the file never appears; the next update check leaves a folder alone while its helper holds that file);
#   1. waits until the etch process that started it has exited;
#   2. waits until Altium Designer is closed: it asks the user to save and close Altium and NEVER closes Altium itself
#      (Cancel = install later);
#   3. asks the user to close etch processes still running from the etch folder (for example the etch MCP server of
#      Claude Desktop), because the installer cannot replace a folder that is in use;
#   4. hashes the installer again and runs it only when the sha256 is unchanged (silent, with the previous choices;
#      Windows asks for administrator rights);
#   5. writes -ResultPath, deletes the download folder (retrying while the installer still holds it; only a run that
#      never started keeps it, and the next update check removes it) and reports the result. A declined administrator
#      prompt (Windows error 1223, or setup exit code 1 without a log) is reported as such.
# Its input is -InputPath, a JSON file next to the installer: installer, sha256, arguments (one command line), app,
# version, result_path, log_path, wait_pid. A JSON file, so no path or argument is re-quoted on a command line.
param([Parameter(Mandatory = $true)][string]$InputPath, [int]$AltiumWaitHours = 8)
$ErrorActionPreference = 'Stop'
$Marker = Join-Path (Split-Path -Parent $InputPath) 'helper.started'
$MarkerHandle = [System.IO.File]::Open($Marker, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write,
    [System.IO.FileShare]::Read)
$pidBytes = [System.Text.Encoding]::ASCII.GetBytes([string]$PID)
$MarkerHandle.Write($pidBytes, 0, $pidBytes.Length)
$MarkerHandle.Flush()
Add-Type -AssemblyName System.Windows.Forms
$run = Get-Content -LiteralPath $InputPath -Raw -Encoding UTF8 | ConvertFrom-Json
$Installer = [string]$run.installer
$Sha256 = [string]$run.sha256
$Arguments = [string]$run.arguments
$App = [string]$run.app
$Version = [string]$run.version
$ResultPath = [string]$run.result_path
$LogPath = [string]$run.log_path
$WaitPid = [int]$run.wait_pid

function Show-Box([string]$Text, [string]$Buttons = 'OK', [string]$Icon = 'Information') {
    $owner = New-Object System.Windows.Forms.Form
    $owner.TopMost = $true
    try {
        return [System.Windows.Forms.MessageBox]::Show($owner, $Text, 'etch update',
            [System.Windows.Forms.MessageBoxButtons]::$Buttons, [System.Windows.Forms.MessageBoxIcon]::$Icon)
    } finally { $owner.Dispose() }
}

# The installer (or a virus scanner) can hold the exe for a moment after it exited: retry for up to 30 s.
function Remove-Download {
    $MarkerHandle.Dispose()
    $folder = Split-Path -Parent $Installer
    if ((Split-Path -Leaf $folder) -notlike 'etch-update-*') { return }
    # Step out of the folder first: Windows cannot remove a folder that is this process's working directory.
    $outside = Split-Path -Parent $folder
    Set-Location -LiteralPath $outside
    [System.IO.Directory]::SetCurrentDirectory($outside)
    for ($try = 0; $try -lt 30; $try++) {
        Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $folder)) { return }
        Start-Sleep -Seconds 1
    }
}

function Finish([string]$Status, [int]$ExitCode, [string]$Text, [string]$Icon = 'Information', [switch]$KeepDownload) {
    $record = [ordered]@{ version = $Version; status = $Status; exit_code = $ExitCode; time = (Get-Date).ToString('o') }
    try { $record | ConvertTo-Json | Set-Content -LiteralPath $ResultPath -Encoding UTF8 } catch { }
    if (-not $KeepDownload) { Remove-Download }
    if ($Text) { [void](Show-Box $Text 'OK' $Icon) }
    exit $ExitCode
}

$DeclinedText = 'The update was not installed: administrator permission was declined. etch will ask again later.'

function Test-Declined($ErrorRecord) {
    for ($e = $ErrorRecord.Exception; $e; $e = $e.InnerException) {
        if ($e -is [System.ComponentModel.Win32Exception] -and $e.NativeErrorCode -eq 1223) { return $true }
    }
    return $false
}

if ($WaitPid -gt 0) { Wait-Process -Id $WaitPid -Timeout 120 -ErrorAction SilentlyContinue }

# Altium Designer (X2.exe) must be closed: the installer refuses while it runs (exit code 7). Ask, then wait.
if (Get-Process -Name 'X2' -ErrorAction SilentlyContinue) {
    $answer = Show-Box ("Altium Designer is running.`n`nSave your work and close Altium (File > Exit). etch $Version is " +
        "installed as soon as Altium is closed.`n`nOK: wait for Altium to close.`nCancel: install later (etch asks " +
        "again at the next daily check).") 'OKCancel' 'Information'
    if ($answer -ne [System.Windows.Forms.DialogResult]::OK) { Finish 'cancelled' 2 '' }
    $deadline = (Get-Date).AddHours($AltiumWaitHours)
    while (Get-Process -Name 'X2' -ErrorAction SilentlyContinue) {
        if ((Get-Date) -gt $deadline) {
            Finish 'altium-still-running' 7 "Altium Designer was not closed within $AltiumWaitHours hours. etch $Version was not installed; etch asks again at the next daily check." 'Warning'
        }
        Start-Sleep -Seconds 5
    }
}

# etch processes running from the etch folder (the MCP server of Claude Desktop / Claude Code, a terminal command).
$pythonDir = (Join-Path $App 'python') + '\'
while ($true) {
    $busy = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($pythonDir, [System.StringComparison]::OrdinalIgnoreCase) })
    if ($busy.Count -eq 0) { break }
    $list = ($busy | Select-Object -First 10 | ForEach-Object { "  $($_.Name) (pid $($_.ProcessId))" }) -join "`n"
    if ($busy.Count -gt 10) { $list += "`n  ... and $($busy.Count - 10) more" }
    $answer = Show-Box ("etch is still running in $($busy.Count) process(es):`n$list`n`n(for example the etch MCP server " +
        "of Claude Desktop or Claude Code, or an etch command in a terminal).`n`nClose Claude Desktop / Claude Code and " +
        "the etch commands, then click Retry. Cancel: install later.") 'RetryCancel' 'Warning'
    if ($answer -ne [System.Windows.Forms.DialogResult]::Retry) { Finish 'cancelled' 2 '' }
}

$actual = (Get-FileHash -LiteralPath $Installer -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $Sha256.ToLowerInvariant()) {
    Finish 'digest-mismatch' 3 "The downloaded installer changed after it was verified. Nothing was installed." 'Error'
}

# A log left by an earlier run must not make a declined prompt look like a setup failure.
Remove-Item -LiteralPath $LogPath -Force -ErrorAction SilentlyContinue
try {
    $process = Start-Process -FilePath $Installer -ArgumentList $Arguments -Wait -PassThru
    $code = $process.ExitCode
} catch {
    if (Test-Declined $_) { Finish 'declined' 1223 $DeclinedText 'Warning' }
    Finish 'not-started' 2 "The etch installer did not start ($($_.Exception.Message)). Nothing was installed; etch asks again at the next daily check." 'Warning' -KeepDownload
}
# The installer elevates itself: when the administrator prompt is declined it exits 1 (or 1223) before writing a log.
if (($code -eq 1223) -or (($code -eq 1) -and -not (Test-Path -LiteralPath $LogPath))) {
    Finish 'declined' $code $DeclinedText 'Warning'
}
switch ($code) {
    0 { Finish 'installed' 0 "etch $Version is installed. Restart Claude Desktop / Claude Code to load the new etch MCP server." }
    7 { Finish 'altium-running' 7 "Altium Designer was started during the update. Nothing was changed; close Altium and run: etch update install" 'Warning' }
    default { Finish 'failed' $code "The etch installer stopped (exit code $code). The previous etch keeps working.`n`nLog: $LogPath" 'Error' }
}
