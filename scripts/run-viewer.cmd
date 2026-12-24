@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Build, launch and keep the crash evidence on screen.
rem
rem    run-viewer.cmd                  ground start
rem    run-viewer.cmd --map            map view
rem    run-viewer.cmd shot [name]      render 120 frames to artifacts\screenshots
rem
rem  This is the "I changed code" launcher; scripts\play.cmd is the fast one.
rem ---------------------------------------------------------------------------

rem New checkouts have the manifest but not the glTF files: pull them from Releases on first run.
if not exist "data\models\tsp-engine-3m\tsp-engine-3m.gltf" call "%~dp0fetch-models.cmd"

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
if not exist "artifacts\screenshots" mkdir "artifacts\screenshots"

echo   Building TSP.Viewer (Release)...
dotnet build "src\TSP.Viewer\TSP.Viewer.csproj" -c Release -v q --nologo
if errorlevel 1 goto failed

echo   Rendering 120 frames, writing artifacts\screenshots\%SHOT_NAME%.png ...
echo.
"src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe" --shot "artifacts\screenshots\%SHOT_NAME%.png" --shot-frame 120
set "VIEWER_EXIT=%ERRORLEVEL%"
if exist "artifacts\screenshots\%SHOT_NAME%.png" echo   Screenshot written: %CD%\artifacts\screenshots\%SHOT_NAME%.png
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
