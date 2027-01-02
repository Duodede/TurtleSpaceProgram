param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Arguments
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'src\TSP.Viewer\bin\Release\net10.0\TSP.Viewer.exe'
$verifyBase = Join-Path $root 'logs\verify'

function Show-Help {
    @'
scripts\verify.cmd - on-demand layer verification screenshots

Usage:
  scripts\verify.cmd --list
  scripts\verify.cmd --help
  scripts\verify.cmd <normal viewer/scenario args> --layer <expr>[,<expr>...] [--save <dir>]
  scripts\verify.cmd --done

Layer expressions:
  comma  = separate shots in the same frozen frame (explicitly requested only)
  +      = union in one shot       e.g. terrain+atmosphere
  -      = exclude from the left  e.g. all-vessel-ui-lines
  all    = every visible layer. No shot is added implicitly: write all yourself for the full frame.

Free camera:
  --cam-frame world|body:<id>|vessel
  --cam-eye x,y,z --cam-target x,y,z      (or geo:lat,lon,alt in body:<id> frame)
  --cam-target x,y,z --cam-orbit az,el,dist
  --cam-roll deg  --cam-fov deg  --cam-near m  --cam-far m

Lifecycle:
  Default output is a temporary session under logs\verify\<session>\runs (gitignored).
  Run 'scripts\verify.cmd --done' when the verification work is finished to delete the session.
  '--save <dir>' is the only persistent export and is not auto-cleaned.
  TSP_VERIFY_SESSION selects a session name; stale sessions older than 24h are reclaimed.

Examples:
  scripts\verify.cmd --reentry --distance 24 --yaw 1.9 --pitch 0.2 --shot-frame 380 --layer plume
  scripts\verify.cmd --map --inspect tulth --distance 5500000 --shot-frame 50 --layer terrain+atmosphere
  scripts\verify.cmd --time 21600 --shot-frame 50 --cam-frame body:tulth --cam-target geo:20,110,0 --cam-orbit 30,25,5500000 --layer terrain+ocean+clouds+sky+atmosphere
  scripts\verify.cmd --reentry --distance 24 --yaw 1.9 --pitch 0.2 --shot-frame 380 --layer all
  scripts\verify.cmd --done
'@ | Write-Output
}

if (-not $Arguments) { $Arguments = @() }

$layer = $null
$save = $null
$done = $false
$list = $false
$help = $false
$viewerArgs = New-Object System.Collections.Generic.List[string]

for ($i = 0; $i -lt $Arguments.Count; $i++) {
    $a = [string]$Arguments[$i]
    if ($a -eq '--layer' -or $a -eq '--layers') {
        if ($i + 1 -ge $Arguments.Count) { [Console]::Error.WriteLine('--layer needs a layer expression'); exit 2 }
        $value = [string]$Arguments[$i + 1]
        if ([string]::IsNullOrWhiteSpace($value)) { [Console]::Error.WriteLine('--layer needs a layer expression'); exit 2 }
        if ($null -eq $layer) { $layer = $value } else { $layer = $layer + ',' + $value }
        $i++
        continue
    }
    if ($a -eq '--save') {
        if ($i + 1 -ge $Arguments.Count) { [Console]::Error.WriteLine('--save needs a directory'); exit 2 }
        $save = [string]$Arguments[$i + 1]
        if ([string]::IsNullOrWhiteSpace($save)) { [Console]::Error.WriteLine('--save needs a directory'); exit 2 }
        $i++
        continue
    }
    if ($a -eq '--done') { $done = $true; continue }
    if ($a -eq '--list') { $list = $true; continue }
    if ($a -eq '--help' -or $a -eq '-h' -or $a -eq '/?') { $help = $true; continue }
    if ($a -eq '--shot' -or $a -eq '--verify-out' -or $a -eq '--verify-layers' -or $a -eq '--verify-temp') {
        [Console]::Error.WriteLine('verify.cmd manages ' + $a + ' itself; remove it from the arguments')
        exit 2
    }
    $viewerArgs.Add($a)
}

if ($help) { Show-Help; exit 0 }

