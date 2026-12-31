@echo off
setlocal
cd /d "%~dp0"
if not exist "%~dp0ExpertNormCAD.exe" (
  echo ExpertNormCAD.exe was not found.
  echo Extract the complete ZIP package before running this launcher.
  pause
  exit /b 2
)
start "" "%~dp0ExpertNormCAD.exe"
