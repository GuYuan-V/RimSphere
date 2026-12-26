@echo off
cd /d "%~dp0"
pwsh -NoProfile -File "%~dp0Probe.ps1" -BothWindows -Gap
pause
