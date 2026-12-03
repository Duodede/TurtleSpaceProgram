<#
.SYNOPSIS
    Builds the solution and runs every check in one command.
.DESCRIPTION
    Intended to be run by a human in a normal terminal, where file access and named pipes are
    unrestricted. Prints one verdict line at the end and exits non-zero on failure, so it also
    works from CI.
.EXAMPLE
    pwsh build/verify.ps1
    pwsh build/verify.ps1 -Release -SkipWindow
#>
param(
    [switch]$Release,
    [switch]$SkipWindow,
    [int]$Frames = 240
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$configuration = if ($Release) { 'Release' } else { 'Debug' }
$failed = @()

function Invoke-Step {
    param([string]$Name, [scriptblock]$Body)

    Write-Host ""
    Write-Host "== $Name ==" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -ne 0) {
        $script:failed += "$Name (exit $LASTEXITCODE)"
        Write-Host "!! $Name failed with exit code $LASTEXITCODE" -ForegroundColor Red
    }
}

$logDir = Join-Path $root '_scratch'
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Force $logDir | Out-Null }
$transcript = Join-Path $logDir 'verify.log'
try { Start-Transcript -Path $transcript -Force | Out-Null } catch { }

Push-Location $root
try {
    Invoke-Step "build ($configuration)" {
        dotnet build 'ProjectTurtle.sln' -c $configuration --nologo
    }

    if ($failed.Count -eq 0) {
        Invoke-Step "smoke checks" {
            dotnet run --project 'tests/ProjectTurtle.Smoke' -c $configuration --no-build
        }

        Invoke-Step "headless simulation" {
            dotnet run --project 'src/ProjectTurtle' -c $configuration --no-build -- --headless --frames 1000
        }

        if (-not $SkipWindow) {
            Invoke-Step "window ($Frames frames, closes itself)" {
                dotnet run --project 'src/ProjectTurtle' -c $configuration --no-build -- --frames $Frames
            }
        }
    }
}
finally {
    Pop-Location
    try { Stop-Transcript | Out-Null } catch { }
}

# The framework writes debug.log into the process working directory; it is a byproduct, not a result.
$log = Join-Path $root 'debug.log'
if (Test-Path $log) { Remove-Item $log -Force -ErrorAction SilentlyContinue }

Write-Host ""
if ($failed.Count -eq 0) {
    Write-Host "VERIFY PASS" -ForegroundColor Green
    exit 0
}

Write-Host "VERIFY FAIL:" -ForegroundColor Red
foreach ($item in $failed) { Write-Host "  - $item" -ForegroundColor Red }
exit 1
