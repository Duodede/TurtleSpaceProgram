<#
.SYNOPSIS
    Builds the solution and runs the headless smoke checks.
.NOTES
    Called from the repository root or anywhere else; paths resolve from this script's location.
#>
param(
    [switch]$Release,
    [switch]$SkipSmoke
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$configuration = if ($Release) { 'Release' } else { 'Debug' }

Write-Host "== build ($configuration) ==" -ForegroundColor Cyan
dotnet build (Join-Path $root 'ProjectTurtle.sln') -c $configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed with exit code $LASTEXITCODE" }

if (-not $SkipSmoke) {
    Write-Host "== smoke ==" -ForegroundColor Cyan
    dotnet run --project (Join-Path $root 'tests/ProjectTurtle.Smoke') -c $configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw "smoke checks failed with exit code $LASTEXITCODE" }
}

Write-Host "OK" -ForegroundColor Green
