param(
    [string]$ScreenshotDir = "C:\Users\User\.gemini\antigravity\brain\64ad0484-fa1f-487c-92fb-2e0a2abecffb\scratch\phase3-ui"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PeerAExe = Join-Path $RepoRoot "sandbox\peer-a\x64\PyreP2PLauncher.exe"
$PeerBExe = Join-Path $RepoRoot "sandbox\peer-b\x64\PyreP2PLauncher.exe"
$LogDir = Join-Path $RepoRoot "logs\phase3-ui"
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
New-Item -ItemType Directory -Force -Path $ScreenshotDir | Out-Null

$LogA = Join-Path $LogDir "win-left.log"
$LogB = Join-Path $LogDir "win-right.log"
Remove-Item $LogA, $LogB -ErrorAction SilentlyContinue
Get-ChildItem $LogDir -Filter "online-hashes-*.csv" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;

public static class Win32Ui
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP   = 0x0004;
    public const uint KEYEVENTF_KEYUP      = 0x0002;

    public static void ClickVirtual(IntPtr hwnd, double vx, double vy)
    {
        SetForegroundWindow(hwnd);
        System.Threading.Thread.Sleep(80);
        RECT rc;
        GetClientRect(hwnd, out rc);
        int cw = Math.Max(1, rc.Right - rc.Left);
        int ch = Math.Max(1, rc.Bottom - rc.Top);
        POINT pt = new POINT { X = (int)Math.Round(vx / 1920.0 * cw), Y = (int)Math.Round(vy / 1080.0 * ch) };
        ClientToScreen(hwnd, ref pt);
        SetCursorPos(pt.X, pt.Y);
        System.Threading.Thread.Sleep(120);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(90);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(120);
    }

    public static void HoldKey(IntPtr hwnd, byte vk, int ms)
    {
        SetForegroundWindow(hwnd);
        System.Threading.Thread.Sleep(40);
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(ms);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        System.Threading.Thread.Sleep(60);
    }
}
"@

function Capture-Screen([string]$name) {
    $path = Join-Path $ScreenshotDir $name
    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose()
    $bmp.Dispose()
    Write-Host "[verify] Saved screenshot: $path"
}

function Read-LogSafe([string]$path) {
    if (-not (Test-Path $path)) { return "" }
    try {
        $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $sr = New-Object System.IO.StreamReader($fs)
        $text = $sr.ReadToEnd()
        $sr.Dispose()
        $fs.Dispose()
        return $text
    } catch { return "" }
}

function Wait-LogPattern([string]$path, [string]$pattern, [int]$timeoutSec = 45, [int]$minMatches = 1) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $txt = Read-LogSafe $path
        $m = [regex]::Matches($txt, $pattern)
        if ($m.Count -ge $minMatches) { return $m }
        Start-Sleep -Milliseconds 250
    }
    throw "Timed out waiting for '$pattern' (min=$minMatches) in $path"
}

function Wait-WindowHandle([System.Diagnostics.Process]$proc, [int]$timeoutSec = 30) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { return $proc.MainWindowHandle }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for MainWindowHandle for PID $($proc.Id)"
}

$procA = $null
$procB = $null

