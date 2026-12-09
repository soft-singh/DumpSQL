@echo off
rem Double-click to run RemoveObsoleteFiles.ps1 (arguments are passed through).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0RemoveObsoleteFiles.ps1" %*
exit /b %ERRORLEVEL%
