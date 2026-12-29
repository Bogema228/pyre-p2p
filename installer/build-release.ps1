param(
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"

$InstallerDir = $PSScriptRoot
$RepoRoot     = Split-Path -Parent $InstallerDir
$SlnPath      = Join-Path $RepoRoot "src\PyreP2P.sln"
$BuildOutDir  = Join-Path $RepoRoot "src\PyreP2P.Launcher\bin\x64\Release\net48"
$DistDir      = Join-Path $RepoRoot "dist"
$StageDir     = Join-Path $DistDir "payload"
$IssPath      = Join-Path $InstallerDir "PyreP2P.iss"
$DefaultCfg   = Join-Path $InstallerDir "config.json"
$OutputExe    = Join-Path $DistDir "PyreP2P-Setup-v0.1.0.exe"

Write-Host "=== Pyre P2P Release Build & Installer Packaging ===" -ForegroundColor Cyan

# 1. Build Release x64 solution
Write-Host "[release] Building $SlnPath (-c Release -p:Platform=x64)..." -ForegroundColor Cyan
$buildArgs = @("build", $SlnPath, "-c", "Release", "-p:Platform=x64", "-m:1", "-nr:false")
if ($NoRestore) {
    $buildArgs += "--no-restore"
}
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error "[release] dotnet build failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

if (-not (Test-Path $BuildOutDir)) {
    Write-Error "[release] Expected build output directory not found: $BuildOutDir"
    exit 2
}

# 2. Clean and stage ONLY our mod payload into dist/payload/
if (Test-Path $StageDir) {
    Remove-Item -Path $StageDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

# Original game binaries and debug symbols that MUST NEVER be shipped
$ForbiddenNames = @(
    "Pyre.exe",
    "Engine.dll",
    "MonoGame.Framework.Windows.dll",
    "NLua.dll",
    "KeraLua.dll",
    "lua52.dll",
    "SDL2.dll",
    "OpenTK.dll",
    "fmod.dll",
    "fmodstudio.dll",
    "steam_api64.dll",
    "SteamWrapper.dll",
    "Bink2w64.dll",
    "Newtonsoft.Json.dll"
)

# Also strip any stale pre-rename launcher files if they linger in bin\
$SkipNames = @("PyreP2P.Launcher.exe", "PyreP2P.Launcher.exe.config")

$AllowedExtensions = @(".exe", ".dll", ".config", ".json")

Write-Host "[release] Staging payload into $StageDir..." -ForegroundColor Cyan
$buildFiles = Get-ChildItem -Path $BuildOutDir -File
foreach ($file in $buildFiles) {
    $ext = $file.Extension.ToLowerInvariant()
    if ($ext -eq ".pdb") {
        Write-Host "  [strip] $($file.Name) (debug symbols)" -ForegroundColor DarkGray
        continue
    }
    if ($ForbiddenNames -contains $file.Name) {
        Write-Host "  [strip] $($file.Name) (original game binary)" -ForegroundColor Yellow
        continue
    }
    if ($SkipNames -contains $file.Name) {
        Write-Host "  [strip] $($file.Name) (legacy launcher artifact)" -ForegroundColor DarkGray
        continue
    }
    if ($AllowedExtensions -notcontains $ext) {
        continue
    }

    Copy-Item -Path $file.FullName -Destination (Join-Path $StageDir $file.Name) -Force
}

if (-not (Test-Path $DefaultCfg)) {
    Write-Error "[release] Default config.json not found at: $DefaultCfg"
    exit 2
}
Copy-Item -Path $DefaultCfg -Destination (Join-Path $StageDir "config.json") -Force

# 3. Strict payload audit: abort if ANY original game binary or .pdb is present, or required files are missing
$stagedFiles = Get-ChildItem -Path $StageDir -Recurse -File
foreach ($f in $stagedFiles) {
    if ($f.Extension.ToLowerInvariant() -eq ".pdb") {
        Write-Error "[release] ABORT: Debug symbol file '$($f.Name)' found in dist/payload/!"
        exit 3
    }
    if ($ForbiddenNames -contains $f.Name) {
        Write-Error "[release] ABORT: Original game binary '$($f.Name)' found in dist/payload/!"
        exit 3
    }
}

$RequiredFiles = @("PyreP2PLauncher.exe", "PyreP2P.Mod.dll", "0Harmony.dll", "config.json")
foreach ($req in $RequiredFiles) {
    if (-not (Test-Path (Join-Path $StageDir $req))) {
        Write-Error "[release] ABORT: Required payload file '$req' missing from dist/payload/!"
        exit 3
    }
}

Write-Host "[release] Verified clean payload ($($stagedFiles.Count) files):" -ForegroundColor Green
foreach ($f in ($stagedFiles | Sort-Object Name)) {
    Write-Host ("  - {0,-32} {1,10:N0} bytes" -f $f.Name, $f.Length)
}

# 4. Locate Inno Setup Compiler (ISCC.exe)
$isccCandidates = @()
$cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
if ($cmd -and $cmd.Source) { $isccCandidates += $cmd.Source }
$isccCandidates += "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
$isccCandidates += "C:\Program Files\Inno Setup 6\ISCC.exe"
if ($env:LOCALAPPDATA) {
    $isccCandidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
}

$IsccPath = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $IsccPath) {
    Write-Error "[release] Inno Setup 6 compiler (ISCC.exe) not found in PATH, Program Files (x86), Program Files, or LocalAppData."
    exit 4
}

Write-Host "[release] Compiling $IssPath with $IsccPath..." -ForegroundColor Cyan
& $IsccPath $IssPath
if ($LASTEXITCODE -ne 0) {
    Write-Error "[release] ISCC.exe failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

if (-not (Test-Path $OutputExe)) {
    Write-Error "[release] Expected installer not produced: $OutputExe"
    exit 5
}

# 5. Print final installer size and SHA-256 checksum
$item = Get-Item $OutputExe
$hash = Get-FileHash -Path $OutputExe -Algorithm SHA256
$sizeMB = [Math]::Round($item.Length / 1MB, 2)

Write-Host ""
Write-Host "=== Release Installer Built Successfully ===" -ForegroundColor Green
Write-Host ("  File:    {0}" -f $item.FullName)
Write-Host ("  Size:    {0:N0} bytes ({1:F2} MB)" -f $item.Length, $sizeMB)
Write-Host ("  SHA-256: {0}" -f $hash.Hash)
exit 0