try {
    Write-Host "[verify] Launching peer-a and peer-b with ZERO --scripted-input flags..."
    $procA = Start-Process -FilePath $PeerAExe -WorkingDirectory (Split-Path $PeerAExe) `
        -ArgumentList @("--log-file", $LogA, "-windowed", "-x=960", "-y=540", "-WindowX=10", "-WindowY=60") -PassThru
    $procB = Start-Process -FilePath $PeerBExe -WorkingDirectory (Split-Path $PeerBExe) `
        -ArgumentList @("--log-file", $LogB, "-windowed", "-x=960", "-y=540", "-WindowX=980", "-WindowY=60") -PassThru

    $hwndA = Wait-WindowHandle $procA 30
    $hwndB = Wait-WindowHandle $procB 30
    Write-Host "[verify] Windows ready: Left=$hwndA Right=$hwndB"

    # 1. Wait for MainMenu button injection on both instances
    Wait-LogPattern $LogA "Injected 'Online P2P PvP' button" 45 | Out-Null
    Wait-LogPattern $LogB "Injected 'Online P2P PvP' button" 45 | Out-Null
    Start-Sleep -Seconds 2
    Capture-Screen "01-main-menu.png"

    # 2. Click "Online P2P PvP" at virtual (960, 580) on both windows
    Write-Host "[verify] Clicking 'Online P2P PvP' on both windows..."
    [Win32Ui]::ClickVirtual($hwndA, 960, 580)
    [Win32Ui]::ClickVirtual($hwndB, 960, 580)

    Wait-LogPattern $LogA "\[LOBBY\] Discovery finished:" 25 | Out-Null
    Wait-LogPattern $LogB "\[LOBBY\] Discovery finished:" 25 | Out-Null
    Start-Sleep -Milliseconds 600
    Capture-Screen "02-lobby-ready.png"

    # 3. Exchange STUN codes via real Copy/Paste buttons and Windows clipboard
    Write-Host "[verify] Copying Left's code -> pasting into Right..."
    [Win32Ui]::ClickVirtual($hwndA, 1350, 345) # Copy My Code
    Start-Sleep -Milliseconds 250
    $clipA = [System.Windows.Forms.Clipboard]::GetText()
    Write-Host "[verify] Clipboard from Left: $clipA"
    if (-not $clipA.StartsWith("PYRE-")) { throw "Expected PYRE- token in clipboard from Left, got '$clipA'" }
    [Win32Ui]::ClickVirtual($hwndB, 1350, 475) # Paste Opponent Code

    Write-Host "[verify] Copying Right's code -> pasting into Left..."
    [Win32Ui]::ClickVirtual($hwndB, 1350, 345) # Copy My Code
    Start-Sleep -Milliseconds 250
    $clipB = [System.Windows.Forms.Clipboard]::GetText()
    Write-Host "[verify] Clipboard from Right: $clipB"
    if (-not $clipB.StartsWith("PYRE-")) { throw "Expected PYRE- token in clipboard from Right, got '$clipB'" }
    [Win32Ui]::ClickVirtual($hwndA, 1350, 475) # Paste Opponent Code

    Wait-LogPattern $LogA "\[LOBBY\] Validated opponent invite token" 10 | Out-Null
    Wait-LogPattern $LogB "\[LOBBY\] Validated opponent invite token" 10 | Out-Null
    Start-Sleep -Milliseconds 400
    Capture-Screen "03-lobby-pasted.png"

    # 4. Click Connect on both
    Write-Host "[verify] Clicking Connect on both peers..."
    [Win32Ui]::ClickVirtual($hwndA, 692, 881)
    [Win32Ui]::ClickVirtual($hwndB, 692, 881)

    Wait-LogPattern $LogA "\[LOBBY_HANDOFF\] Opened native LocalMPScreen" 30 | Out-Null
    Wait-LogPattern $LogB "\[LOBBY_HANDOFF\] Opened native LocalMPScreen" 30 | Out-Null
    Start-Sleep -Seconds 2
    Capture-Screen "04-localmp-screen.png"

    # Determine which window is Peer-A (P1) and Peer-B (P2)
    $txtA = Read-LogSafe $LogA
    $leftIsP1 = $txtA -match "Opened native LocalMPScreen on Peer-A"
    $p1Hwnd = if ($leftIsP1) { $hwndA } else { $hwndB }
    $p2Hwnd = if ($leftIsP1) { $hwndB } else { $hwndA }
    $p1Log  = if ($leftIsP1) { $LogA } else { $LogB }
    $p2Log  = if ($leftIsP1) { $LogB } else { $LogA }
    Write-Host "[verify] Resolved roles: P1=$(if ($leftIsP1) {'Left'} else {'Right'}), P2=$(if ($leftIsP1) {'Right'} else {'Left'})"

    # 5. Click Confirm on LocalMPScreen as P1 (virtual 960, 936)
    Write-Host "[verify] Clicking Confirm on LocalMPScreen as P1..."
    [Win32Ui]::ClickVirtual($p1Hwnd, 960, 936)

    Wait-LogPattern $LogA "Lockstep simulation activated at World\.start\(\) \(Map=MatchSiteA, IsMatchActive=True\)" 45 | Out-Null
    Wait-LogPattern $LogB "Lockstep simulation activated at World\.start\(\) \(Map=MatchSiteA, IsMatchActive=True\)" 45 | Out-Null
    Write-Host "[verify] Both peers loaded MatchSiteA and passed World.BeginWorld barrier!"

    # Wait for short intro + RosterScreen draft to open
    Start-Sleep -Seconds 12
    Capture-Screen "05-draft-screen.png"

    # 6. Draft 3 Exiles per team alternating P1 -> P2 -> P1 -> P2 -> P1 -> P2
    # In 21-character LocalMP Versus, RosterScreen shifts ConfirmButton up by -80px -> (526, 742)
    Write-Host "[verify] Drafting Exiles on RosterScreen (P1 & P2 alternating clicks on CHOOSE at 526, 742)..."
    for ($pick = 1; $pick -le 6; $pick++) {
        $pickerHwnd = if (($pick % 2) -eq 1) { $p1Hwnd } else { $p2Hwnd }
        [Win32Ui]::ClickVirtual($pickerHwnd, 526, 742)
        Start-Sleep -Milliseconds 2200
    }

    # Wait for post-draft Rite kickoff countdown & play live movement + actions on both peers
    Start-Sleep -Seconds 6
    Write-Host "[verify] Playing live Rite match inputs on both peers..."
    [Win32Ui]::HoldKey($p1Hwnd, 0x44, 700) # D (move right)
    [Win32Ui]::HoldKey($p2Hwnd, 0x41, 700) # A (move left)
    [Win32Ui]::HoldKey($p1Hwnd, 0x20, 220) # Space (jump)
    [Win32Ui]::HoldKey($p2Hwnd, 0x4A, 250) # J (cast)
    [Win32Ui]::HoldKey($p1Hwnd, 0x57, 500) # W (move up)
    [Win32Ui]::HoldKey($p2Hwnd, 0x53, 500) # S (move down)
    Start-Sleep -Seconds 2
    Capture-Screen "06-live-match-hud.png"

    # Compare online hash CSVs!
    $csvFiles = Get-ChildItem $LogDir -Filter "online-hashes-peer-*.csv" | Sort-Object Name
    Write-Host "[verify] Found $($csvFiles.Count) online hash CSV files."
    if ($csvFiles.Count -lt 2) { throw "Expected 2 online hash CSVs in $LogDir" }

    $rowsA = Import-Csv $csvFiles[0].FullName
    $rowsB = Import-Csv $csvFiles[1].FullName
    $commonCount = [Math]::Min($rowsA.Count, $rowsB.Count)
    Write-Host "[verify] Comparing $commonCount shared per-30-tick hash checkpoints..."
    if ($commonCount -lt 5) { throw "Too few checkpoints recorded ($commonCount)" }

    $mismatches = 0
    for ($i = 0; $i -lt $commonCount; $i++) {
        if ($rowsA[$i].StateHash -ne $rowsB[$i].StateHash) {
            $mismatches++
            Write-Host "[DESYNC] Tick=$($rowsA[$i].Tick) A=$($rowsA[$i].StateHash) B=$($rowsB[$i].StateHash)" -ForegroundColor Red
        }
    }
    if ($mismatches -gt 0) {
        throw "Detected $mismatches hash mismatch(es) during live Phase 3 match!"
    }
    Write-Host "[verify] LIVE MATCH ZERO DESYNCS across $commonCount checkpoints (up to Tick $($rowsA[$commonCount-1].Tick), FinalHash=$($rowsA[$commonCount-1].StateHash))!"

    # 7. Test Peer Disconnect banner + Return to Main Menu + Second Lobby session without restarting!
    Write-Host "[verify] Killing Right window to trigger 5s Peer Disconnected banner on Left..."
    if ($procB -and -not $procB.HasExited) { $procB.Kill(); $procB.WaitForExit(3000) | Out-Null }

    Wait-LogPattern $LogA "\[DISCONNECT\] Peer timed out" 15 | Out-Null
    Start-Sleep -Milliseconds 800
    Capture-Screen "07-peer-disconnected.png"

    Write-Host "[verify] Clicking [Return to Main Menu] on Left..."
    [Win32Ui]::ClickVirtual($hwndA, 960, 601)

    Wait-LogPattern $LogA "Injected 'Online P2P PvP' button" 30 2 | Out-Null
    Start-Sleep -Seconds 2

    Write-Host "[verify] Opening a SECOND lobby session on Left without restarting the game..."
    [Win32Ui]::ClickVirtual($hwndA, 960, 580)
    Wait-LogPattern $LogA "\[LOBBY\] Discovery finished:" 25 2 | Out-Null
    Start-Sleep -Milliseconds 600
    Capture-Screen "08-second-lobby-session.png"

    Write-Host "[PASS] Phase 3 end-to-end UI verification succeeded cleanly!"
}
finally {
    if ($procA -and -not $procA.HasExited) { try { $procA.Kill() } catch {} }
    if ($procB -and -not $procB.HasExited) { try { $procB.Kill() } catch {} }
}
