@echo off
setlocal
cd /d "%~dp0"

:: Auto-elevate to Administrator (WPR kernel tracing requires admin rights)
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [SPT-MultiCore-AI] Requesting Administrator privileges for WPR...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\wpr_menu.ps1"
endlocal
