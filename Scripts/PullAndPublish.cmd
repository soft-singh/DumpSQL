@echo off
rem Double-click to run PullAndPublish.ps1 (arguments are passed through).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0PullAndPublish.ps1" %*
exit /b %ERRORLEVEL%
