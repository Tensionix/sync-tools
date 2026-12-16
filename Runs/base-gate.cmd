@echo off
setlocal DisableDelayedExpansion
set "SCRIPT=%~dp0..\Engine\Scripts\Base-Gate.ps1"
"%~dp0..\App\AudionPs.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%SCRIPT%" %*
exit /b %errorlevel%
