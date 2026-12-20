@echo off
rem Opens both games at the menu, without co-op, to create or play characters (T-049).
rem Optional argument: DataStore folder (inst1, inst2).
setlocal
cd /d "%~dp0"
set "BASE=%~1"
if "%BASE%"=="" set "BASE=%USERPROFILE%\AppData\LocalLow\Moon Studios\NoRestForTheWicked\NrftwLocal-Instances"
set "PS=powershell.exe -NoProfile -ExecutionPolicy Bypass -File"

if exist "re-output\nucleus-session\state.json" (
    echo The settings of the previous session were not restored: doing it first.
    %PS% tools\nucleus-coop.ps1 -Restore
    if errorlevel 1 goto failed
)

%PS% tools\nucleus-coop.ps1 -Characters -DataStoreBase "%BASE%"
if errorlevel 1 goto failed

echo.
if exist "re-output\nucleus-session\state.json" echo WARNING: settings not restored. Close the games, then run this file again or tools\nucleus-coop.ps1 -Restore.
echo Done. Play-coop.cmd will use the last character played on each side.
pause
exit /b 0

:failed
echo.
echo STOPPED: read the message above. The session did not complete.
pause
exit /b 1
