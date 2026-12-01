@echo off
setlocal
title GameInput Services - DISABLE (v1.0)
rem  Turns off the Windows.Gaming.Input services so the shell stops using a gamepad in Explorer.
rem  XInput and DirectInput / joy.cpl keep working. Run "Enable-GameInput.bat" to undo.
rem  Optional: pass -IncludeXboxGip to also disable XboxGipSvc (can break pads in games).

set "PS1=%~dp0GameInputServices.ps1"
if not exist "%PS1%" (
    echo [ERROR] GameInputServices.ps1 was not found next to this script.
    echo         Keep both files in the same folder.
    pause
    exit /b 1
)

set "EXTRA="
if /i "%~1"=="-IncludeXboxGip" set "EXTRA=','-IncludeXboxGip'"

echo Requesting administrator rights...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath 'powershell' -Verb RunAs -Wait -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-NoExit','-File','%PS1%','-Action','Disable'%EXTRA%"
if errorlevel 1 (
    echo.
    echo [ERROR] Elevation was refused or Windows PowerShell could not be started.
    pause
    exit /b 1
)

exit /b 0
