@echo off
cd /d "%~dp0"
taskkill /f /im BarghWidget.exe >nul 2>&1
timeout /t 1 >nul
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 /target:winexe /win32icon:app.ico /resource:lowpower.wav,lowpower.wav /out:BarghWidget.exe /r:System.Web.Extensions.dll /r:System.Security.dll BarghWidget.cs
if errorlevel 1 (pause) else (start "" BarghWidget.exe)
