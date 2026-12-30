@echo off
setlocal EnableExtensions
chcp 65001 >nul

rem ---------------------------------------------------------------------------
rem  Double-click launcher: start on the beach, facing the ocean.
rem
rem    Same ground start as play.cmd, except the landing spot is chosen on a
rem    sunlit coast (low flat shore, open sea a few hundred metres away) and
rem    the camera starts lifted a little so the ocean, coastline, shallows and
rem    waves are in frame right away. The ocean was reworked this milestone:
rem    terrain paints the seabed (grey rock), a separate water sphere draws the
rem    sea. Ice caps stay land, buoyancy / splashing is not implemented yet.
rem
rem    play-seaside.cmd                    defaults (sea behind the rocket)
rem    play-seaside.cmd --distance 60      closer camera
rem    play-seaside.cmd --pitch 0.3        lower camera
rem    WASD / QE attitude, drag = orbit, wheel = zoom, ESC = menu.
rem ---------------------------------------------------------------------------

title TSP - Seaside Start
echo.
echo   Starting TSP on the coast:
echo     rocket on a sunlit beach, open sea a few hundred metres behind it.
echo     Camera starts lifted so the ocean, shoreline and waves are visible.
echo     Drag = orbit camera,  wheel = zoom,  ESC = menu.
echo.

call "%~dp0play.cmd" --seaside %*
