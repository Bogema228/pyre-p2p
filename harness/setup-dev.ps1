param(
    [string]$PyreDir = "C:\Program Files (x86)\Steam\steamapps\common\Pyre",
    [switch]$Decompile
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

if (-not (Test-Path (Join-Path $PyreDir "x64\Pyre.exe"))) {
    Write-Error "Pyre.exe not found in '$PyreDir\x64'. Pass your install path via -PyreDir."
    exit 1
}

# Create dual local test sandboxes sharing Content\ via junction
foreach ($peer in @("peer-a", "peer-b")) {
    $PeerDir = Join-Path $RepoRoot "sandbox\$peer"
    New-Item -ItemType Directory -Force $PeerDir | Out-Null
    Copy-Item -Recurse -Force (Join-Path $PyreDir "x64") (Join-Path $PeerDir "x64")

    $ContentLink = Join-Path $PeerDir "Content"
    if (-not (Test-Path $ContentLink)) {
        cmd /c mklink /J "`"$ContentLink`"" "`"$(Join-Path $PyreDir 'Content')`"" | Out-Null
    }
}

# Optional: decompile managed assemblies into ref/ for reverse engineering
if ($Decompile) {
    $RefDir = Join-Path $RepoRoot "ref"
    New-Item -ItemType Directory -Force $RefDir | Out-Null
    ilspycmd -p -o (Join-Path $RefDir "EngineDecompiled") (Join-Path $PyreDir "x64\Engine.dll")
    ilspycmd -p -o (Join-Path $RefDir "PyreExeDecompiled") (Join-Path $PyreDir "x64\Pyre.exe")

    $RefContent = Join-Path $RefDir "Content"
    if (-not (Test-Path $RefContent)) {
        cmd /c mklink /J "`"$RefContent`"" "`"$(Join-Path $PyreDir 'Content')`"" | Out-Null
    }
}

Write-Host "Dev sandbox ready. Run harness\run-desync-test.ps1 to build and test." -ForegroundColor Green
