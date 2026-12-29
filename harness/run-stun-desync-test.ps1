param(
    [int]$TargetTicks = 3600,
    [int]$TimeoutSeconds = 120,
    [int]$DelayFrames = 3,
    [int]$Seed = 1337,
    [string]$StunServer = "",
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

$HashCsvA = Join-Path $LogsDir "stun-peer-a-hashes.csv"
$HashCsvB = Join-Path $LogsDir "stun-peer-b-hashes.csv"
$LogFileA = Join-Path $LogsDir "stun-peer-a.log"
$LogFileB = Join-Path $LogsDir "stun-peer-b.log"
$TokFileA = Join-Path $LogsDir "stun-token-a.txt"
$TokFileB = Join-Path $LogsDir "stun-token-b.txt"

# 1. Build solution
if (-not $SkipBuild) {
    Write-Host "[stun-harness] Building $SlnPath..." -ForegroundColor Cyan
    & dotnet build $SlnPath -c Debug --no-restore -m:1 -nr:false
    if ($LASTEXITCODE -ne 0) {
        Write-Error "[stun-harness] Build failed with exit code $LASTEXITCODE."
        exit 2
    }
}

# 2. Locate compiled launcher output
if ([string]::IsNullOrWhiteSpace($BuildOutDir)) {
    $LauncherBin = Get-ChildItem -Path (Join-Path $RepoRoot "src") -Filter "PyreP2PLauncher.exe" -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\obj\\' } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if (-not $LauncherBin) {
        Write-Error "[stun-harness] Could not find PyreP2PLauncher.exe under src\."
        exit 2
    }
    $BuildOutDir = $LauncherBin.DirectoryName
}

# 3. Deploy to both sandboxes
Write-Host "[stun-harness] Deploying from $BuildOutDir..." -ForegroundColor Cyan
$DeployExtensions = @(".exe", ".dll", ".pdb", ".config", ".json")
$FilesToDeploy = Get-ChildItem -Path $BuildOutDir -File | Where-Object { $DeployExtensions -contains $_.Extension.ToLower() }

foreach ($TargetDir in @($PeerADir, $PeerBDir)) {
    foreach ($File in $FilesToDeploy) {
        if ($File.Name -in @("Pyre.exe", "Engine.dll")) { continue }
        Copy-Item -Path $File.FullName -Destination (Join-Path $TargetDir $File.Name) -Force
    }
}

# 4. Clear stale logs and tokens
foreach ($Path in @($HashCsvA, $HashCsvB, $LogFileA, $LogFileB, $TokFileA, $TokFileB)) {
    if (Test-Path $Path) { Remove-Item $Path -Force }
}

# 5. Launch both peers in stun-manual mode with automated temp-file invite-token exchange
$ExtraStun = if (-not [string]::IsNullOrWhiteSpace($StunServer)) { "--stun-server $StunServer" } else { "" }

$ArgsA = @(
    "--transport", "stun-manual",
    "--peer", "auto",
    "--host",
    "--local-port", "0",
    "--seed", $Seed,
    "--delay", $DelayFrames,
    "--target-ticks", $TargetTicks,
    "--scripted-input",
    "--write-token-file", "`"$TokFileA`"",
    "--read-token-file", "`"$TokFileB`"",
    "--hash-csv", "`"$HashCsvA`"",
    "--log-file", "`"$LogFileA`"",
    $ExtraStun
) -join " "

