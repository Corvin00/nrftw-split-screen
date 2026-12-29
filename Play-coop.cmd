@echo off
rem Local co-op session with Nucleus: session, restore, then copy and check of the logs.
rem Optional argument: DataStore folder (inst1, inst2).
setlocal
rem ===== SETTING: friendly fire, yes or no =====
set "FRIENDLY_FIRE=no"
rem ===== SETTING: auto-enter realm (yes) or stop at the main menu (no) =====
rem "no" lets both players pick or create characters and realms manually (player 1 enters first).
set "AUTO_ENTER=yes"
rem ===== SETTING: seconds player 2 waits in the menu (0 to 600, only if AUTO_ENTER=yes) =====
rem Even at 0, player 2 waits until player 1 is in game.
set "PLAYER2_DELAY=45"
set "FF="
if /i "%FRIENDLY_FIRE%"=="yes" set "FF=-FriendlyFire"
set "MM="
if /i not "%AUTO_ENTER%"=="yes" set "MM=-ManualMenu"
cd /d "%~dp0"
set "BASE=%~1"
if "%BASE%"=="" set "BASE=%USERPROFILE%\AppData\LocalLow\Moon Studios\NoRestForTheWicked\NrftwLocal-Instances"
set "PS=powershell.exe -NoProfile -ExecutionPolicy Bypass -File"

if exist "re-output\nucleus-session\state.json" (
    echo The settings of the previous session were not restored: doing it first.
    %PS% tools\nucleus-coop.ps1 -Restore
    if errorlevel 1 goto failed
)

%PS% tools\nucleus-coop.ps1 -DataStoreBase "%BASE%" -JoinDelay %PLAYER2_DELAY% %FF% %MM%
if errorlevel 1 goto failed

echo.
echo ===== Session check (logs copied to re-output\runs) =====
%PS% tools\coop-check.ps1
echo.
if exist "re-output\nucleus-session\state.json" echo WARNING: settings not restored. Close the game, then run this file again or tools\nucleus-coop.ps1 -Restore.
echo Done. You can close this window.
pause
exit /b 0

:failed
echo.
echo STOPPED: read the message above. The session did not complete.
pause
exit /b 1
