@echo off
rem Installs the local co-op mod on this PC. See README.md.
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\install-portable.ps1 %*
if errorlevel 1 (echo. & echo STOPPED: read the message above.)
pause