$ArgsB = @(
    "--transport", "stun-manual",
    "--peer", "auto",
    "--join",
    "--local-port", "0",
    "--seed", $Seed,
    "--delay", $DelayFrames,
    "--target-ticks", $TargetTicks,
    "--scripted-input",
    "--write-token-file", "`"$TokFileB`"",
    "--read-token-file", "`"$TokFileA`"",
    "--hash-csv", "`"$HashCsvB`"",
    "--log-file", "`"$LogFileB`"",
    $ExtraStun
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
    Write-Host "[stun-harness] Launching Peer A (--host) and Peer B (--join) in stun-manual mode | Delay=$DelayFrames Seed=$Seed" -ForegroundColor Cyan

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
            Write-Host "[stun-harness] Both peers reached target tick $TargetTicks in $([int]$Stopwatch.Elapsed.TotalSeconds)s." -ForegroundColor Green
            $ReachedTarget = $true
            break
        }

        if ($ProcA.HasExited -or $ProcB.HasExited) {
            Write-Host "[stun-harness] One or both peers exited early (A=$($ProcA.HasExited), B=$($ProcB.HasExited))." -ForegroundColor Yellow
            break
        }
    }

    if (-not $ReachedTarget -and -not ($ProcA.HasExited -or $ProcB.HasExited)) {
        Write-Host "[stun-harness] Timeout (${TimeoutSeconds}s) reached. Stopping peers..." -ForegroundColor Yellow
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

# Report STUN & Token telemetry
Write-Host "`n--- STUN & Token Telemetry ---" -ForegroundColor Cyan
foreach ($Pair in @(@("Peer A", $TokFileA, $LogFileA), @("Peer B", $TokFileB, $LogFileB))) {
    $Tok = if (Test-Path $Pair[1]) { (Get-Content $Pair[1] -Raw).Trim() } else { "<missing>" }
    Write-Host "$($Pair[0]) Token (len=$($Tok.Length)): $Tok"
    if (Test-Path $Pair[2]) {
        Get-Content $Pair[2] | Where-Object { $_ -match 'STUN discovery|UDP hole-punching CONNECTED|Adopted deterministically|Handshake complete' } | ForEach-Object { Write-Host "  $_" }
    }
}

# Validate CSV frame hashes
if (-not (Test-Path $HashCsvA) -or -not (Test-Path $HashCsvB)) {
    Write-Host "[FAIL] Missing hash CSV output (A=$(Test-Path $HashCsvA), B=$(Test-Path $HashCsvB))." -ForegroundColor Red
    exit 1
}

$RowsA = @(Import-Csv -Path $HashCsvA)
$RowsB = @(Import-Csv -Path $HashCsvB)
if ($RowsA.Count -eq 0 -or $RowsB.Count -eq 0) {
    Write-Host "[FAIL] Empty hash CSV output." -ForegroundColor Red
    exit 1
}

$MapA = @{}; foreach ($Row in $RowsA) { $MapA[[int]$Row.Tick] = $Row }
$MapB = @{}; foreach ($Row in $RowsB) { $MapB[[int]$Row.Tick] = $Row }
$SharedTicks = @($MapA.Keys | Where-Object { $MapB.ContainsKey($_) } | Sort-Object)

$Columns = $RowsA[0].PSObject.Properties.Name
foreach ($Tick in $SharedTicks) {
    $A = $MapA[$Tick]
    $B = $MapB[$Tick]
    if ($A.StateHash -ne $B.StateHash) {
        Write-Host "`n[DESYNC] First mismatch at Tick $Tick (A=$($A.StateHash), B=$($B.StateHash))" -ForegroundColor Red
        foreach ($Col in $Columns) {
            if ($Col -in @("Tick", "StateHash")) { continue }
            if ($A.$Col -ne $B.$Col) {
                Write-Host ("    {0,-20} A={1}  |  B={2}" -f $Col, $A.$Col, $B.$Col) -ForegroundColor Yellow
            }
        }
        exit 1
    }
}

$MaxSharedTick = $SharedTicks[-1]
if ($MaxSharedTick -lt $TargetTicks) {
    Write-Host "[INCOMPLETE] Matched up to Tick $MaxSharedTick (target: $TargetTicks)." -ForegroundColor Yellow
    exit 1
}

Write-Host "[PASS] STUN P2P: Zero desyncs across $($SharedTicks.Count) checkpoints up to Tick $MaxSharedTick!" -ForegroundColor Green
exit 0
