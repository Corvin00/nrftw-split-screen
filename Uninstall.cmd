@echo off
rem Removes the mod, BepInEx and the Nucleus entry. The co-op saves are kept.
setlocal
cd /d "%~dp0"
set "PS=powershell.exe -NoProfile -ExecutionPolicy Bypass -File"
%PS% tools\nucleus-profile.ps1 -Remove
if errorlevel 1 goto failed
%PS% tools\install-nucleus-handler.ps1 -Remove
if errorlevel 1 goto failed
%PS% tools\uninstall-mod.ps1
if errorlevel 1 goto failed
echo.
echo Done.
pause
exit /b 0
:failed
echo.
echo Read the message above. If differences are listed after a game update,
echo use Steam: Properties, Installed Files, Verify integrity of game files.
pause
exit /b 1
