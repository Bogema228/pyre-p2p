using System;
using GSGE;
using GSGE.Code.GUI;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using PyreP2P.Mod.Lockstep;

namespace PyreP2P.Mod.UI
{
    /// <summary>
    /// Renders the in-match P2P HUD (RTT | Delay | SYNC OK, toggleable with F3),
    /// red DESYNC alert banner, and the Peer Disconnected modal with safe return to Main Menu.
    /// Also detects clean exits from LocalMPScreen or PauseScreen to guarantee UDP socket teardown.
    /// </summary>
    public sealed class MatchHudOverlay
    {
        public static readonly MatchHudOverlay Instance = new MatchHudOverlay();

        private static readonly RectangleF HudPillRect = new RectangleF(1340, 16, 564, 42);
        private static readonly RectangleF DesyncBannerRect = new RectangleF(460, 72, 1000, 62);
        private static readonly RectangleF DisconnectModalRect = new RectangleF(560, 340, 800, 340);
        private static readonly RectangleF ReturnMenuBtnRect = new RectangleF(735, 565, 450, 72);

        private bool _hudVisible = true;
        private bool _prevF3Down;
        private bool _prevLeftDown;
        private bool _prevEnterDown;
        private bool _prevEscDown;
        private Vector2 _mouseVirtual;
        private bool _sawLocalMpScreenOpen;

        public bool HudVisible => _hudVisible;

        public bool IsModalOpen
        {
            get
            {
                LockstepSession s = LockstepSession.Instance;
                return s != null && s.IsPeerDisconnected;
            }
        }

        private MatchHudOverlay()
        {
        }

        public void NotifyOnlineVersusEntered()
        {
            _sawLocalMpScreenOpen = false;
            _prevLeftDown = true;
        }

        public void Update()
        {
            KeyboardState kb = Keyboard.GetState();
            MouseState ms = Mouse.State;

            bool f3Down = kb.IsKeyDown(Keys.F3);
            if (f3Down && !_prevF3Down)
            {
                _hudVisible = !_hudVisible;
                PeerLogger.Info($"[HUD] F3 toggled P2P HUD visibility -> {_hudVisible}");
            }
            _prevF3Down = f3Down;

            _mouseVirtual = Resolution.ScreenToVirtualCoordinates(ms.X, ms.Y);
            bool leftDown = ms.LeftButton == ButtonState.Pressed;
            bool leftClicked = leftDown && !_prevLeftDown;
            _prevLeftDown = leftDown;

            bool enterDown = kb.IsKeyDown(Keys.Enter);
            bool enterPressed = enterDown && !_prevEnterDown;
            _prevEnterDown = enterDown;

            bool escDown = kb.IsKeyDown(Keys.Escape);
            bool escPressed = escDown && !_prevEscDown;
            _prevEscDown = escDown;

            LockstepSession session = LockstepSession.Instance;
            if (session == null)
            {
                _sawLocalMpScreenOpen = false;
                return;
            }

            // Detect peer disconnect timeout when not stalled inside TryBeginTick
            session.CheckDisconnectTimeout();

            // Handle Disconnect Modal button / Enter / Escape
            if (session.IsPeerDisconnected)
            {
                if ((leftClicked && OverlayRenderer.Contains(ReturnMenuBtnRect, _mouseVirtual)) ||
                    enterPressed || escPressed)
                {
                    ReturnToMainMenuSafely();
                }
                return;
            }

            // Detect clean exit back to Main Menu so UDP socket is ALWAYS torn down cleanly
            if (session.IsOnlineLobbySession)
            {
                ScreenManager sm = App.GetScreenManager();
                if (sm != null)
                {
                    bool hasLocalMp = sm.HasScreen(typeof(LocalMPScreen));
                    bool hasLoading = sm.HasScreen(typeof(LoadScreen));
                    if (hasLocalMp)
                    {
                        _sawLocalMpScreenOpen = true;
                    }
                    else if (_sawLocalMpScreenOpen && !session.IsMatchActive && !session.IsLoadingMap && !hasLoading && !ConfigOptions.LocalMPReady && !World.IsBeginRequested)
                    {
                        // User cancelled out of LocalMPScreen back to Main Menu
                        PeerLogger.Info("[HUD] LocalMPScreen closed without confirming — tearing down online session cleanly.");
                        _sawLocalMpScreenOpen = false;
                        LockstepSession.TeardownCurrent(sendDisconnect: true);
                        ConfigOptions.LocalMP = false;
                        return;
                    }

                    // If we were in a Rite match and returned to Campaign boot menu via Pause -> Exit Versus
                    if (session.IsMatchActive && !session.IsLoadingMap && !hasLoading && !World.IsBeginRequested)
                    {
                        string currentMap = World.getMap()?.getName();
                        if (string.Equals(currentMap, "Campaign", StringComparison.OrdinalIgnoreCase))
                        {
                            PeerLogger.Info("[HUD] Returned to Main Menu (Campaign backdrop) — tearing down online session cleanly.");
                            _sawLocalMpScreenOpen = false;
                            LockstepSession.TeardownCurrent(sendDisconnect: true);
                        }
                    }
                }
            }
        }

