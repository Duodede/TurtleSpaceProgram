@echo off
setlocal EnableExtensions
cd /d "%~dp0.."

rem ---------------------------------------------------------------------------
rem  Astronaut control demo: third-person control of turman on the space centre
rem  pad, starting directly in walk mode (Idle / Walk / Jump animations switch
rem  automatically).
rem
rem    W A S D        walk relative to the camera (character turns to face it)
rem    Shift          run
rem    Space          jump (crouch -> launch -> airborne tuck -> landing absorb)
rem    Left-drag      orbit the camera around the astronaut
rem    Mouse wheel    zoom in / out
rem    ESC            menu / pause
rem
rem  Extra arguments are forwarded to TSP.Viewer (e.g. --size 1600x900).
rem ---------------------------------------------------------------------------

set "EXE=src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe"

if not exist "%EXE%" (
    echo.
    echo   No Release build found at %CD%\%EXE%
    echo   Run scripts\build.cmd once, then start this launcher again.
    echo.
    if defined TSP_NO_PAUSE exit /b 1
    pause
    exit /b 1
)

rem New checkouts only have the manifest: pull the character assets on first run.
if not exist "data\characters\turman\turman.gltf" call "%~dp0fetch-characters.cmd"

"%EXE%" --character-control %*
if defined TSP_NO_PAUSE exit /b %ERRORLEVEL%
echo.
echo   Viewer exited with code %ERRORLEVEL%.
pause
exit /b %ERRORLEVEL%
