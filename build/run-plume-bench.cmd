@echo off
rem Interactive plume test bench launcher. Double-click this file, or run it from a terminal:
rem
rem   build\run-plume-bench.cmd
rem   build\run-plume-bench.cmd --bench-pressure 1.0 --frames 240 --screenshot _scratch\bench.png
rem
rem Any argument after the script name is passed straight to the game, so every switch the
rem executable understands is available here too (see "dotnet run --project src/ProjectTurtle -- --help"
rem equivalent: README.md lists them).
setlocal
chcp 65001 >nul 2>nul
pushd "%~dp0.."

where dotnet >nul 2>nul
if errorlevel 1 (
    echo.
    echo [error] "dotnet" was not found on PATH.
    echo         Install the .NET 10 SDK, open a new terminal, then run this again.
    echo.
    pause
    popd
    exit /b 1
)

echo.
echo   plume test bench
echo.
echo     mouse                  free look ^(M hands the pointer back^)
echo     WASD / Space / Ctrl    move, up, down ^(Shift = fast, R = reset^)
echo     1 2 3 4 5              start or stop each engine
echo     left / right           sweep ambient pressure
echo     Esc                    quit
echo.
echo   building and starting... ^(first run takes a few seconds^)
echo.

dotnet run --project src/ProjectTurtle -- --plume-test %*
set "EXITCODE=%ERRORLEVEL%"

popd

if not "%EXITCODE%"=="0" (
    echo.
    echo [error] the game exited with code %EXITCODE%.
    echo         Copy the messages above if you need help with them.
)

echo.
pause
exit /b %EXITCODE%
