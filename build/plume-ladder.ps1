# Regenerates the baked plume ladder (assets/plumes/*.plumeladder).
#
# Run with:
#   powershell -NoProfile -ExecutionPolicy Bypass -File build\plume-ladder.ps1
#
# Each engine/rung pair runs the game's solver for a fixed number of steps and packs the five reference fields
# into one file. Re-run this whenever the nozzle, the fuel parameters, the solver or the reference set changes:
# the engine key stored in the file makes a stale ladder unusable at runtime instead of silently wrong.
param(
    [int]$Steps = 9600,
    [string]$Engines = "0,1,2,3,4",
    [string]$Output = "assets/plumes"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outputPath = Join-Path $root $Output

Write-Host "plume ladder: steps=$Steps engines=$Engines output=$outputPath"
dotnet run --project (Join-Path $root "tools\PlumeLadder") -- --steps $Steps --engines $Engines --output $outputPath
if ($LASTEXITCODE -ne 0) {
    throw "plume ladder generation failed (exit $LASTEXITCODE)"
}
