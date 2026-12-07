@echo off
setlocal
pushd "%~dp0" >nul 2>&1

set "PS_SCRIPT=%~dp0setup-server-tls.ps1"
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
set "CTA_PAUSE_ARG=%PAUSE_ARG%"

net session >nul 2>&1
if %ERRORLEVEL% NEQ 0 (
    echo [Elevation] Requesting Administrator privileges for Windows Service ^& Firewall setup...
    set "CTA_PS_SCRIPT=%PS_SCRIPT%"
    set "CTA_RAW_ARGS=%*"
    powershell.exe -NoProfile -Command "$a = @('-NoProfile','-ExecutionPolicy','Bypass','-File',('\"' + ($env:CTA_PS_SCRIPT -replace '\"','\\\"') + '\"')); if ($env:CTA_PAUSE_ARG) { $a += $env:CTA_PAUSE_ARG }; if ($env:CTA_RAW_ARGS) { $a += $env:CTA_RAW_ARGS }; $p = Start-Process -FilePath 'powershell.exe' -Verb RunAs -PassThru -Wait -ArgumentList $a; exit $p.ExitCode"
    set "EXIT_CODE=%ERRORLEVEL%"
    popd >nul 2>&1
    exit /b %EXIT_CODE%
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %PAUSE_ARG% %*
set "EXIT_CODE=%ERRORLEVEL%"

popd >nul 2>&1
exit /b %EXIT_CODE%
