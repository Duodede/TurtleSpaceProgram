@echo off
setlocal EnableExtensions

where pwsh >nul 2>nul
if not errorlevel 1 goto use_pwsh

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0verify.ps1" %*
exit /b %errorlevel%

:use_pwsh
pwsh -NoProfile -File "%~dp0verify.ps1" %*
exit /b %errorlevel%
