Set WshShell = CreateObject("WScript.Shell")
strScriptDir = Left(WScript.ScriptFullName, InStrRev(WScript.ScriptFullName, "\") - 1)
strCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & strScriptDir & "\launch-local.ps1"""
WshShell.Run strCmd, 0, False
