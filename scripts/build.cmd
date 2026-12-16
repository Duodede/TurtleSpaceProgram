@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Build everything in Release. Run this after editing code; play.cmd is the
rem  fast launcher that skips building.
rem ---------------------------------------------------------------------------

echo   Building TSP.slnx (Release)...
dotnet build TSP.slnx -c Release -v q --nologo
if errorlevel 1 (
    echo.
    echo   Build failed. See the errors above.
    if defined TSP_NO_PAUSE exit /b 1
    pause
    exit /b 1
)

echo   Build OK: src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe
if defined TSP_NO_PAUSE exit /b 0
pause
exit /b 0