        public void ReturnToMainMenuSafely()
        {
            PeerLogger.Info("[HUD] Returning safely to Main Menu from disconnected/ended online session...");
            _sawLocalMpScreenOpen = false;
            LockstepSession.TeardownCurrent(sendDisconnect: true);

            try
            {
                ConfigOptions.LocalMP = false;
                ConfigOptions.LocalMPReady = false;
                ConfigOptions.CampaignReady = false;

                ScreenManager sm = App.GetScreenManager();
                string currentMap = World.getMap()?.getName();

                if (!string.Equals(currentMap, "Campaign", StringComparison.OrdinalIgnoreCase))
                {
                    sm?.removeAllNonGameplayScreens(keepUI: true, immediately: true, keepTop: false);
                    World.RequestBegin(Map.getFullName("Campaign"), World.BeginRequest.NORMAL, resetApp: true);
                }
                else if (sm != null)
                {
                    // Already on Campaign boot menu backdrop; just close LocalMPScreen / overlays to reveal Main Menu
                    GameScreen localMp = sm.GetScreen(typeof(LocalMPScreen));
                    if (localMp != null)
                    {
                        localMp.ExitScreen();
                    }

                    if (!sm.HasScreen(typeof(PauseScreen)))
                    {
                        sm.AddScreen("PauseScreen", "MainMenuScreen");
                    }
                }
            }
            catch (Exception ex)
            {
                PeerLogger.Error("[HUD] Error returning to Main Menu: " + ex);
            }
        }

        public void Draw(SpriteBatch sb)
        {
            LockstepSession session = LockstepSession.Instance;
            if (session == null || sb == null)
            {
                return;
            }

            // Show HUD during online lobby sessions (and optionally scripted tests if desired; show whenever session is active)
            if (!session.IsOnlineLobbySession && !session.DesyncDetected && !session.IsPeerDisconnected)
            {
                return;
            }

            DrawManager.Begin(sb);

            // 1. Subtle top-corner HUD (toggleable with F3)
            if (_hudVisible && !session.IsPeerDisconnected)
            {
                string role = session.Config.IsPeerA ? "P1" : "P2";
                string rttStr = $"{Math.Round(session.RttMs):F0} ms";
                string statusStr;
                Color statusColor;

                if (session.DesyncDetected)
                {
                    statusStr = $"DESYNC @ T{session.DesyncTick}";
                    statusColor = OverlayRenderer.TextRed;
                }
                else if (session.IsMatchActive)
                {
                    statusStr = "SYNC OK";
                    statusColor = OverlayRenderer.TextGreen;
                }
                else
                {
                    statusStr = "SYNC OK (SETUP)";
                    statusColor = OverlayRenderer.TextAmber;
                }

                string hudText = $"{role} | RTT {rttStr} | Delay {session.DelayFrames}f | {statusStr}";
                OverlayRenderer.DrawPanel(
                    sb,
                    HudPillRect,
                    new Color(12, 16, 24, 195),
                    session.DesyncDetected ? OverlayRenderer.TextRed : OverlayRenderer.SubtleBorder,
                    1.5f);

                OverlayRenderer.DrawText(
                    sb,
                    hudText,
                    new Vector2(HudPillRect.X + HudPillRect.Width * 0.5f, HudPillRect.Y + HudPillRect.Height * 0.5f),
                    statusColor,
                    Fonts.Debug,
                    0.88f,
                    Justification.CENTER);
            }

            // 2. Red DESYNC alert banner (always visible if desync occurs)
            if (session.DesyncDetected && !session.IsPeerDisconnected)
            {
                OverlayRenderer.DrawPanel(
                    sb,
                    DesyncBannerRect,
                    new Color(120, 18, 22, 235),
                    OverlayRenderer.TextRed,
                    2.5f);

                OverlayRenderer.DrawText(
                    sb,
                    $"DESYNC DETECTED AT TICK {session.DesyncTick}  (Local {session.DesyncLocalHash:X8} != Remote {session.DesyncRemoteHash:X8})",
                    new Vector2(DesyncBannerRect.X + DesyncBannerRect.Width * 0.5f, DesyncBannerRect.Y + 22),
                    Color.White,
                    Fonts.Menu,
                    0.82f,
                    Justification.CENTER);

                OverlayRenderer.DrawText(
                    sb,
                    "Debug logs automatically dumped to disk.",
                    new Vector2(DesyncBannerRect.X + DesyncBannerRect.Width * 0.5f, DesyncBannerRect.Y + 46),
                    new Color(255, 210, 210, 255),
                    Fonts.Debug,
                    0.92f,
                    Justification.CENTER);
            }

            // 3. Peer Disconnected modal banner
            if (session.IsPeerDisconnected)
            {
                DrawManager.DrawRectangle(sb, new RectangleF(0, 0, 1920, 1080), new Color(6, 8, 14, 185));
                OverlayRenderer.DrawPanel(sb, DisconnectModalRect, OverlayRenderer.PanelBg, OverlayRenderer.TextRed, 3f);

                OverlayRenderer.DrawText(
                    sb,
                    "PEER DISCONNECTED",
                    new Vector2(960, 405),
                    OverlayRenderer.TextRed,
                    Fonts.UiText,
                    1.05f,
                    Justification.CENTER);

                OverlayRenderer.DrawText(
                    sb,
                    string.IsNullOrEmpty(session.DisconnectReason) ? "Connection to opponent was lost." : session.DisconnectReason,
                    new Vector2(960, 470),
                    OverlayRenderer.TextPrimary,
                    Fonts.Menu,
                    0.88f,
                    Justification.CENTER);

                OverlayRenderer.DrawText(
                    sb,
                    "The UDP session will be closed so you can start a new match cleanly.",
                    new Vector2(960, 515),
                    OverlayRenderer.TextMuted,
                    Fonts.Debug,
                    0.82f,
                    Justification.CENTER);

                OverlayRenderer.DrawButton(
                    sb,
                    ReturnMenuBtnRect,
                    "Return to Main Menu",
                    OverlayRenderer.Contains(ReturnMenuBtnRect, _mouseVirtual),
                    enabled: true,
                    accent: true,
                    fontScale: 0.92f);
            }

            DrawManager.End();
        }
    }
}
