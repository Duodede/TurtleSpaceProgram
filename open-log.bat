@echo off
setlocal
cd /d "%~dp0"

rem Opens the newest viewer log in Notepad. Handy right after a crash:
rem the console is gone, but the log and last-stage.txt are on disk.
set "NEWEST="
for /f "delims=" %%F in ('dir /b /o-d "logs\viewer-*.log" 2^>nul') do (
    set "NEWEST=%%F"
    goto found
)

:found
if not defined NEWEST (
    echo.
    echo   No log found in logs\. Run run-viewer.bat first.
    echo.
    pause
    exit /b 1
)

echo.
echo   Opening logs\%NEWEST%
echo.
start "" notepad "logs\%NEWEST%"
exit /b 0
