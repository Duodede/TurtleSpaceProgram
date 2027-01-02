@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Download the character model assets listed in data\characters\manifest.json
rem  from GitHub Releases into data\characters\ and verify every file's SHA-256.
rem
rem    fetch-characters.cmd                fetch missing or broken files
rem    fetch-characters.cmd verify         only verify local files
rem    fetch-characters.cmd fetch --force  re-download even when valid
rem ---------------------------------------------------------------------------

set "TOOL=tools\TSP.Assets\bin\Release\net10.0\TSP.Assets.exe"

if not exist "%TOOL%" (
    echo   Building tools\TSP.Assets ^(Release^)...
    dotnet build "tools\TSP.Assets\TSP.Assets.csproj" -c Release -v q --nologo
    if errorlevel 1 exit /b 1
)

"%TOOL%" --manifest "data\characters\manifest.json" %*
set "ASSETS_EXIT=%ERRORLEVEL%"
if not "%ASSETS_EXIT%"=="0" (
    echo.
    echo   Character assets are not ready. Run scripts\fetch-characters.cmd again.
)
exit /b %ASSETS_EXIT%
