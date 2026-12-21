@echo off
rem Double-click me. Installs what's missing (one-off), builds G14 Pilot and starts the installer.
rem Needs internet the first time. Asks for administrator permission once.
net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Auto
echo.
if %errorlevel% neq 0 (
    echo Something went wrong - the message above says what. Screenshot it and send it over.
) else (
    echo Done.
)
pause
