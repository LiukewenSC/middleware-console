' C:\Java\DB\launch-hidden.vbs
' Usage: wscript.exe //nologo launch-hidden.vbs <workdir> <command> [args...]
' Launches a process in a hidden window, detached from the caller's console.
Set sh = CreateObject("WScript.Shell")
If WScript.Arguments.Count < 2 Then WScript.Quit 1
sh.CurrentDirectory = WScript.Arguments(0)
cmd = ""
For i = 1 To WScript.Arguments.Count - 1
    If i > 1 Then cmd = cmd & " "
    cmd = cmd & """" & WScript.Arguments(i) & """"
Next
sh.Run cmd, 0, False
