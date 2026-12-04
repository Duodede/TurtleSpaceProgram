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

echo   Launching... close the viewer window to stop it.
echo.

rem Run in the foreground on purpose: no detached process, no launcher quirks.
dotnet "src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.dll" %*
set "VIEWER_EXIT=%ERRORLEVEL%"

rem The viewer writes every line to logs\viewer-*.log and keeps
rem logs\last-stage.txt updated. If it crashed, that file tells us which
rem step it died in - the console may already be gone by then.
echo.
echo   ------------------------------------------------------------
echo   Viewer exited with code %VIEWER_EXIT%.
echo.
echo   Logs (newest first):
dir /b /o-d "logs\viewer-*.log" 2>nul
echo.
echo   Last stage reached:
type "logs\last-stage.txt" 2>nul
echo   ------------------------------------------------------------
echo.

rem Always stop here so a crash cannot take the evidence with it.
rem Set TSP_NO_PAUSE=1 to skip the pause (used by automated runs).
if defined TSP_NO_PAUSE goto done
pause
goto done

:failed
echo.
echo   Build failed. See the errors above.
echo.
if defined TSP_NO_PAUSE exit /b 1
pause
exit /b 1

:done
exit /b 0
