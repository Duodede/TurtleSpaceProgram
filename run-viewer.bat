@echo off
setlocal
set "PATH=%USERPROFILE%\.dotnet;%PATH%"
cd /d "%~dp0"

echo.
echo   TSP Viewer
echo   ==========
echo.
echo   Building...

dotnet build "src\TSP.Viewer\TSP.Viewer.csproj" -c Release -v q
if errorlevel 1 goto failed

echo   Launching... close this window to stop the viewer.
echo.

rem Run in the foreground on purpose: no detached process, no launcher quirks.
dotnet "src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.dll"

exit /b 0

:failed
echo.
echo   Build failed. See the errors above.
echo.
pause
exit /b 1
