# Recovery only: close one exact process-owned blocking dialog via WM_CLOSE.
# Never invoke a guessed button, send mouse/keyboard input, or follow a replacement dialog.
# Denied account/license dialogs are left to the in-process deny/cancel policy; never clear their latch.
# -WorkDir: folder holding dialog-target.json and receiving dialog-result.txt + screenshots (the plugin passes a fresh
# per-call temp folder for system.dialog.dismiss); default = this script's folder (developer ssh path).
param([string]$WorkDir = '')
$here = if ($WorkDir) { $WorkDir } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$target = Get-Content -Raw (Join-Path $here 'dialog-target.json') | ConvertFrom-Json
$Title = [string]$target.title; $Class = [string]$target.class
$altiumPid = [int]$target.process_id
$deny = 'license|licensing|sign[\s_-]*in|signin|\blog[\s_-]*in\b|\blogin\b|\ba365\b|account|altium[\s_-]*365|enterprise[\s_-]*login|workspace[\s_-]*(login|sign)'
# Untitled windows only of these exact classes (same list as DialogRecovery.UntitledClasses; TGoldenHintForm = hint popup).
$untitled = @('TGoldenHintForm')
if (($Title -eq '' -and $Class -cnotin $untitled) -or ($Title -ne '' -and [string]::IsNullOrWhiteSpace($Title)) -or [string]::IsNullOrWhiteSpace($Class) -or $altiumPid -le 0 -or
    "$Class $Title" -match $deny -or $Class -in @('TDocumentForm', 'TApplication')) {
  'refused=target-invalid-or-denied input=0' | Set-Content (Join-Path $here 'dialog-result.txt'); exit 1
}
$altium = Get-Process -Id $altiumPid -ErrorAction SilentlyContinue
if (-not $altium -or $altium.ProcessName -ne 'X2') {
  'refused=altium-process-mismatch input=0' | Set-Content (Join-Path $here 'dialog-result.txt'); exit 1
}
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class W {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
}
"@
$found = New-Object System.Collections.ArrayList
[W]::EnumWindows({ param($h, $l)
  $p = [uint32]0; [void][W]::GetWindowThreadProcessId($h, [ref]$p)
  if ([W]::IsWindowVisible($h) -and $p -eq $altiumPid) {
    $c = New-Object System.Text.StringBuilder 256; [void][W]::GetClassName($h, $c, 256)
    $t = New-Object System.Text.StringBuilder 1024; [void][W]::GetWindowText($h, $t, 1024)
    if ($c.ToString() -eq $Class -and $t.ToString() -eq $Title) { [void]$found.Add($h) }
  }
  return $true }, [IntPtr]::Zero) | Out-Null
if ($found.Count -gt 1) {
  'refused=ambiguous-window input=0' | Set-Content (Join-Path $here 'dialog-result.txt'); exit 1
}
$bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
$bmp.Save((Join-Path $here 'screen.png'), [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
Remove-Item -ErrorAction SilentlyContinue (Join-Path $here 'dialog.png')
if ($found.Count -eq 0) {
  'found=0 input=0' | Set-Content (Join-Path $here 'dialog-result.txt'); exit 0
}
$h = [IntPtr]$found[0]
$wr = New-Object W+RECT; [void][W]::GetWindowRect($h, [ref]$wr)
$dbmp = New-Object System.Drawing.Bitmap ([Math]::Max(1, $wr.R - $wr.L)), ([Math]::Max(1, $wr.B - $wr.T))
$dg = [System.Drawing.Graphics]::FromImage($dbmp); $hdc = $dg.GetHdc(); [void][W]::PrintWindow($h, $hdc, 2); $dg.ReleaseHdc($hdc); $dg.Dispose()
$dbmp.Save((Join-Path $here 'dialog.png'), [System.Drawing.Imaging.ImageFormat]::Png); $dbmp.Dispose()
# Revalidate identity/ownership immediately before exactly one close request.
$p = [uint32]0; [void][W]::GetWindowThreadProcessId($h, [ref]$p)
$c = New-Object System.Text.StringBuilder 256; [void][W]::GetClassName($h, $c, 256)
$t = New-Object System.Text.StringBuilder 1024; [void][W]::GetWindowText($h, $t, 1024)
if ($p -ne $altiumPid -or $c.ToString() -ne $Class -or $t.ToString() -ne $Title -or
    -not [W]::IsWindowVisible($h) -or "$($c.ToString()) $($t.ToString())" -match $deny) {
  'refused=window-identity-changed input=0' | Set-Content (Join-Path $here 'dialog-result.txt'); exit 1
}
$observedUtc = [DateTime]::UtcNow.ToString('o')
$posted = [W]::PostMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
$deadline = [DateTime]::UtcNow.AddSeconds(5)
while ([W]::IsWindow($h) -and [W]::IsWindowVisible($h) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
$closed = -not [W]::IsWindow($h) -or -not [W]::IsWindowVisible($h)
"found=1 WM_CLOSE posted=$posted closed=$closed hwnd=$h process_id=$altiumPid observed_utc=$observedUtc completed_utc=$([DateTime]::UtcNow.ToString('o')) button_calls=0 mouse_calls=0 keyboard_calls=0" |
  Set-Content (Join-Path $here 'dialog-result.txt')