$sessionName = if ($env:TSP_VERIFY_SESSION) { $env:TSP_VERIFY_SESSION } else { 'default' }
if ($sessionName -notmatch '^[A-Za-z0-9._-]+$' -or $sessionName -eq '.' -or $sessionName -eq '..') {
    [Console]::Error.WriteLine('TSP_VERIFY_SESSION must be a simple name (letters, digits, . _ -)')
    exit 2
}
$sessionRoot = [IO.Path]::GetFullPath((Join-Path $verifyBase $sessionName))
$verifyBaseFull = [IO.Path]::GetFullPath($verifyBase)
if (-not $sessionRoot.StartsWith($verifyBaseFull + [IO.Path]::DirectorySeparatorChar)) {
    [Console]::Error.WriteLine('resolved verification session path escaped logs\verify')
    exit 2
}

if ($done) {
    if (Test-Path -LiteralPath $sessionRoot) {
        $count = @(Get-ChildItem -LiteralPath $sessionRoot -Recurse -File -ErrorAction SilentlyContinue).Count
        Remove-Item -LiteralPath $sessionRoot -Recurse -Force
        Write-Output ("CLEANED={0} DIR={1}" -f $count, $sessionRoot)
    } else {
        Write-Output ("CLEANED=0 DIR={0}" -f $sessionRoot)
    }
    exit 0
}

if (-not (Test-Path -LiteralPath $exe)) {
    [Console]::Error.WriteLine('Release viewer not found. Run scripts\build.cmd first.')
    exit 1
}

if ($list) {
    Push-Location -LiteralPath $root
    try { & $exe --list-layers } finally { Pop-Location }
    exit $LASTEXITCODE
}

if ([string]::IsNullOrWhiteSpace($layer)) {
    [Console]::Error.WriteLine('--layer is required (use --layer all explicitly for the full composite). Run scripts\verify.cmd --help for examples.')
    exit 2
}

New-Item -ItemType Directory -Force -Path $verifyBase | Out-Null

# Reclaim stale sessions (older than 24h). Only direct children of logs\verify are considered.
$cutoff = (Get-Date).ToUniversalTime().AddHours(-24)
Get-ChildItem -LiteralPath $verifyBase -Directory -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.LastWriteTimeUtc -lt $cutoff -and $_.FullName -ne $sessionRoot) {
        try { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction Stop } catch { }
    }
}

if ($save) {
    $outDir = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($save)) { $save } else { Join-Path (Get-Location).Path $save }))
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $temporary = $false
} else {
    $runsRoot = Join-Path $sessionRoot 'runs'
    New-Item -ItemType Directory -Force -Path $runsRoot | Out-Null

    # Keep at most 20 runs in this session: prune old ones before adding the new run.
    $existingRuns = @(Get-ChildItem -LiteralPath $runsRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($existingRuns.Count -ge 20) {
        $removeCount = $existingRuns.Count - 19
        for ($r = 0; $r -lt $removeCount; $r++) {
            Remove-Item -LiteralPath $existingRuns[$r].FullName -Recurse -Force
        }
    }

    $runName = (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + $PID
    $outDir = Join-Path $runsRoot $runName
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $temporary = $true
}

$forward = @()
foreach ($v in $viewerArgs) { $forward += $v }
# The viewer separates same-frame shots with ';' because '+'/'-' are layer operators; the public CLI uses ','.
$layerForViewer = $layer.Replace(',', ';')
$forward += @('--verify-out', $outDir, '--verify-layers', $layerForViewer)
if ($temporary) { $forward += '--verify-temp' }

Push-Location -LiteralPath $root
try {
    & $exe @forward
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}

if ($code -ne 0) {
    if ($temporary -and (Test-Path -LiteralPath $outDir)) {
        Remove-Item -LiteralPath $outDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($temporary -and (Test-Path -LiteralPath $runsRoot) -and @(Get-ChildItem -LiteralPath $runsRoot -Force -ErrorAction SilentlyContinue).Count -eq 0) {
        Remove-Item -LiteralPath $runsRoot -Force -ErrorAction SilentlyContinue
    }
    if ($temporary -and (Test-Path -LiteralPath $sessionRoot) -and @(Get-ChildItem -LiteralPath $sessionRoot -Force -ErrorAction SilentlyContinue).Count -eq 0) {
        Remove-Item -LiteralPath $sessionRoot -Force -ErrorAction SilentlyContinue
    }
    [Console]::Error.WriteLine(("verification capture failed with exit code {0}" -f $code))
    exit $code
}

$manifest = Join-Path $outDir 'manifest.json'
Write-Output ("MANIFEST={0}" -f $manifest)
if ($save) {
    Write-Output ("KEPT={0}" -f $outDir)
} else {
    Write-Output ("TEMP={0}  (cleanup with: scripts\verify.cmd --done)" -f $outDir)
}
exit 0
