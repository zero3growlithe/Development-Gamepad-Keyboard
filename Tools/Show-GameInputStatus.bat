@echo off
setlocal
title GameInput Services - STATUS (v1.0)
rem  Read-only: shows the current start type and state of the services. No admin rights needed.

set "PS1=%~dp0GameInputServices.ps1"
if not exist "%PS1%" (
    echo [ERROR] GameInputServices.ps1 was not found next to this script.
    echo         Keep both files in the same folder.
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%" -Action Status
echo.
pause
exit /b 0
