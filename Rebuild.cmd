@echo off
rem Rebuilds the mod from its source code (folder mod\NrftwLocal), then installs it in the game. See README.md.
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\recompile.ps1 %*
if errorlevel 1 (echo. & echo STOPPED: read the message above.)
pause
