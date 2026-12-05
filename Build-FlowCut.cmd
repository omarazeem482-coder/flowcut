@echo off
rem Double-click to build FlowCut.exe (no Visual Studio needed).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-exe.ps1"
echo.
pause
