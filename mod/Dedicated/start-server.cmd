@echo off
setlocal
cd /d "%~dp0" || exit /b 1
"%~dp0RimSphere.Server.exe"
set "result=%errorlevel%"
if not "%result%"=="0" pause
exit /b %result%
