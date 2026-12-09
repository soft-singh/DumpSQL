@echo off
rem Double-click to run Publish.ps1 (arguments are passed through).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Publish.ps1" %*
exit /b %ERRORLEVEL%
