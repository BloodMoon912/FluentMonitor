# memory-bench.ps1 - unattended memory baseline for FluentMonitor (Task B, stage 0).
#
# Runs the Release exe Count times with memory-bench.flag next to it. With that flag the app
# replays a fixed sequence after startup (120 s settle, one popup open/close, 30 s, thirty
# open/close cycles at 1 s apart, 60 s, one settings open/close, 30 s, exit) and writes one CSV
# per run into <exe>\logs\memory-bench-<timestamp>.csv. This script collects those CSVs into
# OutputDir and keeps the runs comparable: no leftover instance, no stale shutdown.sentinel, and
# the flag exists only for the duration of one run.
#
# The app self-elevates through UAC and never runs unelevated, so this script relaunches ITSELF
# elevated once instead of letting every run raise its own prompt. It is PowerShell 5.1
# compatible on purpose: the elevated helper is Windows PowerShell, not the Store build of pwsh
# (a MSIX pwsh cannot run elevated at all).
#
# ASCII only: a 5.1 host reads a BOM-less script as ANSI, so non-ASCII text in here would depend
# on the machine code page.
[CmdletBinding()]
param(
    # Defaults to the Release build of this repo.
    [string]$ExePath = '',
    # Where the collected CSVs land. Defaults to <repo>\artifacts\memory-bench.
    [string]$OutputDir = '',
    # Runs per invocation. One run is one app launch and takes about 5.2 minutes.
    [int]$Count = 5,
    # Prefix for the collected names: <Label>-run1.csv, <Label>-summary.txt, ...
    [string]$Label = 'bench',
    # A run that has not exited by then counts as hung (standard needs ~5.2 min, long ~14 min).
    [int]$TimeoutMinutes = 15,
    # standard | long | long-smoke: written to memory-bench-scenario.txt next to the exe, which is
    # how the app picks its sequence (src/Bench/MemoryBench.cs).
    [string]$Scenario = 'standard',
    # Also ask the app for a heap dump at the long run's cycle 0/150/300 (creates memory-gcdump.flag;
    # dotnet-gcdump must be installed). Dumps land in <exe>\logs as gcdump-c0/150/300.gcdump.
    [switch]$Gcdump
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
if (-not $ExePath) { $ExePath = Join-Path $repo 'bin\Release\net8.0-windows10.0.19041.0\win-x64\FluentMonitor.exe' }
if (-not [IO.Path]::IsPathRooted($ExePath)) { $ExePath = Join-Path $repo $ExePath }
if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "exe not found: $ExePath - build it first (dotnet build -c Release); Debug numbers are not accepted"
}
$exeDir = Split-Path -Parent $ExePath
if (-not $OutputDir) { $OutputDir = Join-Path $repo 'artifacts\memory-bench' }
if (-not [IO.Path]::IsPathRooted($OutputDir)) { $OutputDir = Join-Path $repo $OutputDir }
if (-not (Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null }

$scenario = $Scenario.ToLowerInvariant()
switch ($scenario) {
    'standard'   { $expectedRows = 8 }
    'long'       { $expectedRows = 12 }
    'long-smoke' { $expectedRows = 7 }
    'hold'       { $expectedRows = 2 }
    'settle'     { $expectedRows = 2 }
 'open-once'  { $expectedRows = 5 }
'reuse3'     { $expectedRows = 8 }
'reuse6'     { $expectedRows = 11 }
    'gdi-base'   { $expectedRows = 7 }
    'gdi-noicon' { $expectedRows = 7 }
    'gdi-nomica' { $expectedRows = 7 }
    'gdi-bare'   { $expectedRows = 7 }
    'gdi-check'  { $expectedRows = 9 }
    'gdi-window' { $expectedRows = 7 }
    'gdi-wincontent' { $expectedRows = 7 }
    'gdi-iconwork' { $expectedRows = 7 }
    default      { throw ("unknown scenario '{0}' - use standard, long, long-smoke, hold, settle, open-once, reuse3, reuse6, gdi-base, gdi-noicon, gdi-nomica, gdi-bare, gdi-check, gdi-window, gdi-wincontent or gdi-iconwork" -f $Scenario) }
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $isAdmin) {
    Write-Host 'not elevated - relaunching this script once through UAC so every run inherits elevation'
    $childArgs = @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath,
        '-ExePath', $ExePath, '-OutputDir', $OutputDir,
        '-Count', $Count, '-Label', $Label, '-TimeoutMinutes', $TimeoutMinutes,
        '-Scenario', $scenario)
    if ($Gcdump) { $childArgs += '-Gcdump' }
    $pwsh51 = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $child = Start-Process -FilePath $pwsh51 -ArgumentList $childArgs -Verb RunAs -PassThru -Wait
    Write-Host ('elevated run finished (pid {0}); results: {1}' -f $child.Id, (Join-Path $OutputDir ($Label + '-summary.txt')))
    exit 0
}

