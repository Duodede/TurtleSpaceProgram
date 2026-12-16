@echo off
setlocal EnableExtensions
cd /d "%~dp0.."

rem ---------------------------------------------------------------------------
rem  Open the newest crash log and its last-stage marker.
rem ---------------------------------------------------------------------------

set "LATEST="
for /f "delims=" %%f in ('dir /b /o-d "logs\viewer-*.log" 2^>nul') do (
    if not defined LATEST set "LATEST=logs\%%f"
)

if not defined LATEST (
    echo   No viewer log in logs\ yet.
    pause
    exit /b 1
)

echo   Log: %CD%\%LATEST%
echo   Last stage:
type "logs\last-stage.txt" 2>nul
echo.
start "" notepad "%LATEST%"
exit /b 0
