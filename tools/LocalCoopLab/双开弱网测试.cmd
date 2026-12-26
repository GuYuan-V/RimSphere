@echo off
cd /d "%~dp0"
pwsh -NoProfile -File "%~dp0Play.ps1" weak
if errorlevel 1 pause