$flag = Join-Path $exeDir 'memory-bench.flag'
$scenarioFile = Join-Path $exeDir 'memory-bench-scenario.txt'
$gcdumpFlag = Join-Path $exeDir 'memory-gcdump.flag'
$sentinel = Join-Path $exeDir 'shutdown.sentinel'
$logDir = Join-Path $exeDir 'logs'

# A missing settings.yaml makes the app a new install, and a new install blocks startup on the
# first-run guide until it is dismissed (two minutes of dialog, and the bench has not started yet).
# Seed the two answers the bench needs instead of waiting for a timeout; an existing file is never
# touched, so a real profile next to the exe keeps its own settings.
$settings = Join-Path $exeDir 'settings.yaml'
if (-not (Test-Path -LiteralPath $settings)) {
    "startupGuideCompleted: true`nelevationConsent: true`n" | Set-Content -LiteralPath $settings -Encoding UTF8 -NoNewline
    Write-Host 'created settings.yaml (startup guide answered, elevation consent recorded) so the run does not wait on the guide'
}
$summary = Join-Path $OutputDir ($Label + '-summary.txt')

# Both switches are files next to the exe, not environment variables: the app relaunches itself
# elevated and does not inherit the parent's environment (gotcha 63).
Set-Content -LiteralPath $scenarioFile -Value $scenario -Encoding ASCII
if ($Gcdump) { New-Item -ItemType File -Force -Path $gcdumpFlag | Out-Null }

("# label=$Label runs=$Count scenario=$scenario expectedRows=$expectedRows gcdump=$($Gcdump.IsPresent) exe=$ExePath started=" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) | Set-Content -LiteralPath $summary -Encoding UTF8

$vmmap = @(Get-Command vmmap64.exe, vmmap.exe -ErrorAction SilentlyContinue)
if ($vmmap.Count -eq 0) {
    Write-Host 'VMMap not installed - collecting the per-run CSVs only (see docs/memory-measurement.md 3.1)'
}

