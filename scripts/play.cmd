@echo off
setlocal EnableExtensions
cd /d "%~dp0.."

rem ---------------------------------------------------------------------------
rem  Fast path: launch the already-built viewer. NO build, NO restore.
rem
rem    play.cmd                    ground start, flight view
rem    play.cmd --seaside          ground start on a sunlit beach facing the sea (see play-seaside.cmd)
rem    play.cmd --orbit            start in orbit
rem    play.cmd --map              star-system map view
rem    play.cmd --burn 30          sustained burn so the plume shows
rem    play.cmd shot [name]        render 120 frames to artifacts\screenshots
rem    play.cmd --size 1920x1080   pick the window size
rem
rem  Everything else is forwarded to TSP.Viewer. Rebuild with scripts\build.cmd
rem  after changing code.
rem ---------------------------------------------------------------------------

set "EXE=src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe"

if not exist "%EXE%" (
    echo.
    echo   No Release build found at %CD%\%EXE%
    echo   Run scripts\build.cmd once, then this launcher starts instantly.
    echo.
    if defined TSP_NO_PAUSE exit /b 1
    pause
    exit /b 1
)

rem New checkouts have the manifest but not the glTF files: pull them from Releases on first run.
if not exist "data\models\tsp-engine-3m\tsp-engine-3m.gltf" call "%~dp0fetch-models.cmd"

if /i "%~1"=="shot" goto shot


"%EXE%" %*
goto finished

:shot
set "SHOT_NAME=%~2"
if "%SHOT_NAME%"=="" set "SHOT_NAME=try"
if not exist "artifacts\screenshots" mkdir "artifacts\screenshots"
echo   Rendering 120 frames to artifacts\screenshots\%SHOT_NAME%.png ...
"%EXE%" --shot "artifacts\screenshots\%SHOT_NAME%.png" --shot-frame 120
if exist "artifacts\screenshots\%SHOT_NAME%.png" echo   Written: %CD%\artifacts\screenshots\%SHOT_NAME%.png

:finished
if defined TSP_NO_PAUSE exit /b %ERRORLEVEL%
echo.
echo   Viewer exited with code %ERRORLEVEL%.
pause
exit /b %ERRORLEVEL%
