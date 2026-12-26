@echo off
cd /d "%~dp0"
dotnet build LocalCoopLab.csproj -c Release --nologo -v:q
if not errorlevel 1 dotnet bin\Release\net10.0\LocalCoopLab.dll test all
pause
