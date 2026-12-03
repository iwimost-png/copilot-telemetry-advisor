@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall-copilot-otel.ps1" %*
set "EXIT_CODE=%ERRORLEVEL%"
echo.
if not "%EXIT_CODE%"=="0" (
    echo [ERROR] Uninstall exited with code %EXIT_CODE%. Review the messages above.
)
pause
exit /b %EXIT_CODE%
