@echo off
setlocal
pushd "%~dp0" >nul 2>&1

set "PS_SCRIPT=%~dp0install-client.ps1"
if not exist "%PS_SCRIPT%" (
    echo [ERROR] Missing PowerShell script: "%PS_SCRIPT%" 1>&2
    popd >nul 2>&1
    exit /b 1
)

set "PAUSE_ARG=-PauseOnExit"
set "RAW_ARGS=%*"
if defined RAW_ARGS (
    echo %RAW_ARGS% | findstr /I /C:"-NoPause" >nul
    if not errorlevel 1 set "PAUSE_ARG="
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %PAUSE_ARG% %*
set "EXIT_CODE=%ERRORLEVEL%"

popd >nul 2>&1
exit /b %EXIT_CODE%
