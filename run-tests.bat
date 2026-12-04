@echo off
setlocal
set "PATH=%USERPROFILE%\.dotnet;%PATH%"
cd /d "%~dp0"

echo.
echo   TSP Core Tests
echo   ==============
echo.

dotnet test --nologo

echo.
pause
