@echo off
cd /d "%~dp0"
pwsh -NoProfile -File "%~dp0Play.ps1" -Network weak -FullMods
if errorlevel 1 pause
