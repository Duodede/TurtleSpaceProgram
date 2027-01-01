@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Download the UI asset packages listed in data\ui\manifest.json from GitHub
rem  Releases into data\ui\ and verify every file's SHA-256.
rem
rem    fetch-ui.cmd                 fetch missing or broken files
rem    fetch-ui.cmd verify          only verify local files
rem    fetch-ui.cmd fetch --force   re-download even when valid
rem ---------------------------------------------------------------------------

set "TOOL=tools\TSP.Assets\bin\Release\net10.0\TSP.Assets.exe"
set "MANIFEST=data\ui\manifest.json"

if not exist "%TOOL%" (
    echo   Building tools\TSP.Assets ^(Release^)...
    dotnet build "tools\TSP.Assets\TSP.Assets.csproj" -c Release -v q --nologo
    if errorlevel 1 exit /b 1
)

"%TOOL%" %* --manifest "%MANIFEST%"
set "UI_EXIT=%ERRORLEVEL%"
if not "%UI_EXIT%"=="0" (
    echo.
    echo   UI assets are not ready. Check the network and run scripts\fetch-ui.cmd again.
)
exit /b %UI_EXIT%
