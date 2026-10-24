@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0deploy-v8-ci-dockerman.ps1" %*
set "exitCode=%errorlevel%"
echo.
if not "%exitCode%"=="0" echo Deployment failed.
pause
exit /b %exitCode%
