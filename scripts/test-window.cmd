@echo off
setlocal EnableExtensions
cd /d "%~dp0.."

rem ---------------------------------------------------------------------------
rem  Window smoke test: open the viewer, render N frames, close itself.
rem
rem    test-window.cmd            240 frames (about 4 s at 60 fps)
rem    test-window.cmd 600        600 frames
rem    test-window.cmd 240 --map  extra viewer switches are forwarded
rem
rem  No build, no screenshot, no elevation: this only runs the already-built
rem  Release exe. Rebuild with scripts\build.cmd after changing code.
rem ---------------------------------------------------------------------------

set "EXE=src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe"

if not exist "%EXE%" (
    echo.
    echo   No Release build found at %CD%\%EXE%
    echo   Run scripts\build.cmd once first.
    echo.
    if defined TSP_NO_PAUSE exit /b 1
    pause
    exit /b 1
)

if not exist "data\models\tsp-engine-3m\tsp-engine-3m.gltf" call "%~dp0fetch-models.cmd"

set "FRAMES=%~1"
if "%FRAMES%"=="" set "FRAMES=240"

echo   Opening the viewer for %FRAMES% frames (no build, no screenshot)...
echo.
"%EXE%" --frames %FRAMES% %*
set "VIEWER_EXIT=%ERRORLEVEL%"

echo.
echo   Viewer exited with code %VIEWER_EXIT%.
if defined TSP_NO_PAUSE exit /b %VIEWER_EXIT%
pause
exit /b %VIEWER_EXIT%
