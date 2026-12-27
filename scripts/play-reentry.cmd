@echo off
setlocal EnableExtensions
chcp 65001 >nul

rem ---------------------------------------------------------------------------
rem  Double-click launcher: start directly in the tuned reentry scenario.
rem
rem    Same initial state as the test screenshots:
rem      76 km altitude, 5.0 km/s, -8 deg flight-path angle, 1x real time.
rem    Plasma starts roughly 15-20 s after launch, peak heating around 40-60 s.
rem    WASD / QE = attitude, , / . = time warp, ESC = menu.
rem
rem    play-reentry.cmd                normal 1x experience
rem    play-reentry.cmd --warp 2       10x time acceleration (fast replay)
rem ---------------------------------------------------------------------------

title TSP - Reentry Experience
echo.
echo   Starting TSP reentry scenario:
echo     76 km altitude, 5.0 km/s, -8 deg flight-path angle (1x time).
echo     Plasma fades in after ~15-20 s, peak heating around 40-60 s.
echo     WASD / QE attitude,  , / . time warp,  ESC menu.
echo.

call "%~dp0play.cmd" --reentry --distance 24 --yaw 1.9 --pitch 0.2 %*