@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Download the vessel model assets listed in data\models\manifest.json from
rem  GitHub Releases into data\models\ and verify every file's SHA-256.
rem
rem    fetch-models.cmd            fetch missing or broken files
rem    fetch-models.cmd verify     only verify local files
rem    fetch-models.cmd fetch --force   re-download even when valid
rem ---------------------------------------------------------------------------

set "TOOL=tools\TSP.Assets\bin\Release\net10.0\TSP.Assets.exe"

if not exist "%TOOL%" (
    echo   Building tools\TSP.Assets ^(Release^)...
    dotnet build "tools\TSP.Assets\TSP.Assets.csproj" -c Release -v q --nologo
    if errorlevel 1 exit /b 1
)

"%TOOL%" %*
set "ASSETS_EXIT=%ERRORLEVEL%"
if not "%ASSETS_EXIT%"=="0" (
    echo.
    echo   Model assets are not ready. Check the network and run scripts\fetch-models.cmd again.
)
exit /b %ASSETS_EXIT%
