@echo off
setlocal EnableExtensions
cd /d "%~dp0.."
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

rem ---------------------------------------------------------------------------
rem  Download the audio asset package listed in data\audio\manifest.json from
rem  GitHub Releases (tag audio-vN) into data\audio\ and verify every file's
rem  SHA-256. Tracked files in data\audio (audio.cfg, manifest.json) are left
rem  alone; only the binary audio files listed in the manifest are extracted.
rem
rem    fetch-audio.cmd                 fetch missing or broken files
rem    fetch-audio.cmd verify          only verify local files
rem    fetch-audio.cmd fetch --force   re-download even when valid
rem ---------------------------------------------------------------------------

set "TOOL=tools\TSP.Assets\bin\Release\net10.0\TSP.Assets.exe"
set "MANIFEST=data\audio\manifest.json"

if not exist "%TOOL%" (
    echo   Building tools\TSP.Assets ^(Release^)...
    dotnet build "tools\TSP.Assets\TSP.Assets.csproj" -c Release -v q --nologo
    if errorlevel 1 exit /b 1
)

"%TOOL%" %* --manifest "%MANIFEST%"
set "AUDIO_EXIT=%ERRORLEVEL%"
if not "%AUDIO_EXIT%"=="0" (
    echo.
    echo   Audio assets are not ready. Check the network and run scripts\fetch-audio.cmd again.
)
exit /b %AUDIO_EXIT%
