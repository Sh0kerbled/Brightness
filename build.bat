@echo off
cd /d "%~dp0"
taskkill /f /im Brightness.exe >nul 2>&1 && ping -n 2 127.0.0.1 >nul
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize /win32icon:Brightness.ico /resource:Brightness.ico /r:System.Management.dll /r:Accessibility.dll /out:Brightness.exe Brightness.cs
if errorlevel 1 (pause) else start "" Brightness.exe
