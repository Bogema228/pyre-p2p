param(
    [int]$TargetTicks = 3600,
    [int]$TimeoutSeconds = 90,
    [int]$DelayFrames = 3,
    [int]$Seed = 1337,
    [int]$ArtificialLatencyMs = 0,
    [int]$PacketLossPct = 0,
    [int]$PortA = 7777,
    [int]$PortB = 7778,
    [switch]$SkipBuild,
    [string]$BuildOutDir = ""
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$SlnPath  = Join-Path $RepoRoot "src\PyreP2P.sln"
$PeerADir = Join-Path $RepoRoot "sandbox\peer-a\x64"
$PeerBDir = Join-Path $RepoRoot "sandbox\peer-b\x64"
$LogsDir  = Join-Path $RepoRoot "logs"

New-Item -ItemType Directory -Force $LogsDir | Out-Null

$HashCsvA = Join-Path $LogsDir "peer-a-hashes.csv"
$HashCsvB = Join-Path $LogsDir "peer-b-hashes.csv"
$LogFileA = Join-Path $LogsDir "peer-a.log"
$LogFileB = Join-Path $LogsDir "peer-b.log"

# 1. Build solution
if (-not $SkipBuild) {
    Write-Host "[harness] Building $SlnPath..." -ForegroundColor Cyan
    & dotnet build $SlnPath -c Debug
    if ($LASTEXITCODE -ne 0) {
        Write-Error "[harness] Build failed with exit code $LASTEXITCODE."
        exit 2
    }
}

# 2. Locate compiled launcher output (handles any net4xx / x64 output path)
if ([string]::IsNullOrWhiteSpace($BuildOutDir)) {
    $LauncherBin = Get-ChildItem -Path (Join-Path $RepoRoot "src") -Filter "PyreP2PLauncher.exe" -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\obj\\' } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if (-not $LauncherBin) {
        Write-Error "[harness] Could not find PyreP2PLauncher.exe under src\. Pass -BuildOutDir explicitly."
        exit 2
    }
    $BuildOutDir = $LauncherBin.DirectoryName
}

# 3. Deploy mod & launcher binaries to both sandboxes
Write-Host "[harness] Deploying from $BuildOutDir..." -ForegroundColor Cyan
$DeployExtensions = @(".exe", ".dll", ".pdb", ".config", ".json")
$FilesToDeploy = Get-ChildItem -Path $BuildOutDir -File | Where-Object { $DeployExtensions -contains $_.Extension.ToLower() }

foreach ($TargetDir in @($PeerADir, $PeerBDir)) {
    if (-not (Test-Path $TargetDir)) {
        Write-Error "[harness] Sandbox directory missing: $TargetDir"
        exit 2
    }
    foreach ($File in $FilesToDeploy) {
        # Never overwrite original game binaries if they somehow appeared in output
        if ($File.Name -in @("Pyre.exe", "Engine.dll")) { continue }
        Copy-Item -Path $File.FullName -Destination (Join-Path $TargetDir $File.Name) -Force
    }
}

# 4. Clear stale logs
foreach ($Path in @($HashCsvA, $HashCsvB, $LogFileA, $LogFileB)) {
    if (Test-Path $Path) { Remove-Item $Path -Force }
}

# 5. Launch both peers over 127.0.0.1
$ArgsA = @(
    "--peer", "A",
    "--local-port", $PortA,
    "--remote-port", $PortB,
    "--seed", $Seed,
    "--delay", $DelayFrames,
    "--target-ticks", $TargetTicks,
    "--latency-ms", $ArtificialLatencyMs,
    "--loss-pct", $PacketLossPct,
    "--scripted-input",
    "--hash-csv", "`"$HashCsvA`"",
    "--log-file", "`"$LogFileA`""
) -join " "

$ArgsB = @(
    "--peer", "B",
    "--local-port", $PortB,
    "--remote-port", $PortA,
    "--seed", $Seed,
    "--delay", $DelayFrames,
    "--target-ticks", $TargetTicks,
    "--latency-ms", $ArtificialLatencyMs,
    "--loss-pct", $PacketLossPct,
    "--scripted-input",
    "--hash-csv", "`"$HashCsvB`"",
    "--log-file", "`"$LogFileB`""
) -join " "

$ProcA = $null
$ProcB = $null

function Get-MaxLoggedTick([string]$CsvPath) {
    if (-not (Test-Path $CsvPath)) { return -1 }
    try {
        $LastLine = Get-Content -Path $CsvPath -Tail 1 -ErrorAction SilentlyContinue
        if (-not $LastLine -or $LastLine.StartsWith("Tick")) { return -1 }
        $FirstCol = ($LastLine -split ",")[0]
        $Parsed = 0
        if ([int]::TryParse($FirstCol, [ref]$Parsed)) { return $Parsed }
    } catch {}
    return -1
}

