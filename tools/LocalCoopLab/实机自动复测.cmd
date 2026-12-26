@echo off
cd /d "%~dp0"
pwsh -NoProfile -File "%~dp0Probe.ps1" -Render -Gap
pause
