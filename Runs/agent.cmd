@echo off
setlocal DisableDelayedExpansion
set "PS=%~dp0..\App\AudionPs.exe"
if not exist "%PS%" (
    echo {"ok":false,"error":"runtime_missing"}
    exit /b 1
)
"%PS%" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0..\Engine\Agent.ps1" %*
exit /b %errorlevel%
