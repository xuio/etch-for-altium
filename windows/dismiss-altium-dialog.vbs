' Runs dismiss-altium-dialog.ps1 without any visible window (style 0) and waits for it.
Set shell = CreateObject("WScript.Shell")
folder = CreateObject("Scripting.FileSystemObject").GetParentFolderName(WScript.ScriptFullName)
shell.Run "powershell -NoProfile -ExecutionPolicy Bypass -File """ & folder & "\dismiss-altium-dialog.ps1""", 0, True