try {
    Write-Host "[harness] Launching Peer A (UDP $PortA) and Peer B (UDP $PortB) | Delay=$DelayFrames Seed=$Seed Lag=${ArtificialLatencyMs}ms Loss=${PacketLossPct}%" -ForegroundColor Cyan

    $ProcA = Start-Process -FilePath (Join-Path $PeerADir "PyreP2PLauncher.exe") -ArgumentList $ArgsA -WorkingDirectory $PeerADir -PassThru
    Start-Sleep -Milliseconds 500
    $ProcB = Start-Process -FilePath (Join-Path $PeerBDir "PyreP2PLauncher.exe") -ArgumentList $ArgsB -WorkingDirectory $PeerBDir -PassThru

    $Stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $ReachedTarget = $false

    while ($Stopwatch.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        Start-Sleep -Seconds 1

        $TickA = Get-MaxLoggedTick $HashCsvA
        $TickB = Get-MaxLoggedTick $HashCsvB

        if ($TickA -ge $TargetTicks -and $TickB -ge $TargetTicks) {
            Write-Host "[harness] Both peers reached target tick $TargetTicks in $([int]$Stopwatch.Elapsed.TotalSeconds)s." -ForegroundColor Green
            $ReachedTarget = $true
            break
        }

        if ($ProcA.HasExited -or $ProcB.HasExited) {
            Write-Host "[harness] One or both peers exited early (A=$($ProcA.HasExited), B=$($ProcB.HasExited))." -ForegroundColor Yellow
            break
        }
    }

    if (-not $ReachedTarget -and -not ($ProcA.HasExited -or $ProcB.HasExited)) {
        Write-Host "[harness] Timeout (${TimeoutSeconds}s) reached. Stopping peers..." -ForegroundColor Yellow
    }
}
finally {
    foreach ($Proc in @($ProcA, $ProcB)) {
        if ($Proc -and -not $Proc.HasExited) {
            try { Stop-Process -Id $Proc.Id -Force -ErrorAction SilentlyContinue } catch {}
        }
    }
    Start-Sleep -Milliseconds 500
}

# 6. Validate and diff CSV frame hashes
function Show-LogTails {
    foreach ($Label in @(@("Peer A", $LogFileA), @("Peer B", $LogFileB))) {
        Write-Host "`n--- Last 15 lines of $($Label[0]) log ---" -ForegroundColor DarkYellow
        if (Test-Path $Label[1]) {
            Get-Content -Path $Label[1] -Tail 15
        } else {
            Write-Host "(log file not created)"
        }
    }
}

if (-not (Test-Path $HashCsvA) -or -not (Test-Path $HashCsvB)) {
    Write-Host "[FAIL] Missing hash CSV output (A=$(Test-Path $HashCsvA), B=$(Test-Path $HashCsvB))." -ForegroundColor Red
    Show-LogTails
    exit 1
}

$RowsA = @(Import-Csv -Path $HashCsvA)
$RowsB = @(Import-Csv -Path $HashCsvB)

if ($RowsA.Count -eq 0 -or $RowsB.Count -eq 0) {
    Write-Host "[FAIL] Empty hash CSV output (A=$($RowsA.Count) rows, B=$($RowsB.Count) rows)." -ForegroundColor Red
    Show-LogTails
    exit 1
}

$MapA = @{}
foreach ($Row in $RowsA) { $MapA[[int]$Row.Tick] = $Row }

$MapB = @{}
foreach ($Row in $RowsB) { $MapB[[int]$Row.Tick] = $Row }

$SharedTicks = @($MapA.Keys | Where-Object { $MapB.ContainsKey($_) } | Sort-Object)

if ($SharedTicks.Count -eq 0) {
    Write-Host "[FAIL] No overlapping ticks between Peer A and Peer B." -ForegroundColor Red
    Show-LogTails
    exit 1
}

$Columns = $RowsA[0].PSObject.Properties.Name

foreach ($Tick in $SharedTicks) {
    $A = $MapA[$Tick]
    $B = $MapB[$Tick]

    if ($A.StateHash -ne $B.StateHash) {
        Write-Host "`n[DESYNC] First mismatch at Tick $Tick" -ForegroundColor Red
        Write-Host "  Peer A Hash: $($A.StateHash)" -ForegroundColor Red
        Write-Host "  Peer B Hash: $($B.StateHash)" -ForegroundColor Red
        Write-Host "  Diverging fields:" -ForegroundColor Yellow

        foreach ($Col in $Columns) {
            if ($Col -in @("Tick", "StateHash")) { continue }
            $ValA = $A.$Col
            $ValB = $B.$Col
            if ($ValA -ne $ValB) {
                Write-Host ("    {0,-20} A={1}  |  B={2}" -f $Col, $ValA, $ValB) -ForegroundColor Yellow
            }
        }
        exit 1
    }
}

$MaxSharedTick = $SharedTicks[-1]
if ($MaxSharedTick -lt $TargetTicks) {
    Write-Host "[INCOMPLETE] All $($SharedTicks.Count) shared checkpoints matched, but max tick was $MaxSharedTick (target: $TargetTicks)." -ForegroundColor Yellow
    Show-LogTails
    exit 1
}

Write-Host "[PASS] Zero desyncs across $($SharedTicks.Count) checkpoints up to Tick $MaxSharedTick!" -ForegroundColor Green
exit 0
