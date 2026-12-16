@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Full verification: xunit suite + the headless render smoke runner.
rem  Both exit codes are checked; the window is never opened.
rem ---------------------------------------------------------------------------

echo   [1/2] xunit (TSP.Core.Tests)...
dotnet test TSP.slnx -c Release --nologo
if errorlevel 1 goto failed

echo.
echo   [2/2] renderer smoke (headless, exit code is the result)...
dotnet run --project "tests\TSP.Render.Smoke" -c Release --nologo
if errorlevel 1 goto failed

echo.
echo   All checks passed.
if defined TSP_NO_PAUSE exit /b 0
pause
exit /b 0

:failed
echo.
echo   Checks failed. See the output above.
if defined TSP_NO_PAUSE exit /b 1
pause
exit /b 1