$failed = $false
for ($i = 1; $i -le $Count; $i++) {
    $running = @(Get-Process -Name 'FluentMonitor' -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        $msg = 'run ' + $i + ': an existing FluentMonitor instance is running (pid ' + $running[0].Id +
            '); this script never terminates a process it did not start - close it first'
        Write-Host $msg
        Add-Content -LiteralPath $summary -Value $msg -Encoding UTF8
        $failed = $true
        break
    }

    # A leftover sentinel from a manual build makes the app quit right after startup.
    if (Test-Path -LiteralPath $sentinel) {
        Remove-Item -LiteralPath $sentinel -Force
        Write-Host 'removed a stale shutdown.sentinel'
    }

    $before = @{}
    if (Test-Path -LiteralPath $logDir) {
        Get-ChildItem -LiteralPath $logDir -Filter 'memory-bench-*.csv' -ErrorAction SilentlyContinue |
            ForEach-Object { $before[$_.Name] = $true }
    }

    New-Item -ItemType File -Force -Path $flag | Out-Null
    Write-Host ('run {0}/{1}: launching {2}' -f $i, $Count, (Split-Path -Leaf $ExePath))
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $ExePath -WorkingDirectory $exeDir -PassThru
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $exited = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        $proc.Refresh()
        if ($proc.HasExited) { $exited = $true; break }
    }
    $watch.Stop()

    if (-not $exited) {
        $msg = 'run ' + $i + ': did not exit within ' + $TimeoutMinutes + ' minutes - stopping the instance this script started (pid ' + $proc.Id + ')'
        Write-Host $msg
        Add-Content -LiteralPath $summary -Value $msg -Encoding UTF8
        try { $proc | Stop-Process -Force } catch { }
        $failed = $true
    }

    Remove-Item -LiteralPath $flag -Force -ErrorAction SilentlyContinue

    $fresh = @()
    if (Test-Path -LiteralPath $logDir) {
        $fresh = @(Get-ChildItem -LiteralPath $logDir -Filter 'memory-bench-*.csv' -ErrorAction SilentlyContinue |
            Where-Object { -not $before.ContainsKey($_.Name) } | Sort-Object LastWriteTime)
    }

    if ($fresh.Count -eq 1) {
        $dest = Join-Path $OutputDir ('{0}-run{1}.csv' -f $Label, $i)
        Copy-Item -LiteralPath $fresh[0].FullName -Destination $dest -Force
        # ChangeExtension(x, $null) leaves the trailing dot, so the old path never matched the
        # companion file and the UI-stall number was quietly dropped.
        $beatSrc = Join-Path ([IO.Path]::GetDirectoryName($fresh[0].FullName)) ([IO.Path]::GetFileNameWithoutExtension($fresh[0].Name) + '-beat.txt')
        if (Test-Path -LiteralPath $beatSrc) {
            $beatDest = Join-Path $OutputDir ([IO.Path]::GetFileNameWithoutExtension($dest) + '-beat.txt')
            Copy-Item -LiteralPath $beatSrc -Destination $beatDest -Force
        }
        $rows = (Get-Content -LiteralPath $dest).Count - 1
        if ($rows -lt $expectedRows) {
            # A complete sequence writes $expectedRows snapshot rows (standard 8, long 12). Fewer
            # means the app died (or was killed) before the sequence finished, and such a CSV must
            # never be averaged with a real run.
            $line = ('run {0}: FAILED  seconds={1:F1}  csv={2}  rows={3} (a complete {4} run writes {5} rows)' -f $i, $watch.Elapsed.TotalSeconds, (Split-Path -Leaf $dest), $rows, $scenario, $expectedRows)
            Write-Host $line
            Add-Content -LiteralPath $summary -Value $line -Encoding UTF8
            $failed = $true
        } else {
            $line = ('run {0}: ok  seconds={1:F1}  csv={2}  rows={3}' -f $i, $watch.Elapsed.TotalSeconds, (Split-Path -Leaf $dest), $rows)
            Write-Host $line
            Add-Content -LiteralPath $summary -Value $line -Encoding UTF8
        }
    } else {
        $line = ('run {0}: FAILED  seconds={1:F1}  new_csv_files={2}  exited={3}' -f $i, $watch.Elapsed.TotalSeconds, $fresh.Count, $exited)
        Write-Host $line
        Add-Content -LiteralPath $summary -Value $line -Encoding UTF8
        $failed = $true
    }

    # The log carries what the CSV cannot: the per-open Show->Painted timing and every snapshot
    # line in context. Keep a copy of the day log next to the run CSV.
    if (Test-Path -LiteralPath $logDir) {
        $todayLog = Get-ChildItem -LiteralPath $logDir -Filter ('FluentMonitor-' + (Get-Date -Format 'yyyy-MM-dd') + '.log') -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($null -ne $todayLog) {
            Copy-Item -LiteralPath $todayLog.FullName -Destination (Join-Path $OutputDir ('{0}-run{1}.log' -f $Label, $i)) -Force
        }
    }

    # The taskbar overlay lives on its own STA thread and the log writer still holds the file:
    # give the process a moment so two runs never share a log handle.
    Start-Sleep -Seconds 5
    if ($failed) { break }
}

Remove-Item -LiteralPath $flag -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $scenarioFile -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $gcdumpFlag -Force -ErrorAction SilentlyContinue
"# finished=" + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') | Add-Content -LiteralPath $summary -Encoding UTF8
Write-Host ('summary: {0}' -f $summary)
if ($failed) { exit 1 }
exit 0