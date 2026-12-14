' C:\Java\DB\db-panel.vbs
' Launches the database control panel (WinForms) without a console window.
Option Explicit
Dim fso, sh, root, ps, script
Set fso = CreateObject("Scripting.FileSystemObject")
root = fso.GetParentFolderName(WScript.ScriptFullName)
Set sh = CreateObject("WScript.Shell")
ps = sh.ExpandEnvironmentStrings("%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe")
script = root & "\db-panel.ps1"
sh.CurrentDirectory = root
sh.Run """" & ps & """ -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File """ & script & """", 1, False
