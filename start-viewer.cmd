@echo off
setlocal EnableExtensions
set "PATH=%USERPROFILE%\.dotnet;%PATH%"
cd /d "%~dp0"

rem ---------------------------------------------------------------------------
rem  Try the merged renderer without remembering paths.
rem
rem    start-viewer.cmd                  ground start, flight view (default)
rem    start-viewer.cmd --orbit          start in orbit
rem    start-viewer.cmd --map            star-system map view
rem    start-viewer.cmd --burn 30        sustained burn so the plume shows
rem    start-viewer.cmd shot [name]      render 120 frames, save PNG, exit
rem
rem  Anything else is passed straight to TSP.Viewer (see AGENTS.md for the
rem  full switch list). Logs land in logs\ and the newest one is printed when
rem  the viewer exits, so a crash cannot take its own evidence with it.
rem ---------------------------------------------------------------------------

if /i "%~1"=="shot" goto shot

echo   Building TSP.Viewer (Release)...
dotnet build "src\TSP.Viewer\TSP.Viewer.csproj" -c Release -v q --nologo
if errorlevel 1 goto failed

echo   Launching the viewer - close its window to stop it.
echo.
"src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe" %*
set "VIEWER_EXIT=%ERRORLEVEL%"
goto finished

:shot
set "SHOT_NAME=%~2"
if "%SHOT_NAME%"=="" set "SHOT_NAME=try"
if not exist "_shots" mkdir "_shots"

echo   Building TSP.Viewer (Release)...
dotnet build "src\TSP.Viewer\TSP.Viewer.csproj" -c Release -v q --nologo
if errorlevel 1 goto failed

echo   Rendering 120 frames, writing _shots\%SHOT_NAME%.png ...
echo.
"src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe" --shot "_shots\%SHOT_NAME%.png" --shot-frame 120
set "VIEWER_EXIT=%ERRORLEVEL%"
if exist "_shots\%SHOT_NAME%.png" echo   Screenshot written: %CD%\_shots\%SHOT_NAME%.png
goto finished

:finished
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
