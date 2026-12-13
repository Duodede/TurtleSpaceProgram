<#
.SYNOPSIS
    Builds and opens the interactive plume test bench.
.DESCRIPTION
    A one-command launcher for the walkable engine-test scene: pointer-locked mouse look, WASD flight,
    number keys that start and stop individual engines, and arrow keys that sweep the bench's ambient
    pressure (the quantity that decides whether a plume pinches into a shock train or balloons into vacuum).

    Nothing here is required - it is a shortcut for
        dotnet run --project src/ProjectTurtle -- --plume-test
    with the same switches the executable already understands.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File build\run-plume-bench.ps1
.EXAMPLE
    # Pin the pressure at sea level and take a screenshot after 240 frames (scriptable, no pointer capture).
    powershell -NoProfile -ExecutionPolicy Bypass -File build\run-plume-bench.ps1 `
        -Pressure 1.0 -Frames 240 -Screenshot _scratch\bench-1atm.png
#>
param(
    # Ambient pressure in atmospheres (1 = sea level). Omit to start at the bench default and let the arrows own it.
    [float]$Pressure,

    # Close automatically after this many frames instead of waiting for the user; good for screenshots and CI.
    [int]$Frames,

    # Write the last frame to this PNG (implies a fixed capture frame; pair it with -Frames).
    [string]$Screenshot,

    # Skip the build step and run the existing binaries.
    [switch]$NoBuild,

    # Start every engine already at rated thrust instead of playing the stagger light-up sequence.
    [switch]$NoIgnition
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$invariant = [System.Globalization.CultureInfo]::InvariantCulture

if ($PSBoundParameters.ContainsKey('Pressure') -and $Pressure -le 0) {
    throw "-Pressure must be greater than 0 atmospheres (1 = sea level)"
}

if ($Frames -lt 0) {
    throw "-Frames must be zero or more"
}

Write-Host ''
Write-Host '  plume test bench' -ForegroundColor Cyan
Write-Host '    mouse            free look (M hands the pointer back)'
Write-Host '    WASD / Space / LeftCtrl   move / up / down (Shift = fast, R = reset)'
Write-Host '    1 2 3 4 5        start or stop each engine'
Write-Host '    left / right     sweep ambient pressure'
Write-Host '    Esc              quit'
Write-Host ''
Write-Host "  starting dotnet run --project src\ProjectTurtle -- --plume-test" -ForegroundColor DarkGray

$dotnetArgs = @('run', '--project', 'src/ProjectTurtle')
if ($NoBuild) {
    $dotnetArgs += '--no-build'
}

$dotnetArgs += @('--', '--plume-test')

if ($PSBoundParameters.ContainsKey('Pressure')) {
    $dotnetArgs += @('--bench-pressure', $Pressure.ToString($invariant))
}

if ($NoIgnition) {
    $dotnetArgs += '--no-plume-ignition'
}

if ($Frames -gt 0) {
    $dotnetArgs += @('--frames', $Frames.ToString($invariant))
}

if ($Screenshot) {
    $dotnetArgs += @('--screenshot', $Screenshot)
}

Push-Location $root
try {
    & dotnet @dotnetArgs
}
finally {
    Pop-Location
}

exit $LASTEXITCODE
