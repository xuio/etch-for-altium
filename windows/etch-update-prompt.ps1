# etch update prompt: shows the release notes of a newer etch and asks what to do.
#
# Started hidden by `etch update check --background` (etch_update.prompt). Reads -InputPath, a JSON file
# {current, latest, url, notes} written by etch into the user's own update folder, and prints exactly one word on
# stdout: install, later or skip. Closing the window counts as later. It changes nothing itself.
param([Parameter(Mandatory = $true)][string]$InputPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$info = Get-Content -LiteralPath $InputPath -Raw -Encoding UTF8 | ConvertFrom-Json
$form = New-Object System.Windows.Forms.Form
$form.Text = 'etch update'
$form.StartPosition = 'CenterScreen'
$form.Size = New-Object System.Drawing.Size(640, 520)
$form.MinimumSize = New-Object System.Drawing.Size(480, 360)
$form.TopMost = $true
$form.Tag = 'later'
$form.ShowInTaskbar = $true

$title = New-Object System.Windows.Forms.Label
$title.Text = "A new version of etch is available."
$title.Font = New-Object System.Drawing.Font($form.Font.FontFamily, 11, [System.Drawing.FontStyle]::Bold)
$title.AutoSize = $true
$title.Location = New-Object System.Drawing.Point(16, 14)
$form.Controls.Add($title)

$subtitle = New-Object System.Windows.Forms.Label
$subtitle.Text = "etch $($info.latest) is available - you have $($info.current). Would you like to install it now? " +
    "Altium Designer must be closed for the install; etch waits for it and never closes it."
$subtitle.Location = New-Object System.Drawing.Point(16, 42)
$subtitle.Size = New-Object System.Drawing.Size(592, 36)
$subtitle.Anchor = 'Top, Left, Right'
$form.Controls.Add($subtitle)

$notesLabel = New-Object System.Windows.Forms.Label
$notesLabel.Text = 'Release notes:'
$notesLabel.AutoSize = $true
$notesLabel.Location = New-Object System.Drawing.Point(16, 84)
$form.Controls.Add($notesLabel)

$notes = New-Object System.Windows.Forms.TextBox
$notes.Multiline = $true
$notes.ReadOnly = $true
$notes.ScrollBars = 'Vertical'
$notes.WordWrap = $true
$notes.Text = [string]$info.notes
$notes.Location = New-Object System.Drawing.Point(16, 104)
$notes.Size = New-Object System.Drawing.Size(592, 300)
$notes.Anchor = 'Top, Bottom, Left, Right'
$form.Controls.Add($notes)

$link = New-Object System.Windows.Forms.LinkLabel
$link.Text = 'Release page'
$link.AutoSize = $true
$link.Location = New-Object System.Drawing.Point(16, 414)
$link.Anchor = 'Bottom, Left'
# Only the GitHub release page that etch built from the version; never a URL taken from the notes.
if ([string]$info.url -like 'https://github.com/*') {
    $link.Add_LinkClicked({ Start-Process ([string]$info.url) })
} else { $link.Enabled = $false }
$form.Controls.Add($link)

function Add-Choice([string]$Text, [string]$Value, [int]$Right) {
    $button = New-Object System.Windows.Forms.Button
    $button.Text = $Text
    $button.Size = New-Object System.Drawing.Size(140, 30)
    $button.Location = New-Object System.Drawing.Point(($form.ClientSize.Width - $Right), ($form.ClientSize.Height - 44))
    $button.Anchor = 'Bottom, Right'
    $button.Tag = $Value
    # The choice travels in Tag ($this is the button), so no closure or script-scope variable is involved.
    $button.Add_Click({ $owner = $this.FindForm(); $owner.Tag = $this.Tag; $owner.Close() })
    $form.Controls.Add($button)
    return $button
}
$skip = Add-Choice 'Skip This Version' 'skip' 462
$later = Add-Choice 'Remind Me Later' 'later' 312
$install = Add-Choice 'Install Update' 'install' 162
$form.AcceptButton = $install
$form.CancelButton = $later
$form.Add_Shown({ $form.Activate(); $install.Focus() })

[void]$form.ShowDialog()
[Console]::Out.WriteLine([string]$form.Tag)
