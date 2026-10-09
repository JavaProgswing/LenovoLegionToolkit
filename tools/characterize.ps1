<#
.SYNOPSIS
  Drives Cinebench 2024/2026 headless as a sustained CPU then GPU load for thermal characterization.

.DESCRIPTION
  The in-app "Calibrate" button already launches Cinebench itself and reads the sensors, so for the
  normal flow you do NOT need this script. Use it when you want a reproducible external load - e.g.
  to collect cool_mode_log.csv with Cool Mode logging on, or to stress the machine while watching
  HWiNFO. It runs the multi-core CPU test and the Redshift GPU test back to back, each kept busy for
  the requested duration, then exits.

  Pair with the in-app Calibrate (writes AppData\thermal_profile.json + thermal_samples.csv) or, for
  an offline fit, run: python fit_thermal_profile.py thermal_samples.csv --out thermal_profile.json

.PARAMETER CinebenchPath
  Full path to Cinebench.exe. Defaults to the LLT setting if present, else a Downloads guess.

.PARAMETER Minutes
  Minutes to hold each pass (CPU, then GPU). Default 12.

.PARAMETER Pass
  Which pass(es) to run: Cpu, Gpu, or Both (default).

.EXAMPLE
  ./characterize.ps1 -CinebenchPath "C:\Users\me\Downloads\Cinebench2026_win_x86_64\Cinebench.exe" -Minutes 15
#>
[CmdletBinding()]
param(
    [string]$CinebenchPath,
    [int]$Minutes = 12,
    [ValidateSet('Cpu', 'Gpu', 'Both')]
    [string]$Pass = 'Both'
)

$ErrorActionPreference = 'Stop'

function Resolve-CinebenchPath {
    param([string]$Explicit)
    if ($Explicit) { return $Explicit }

    $settings = Join-Path $env:LOCALAPPDATA 'LenovoLegionToolkit\thermal_characterization.json'
    if (Test-Path $settings) {
        try {
            $p = (Get-Content $settings -Raw | ConvertFrom-Json).CinebenchPath
            if ($p) { return $p }
        } catch { }
    }
    return (Join-Path $env:USERPROFILE 'Downloads\Cinebench2026_win_x86_64\Cinebench.exe')
}

function Invoke-CinebenchPass {
    param([string]$Exe, [string]$Target, [int]$Minutes)

    $flag = if ($Target -eq 'Gpu') { 'g_cinebenchGPUTest=true' } else { 'g_cinebenchCpuXTest=true' }
    # Cinebench 2026 needs its UI/render stack for GPU work on some systems; CPU remains headless.
    $uiFlag = ''
    $args = "$uiFlag $flag g_cinebenchMinimumTestDuration=30 g_acceptLicense=true".Trim()
    $deadline = (Get-Date).AddMinutes($Minutes)

    Write-Host "[$Target] load for $Minutes min ..." -ForegroundColor Cyan
    while ((Get-Date) -lt $deadline) {
        $proc = Start-Process -FilePath $Exe -ArgumentList $args -PassThru -WindowStyle Hidden
        # Keep the load continuous: relaunch if the run finishes before the deadline.
        while (-not $proc.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }
        if (-not $proc.HasExited) { $proc.Kill() | Out-Null; $proc.WaitForExit() }
    }
    Write-Host "[$Target] done." -ForegroundColor Green
}

$exe = Resolve-CinebenchPath -Explicit $CinebenchPath
if (-not (Test-Path $exe)) {
    Write-Error "Cinebench.exe not found at: $exe  (pass -CinebenchPath)"
    exit 1
}

Write-Host "Cinebench: $exe"
Write-Host "Tip: enable Cool Mode logging or run the in-app Calibrate while this load runs." -ForegroundColor Yellow

if ($Pass -in @('Cpu', 'Both')) { Invoke-CinebenchPass -Exe $exe -Target 'Cpu' -Minutes $Minutes }
if ($Pass -in @('Gpu', 'Both')) { Invoke-CinebenchPass -Exe $exe -Target 'Gpu' -Minutes $Minutes }

Write-Host "Characterization load complete." -ForegroundColor Green
