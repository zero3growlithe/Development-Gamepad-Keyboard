@echo off
setlocal
title GameInput Services - ENABLE (v1.0)
rem  Restores the start types recorded by Disable-GameInput.bat.
rem  Optional: pass -IncludeXboxGip if the disable run used it.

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
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath 'powershell' -Verb RunAs -Wait -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-NoExit','-File','%PS1%','-Action','Enable'%EXTRA%"
if errorlevel 1 (
    echo.
    echo [ERROR] Elevation was refused or Windows PowerShell could not be started.
    pause
    exit /b 1
)

exit /b 0
