using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GSGE;
using GSGE.Code.GUI.Input;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using PyreP2P.Mod.Determinism;
using PyreP2P.Mod.Lockstep;
using PyreP2P.Mod.Net;

namespace PyreP2P.Mod.UI
{
    public enum LobbyPhase
    {
        Closed,
        DiscoveringNat,
        Ready,
        Punching,
        Handshaking,
        ConnectedHandoff,
        Failed
    }

    /// <summary>
    /// Pure-C# in-game P2P Lobby overlay rendered over the Main Menu via MonoGame DrawManager.
    /// Handles background STUN discovery + 15s NAT keepalive, clipboard Base32 invite token copy/paste,
    /// Auto (2-8f) or fixed (1-10f) delay selection, Direct IP:Port VPN fallback, hole-punching,
    /// RTT ping measurement, handshake sync, and handoff into Pyre's native LocalMPScreen.
    /// </summary>
    public sealed class LobbyOverlay
    {
        public static readonly LobbyOverlay Instance = new LobbyOverlay();

        // 1920x1080 virtual layout rects
        private static readonly RectangleF PanelRect = new RectangleF(390, 100, 1140, 880);
        private static readonly RectangleF TabStunRect = new RectangleF(440, 205, 505, 52);
        private static readonly RectangleF TabDirectRect = new RectangleF(975, 205, 505, 52);

        private static readonly RectangleF MyCodeBoxRect = new RectangleF(440, 315, 760, 60);
        private static readonly RectangleF CopyMyCodeBtnRect = new RectangleF(1220, 315, 260, 60);

        private static readonly RectangleF RemoteCodeBoxRect = new RectangleF(440, 445, 760, 60);
        private static readonly RectangleF PasteRemoteBtnRect = new RectangleF(1220, 445, 260, 60);

        private static readonly RectangleF DirectRoleHostRect = new RectangleF(440, 565, 230, 48);
        private static readonly RectangleF DirectRoleJoinRect = new RectangleF(690, 565, 230, 48);
        private static readonly RectangleF DirectCycleIpRect = new RectangleF(950, 565, 310, 48);

        private static readonly RectangleF DelayDecBtnRect = new RectangleF(440, 645, 70, 54);
        private static readonly RectangleF DelayValBoxRect = new RectangleF(525, 645, 360, 54);
        private static readonly RectangleF DelayIncBtnRect = new RectangleF(900, 645, 70, 54);

        private static readonly RectangleF StatusBoxRect = new RectangleF(440, 735, 1040, 74);

        private static readonly RectangleF ConnectBtnRect = new RectangleF(440, 845, 505, 72);
        private static readonly RectangleF CancelBtnRect = new RectangleF(975, 845, 505, 72);

        private static readonly Action<double> SetScreenElapsedTime =
            AccessTools.MethodDelegate<Action<double>>(AccessTools.PropertySetter(typeof(ScreenManager), nameof(ScreenManager.ElapsedTime)));

        private static readonly Action<int> SetScreenFrame =
            AccessTools.MethodDelegate<Action<int>>(AccessTools.PropertySetter(typeof(ScreenManager), nameof(ScreenManager.Frame)));

        private readonly object _sync = new object();
        private readonly byte[] _netSendBuf = new byte[PacketCodec.MaxPacketSize];
        private readonly byte[] _netRecvBuf = new byte[PacketCodec.MaxPacketSize];

        private ScreenManager _screenManager;
        private StunUdpTransport _transport;
        private int _sessionGeneration;

        private LobbyPhase _phase = LobbyPhase.Closed;
        private bool _directMode;
        private bool _directIsHost = true;
        private int _delaySelection = 0; // 0 = Auto, 1..10 = fixed frames

        private string _localCode = string.Empty;
        private string _localDirectEndpoint = string.Empty;
        private string _localDirectLabel = "LAN";
        private List<DirectEndpointOption> _directOptions = new List<DirectEndpointOption>();
        private int _directOptionIndex;
        private IPAddress _localLanIp;
        private string _stunSummary = "Discovering NAT...";
        private string _copyFeedback = string.Empty;
        private long _copyFeedbackExpiryMs;

        private string _remoteInput = string.Empty;
        private bool _remoteInputValid;
        private bool _remoteFieldFocused = true;
        private string _remoteValidationText = "Type, press Ctrl+V, or click [Paste Opponent Code]";
        private Color _remoteValidationColor = OverlayRenderer.TextMuted;

        // Keyboard typing & backspace repeat state
        private KeyboardState _prevKb;
        private long _backspaceHoldStartMs;
        private long _backspaceLastRepeatMs;

        private string _statusText = string.Empty;
        private Color _statusColor = OverlayRenderer.TextPrimary;
        private Stopwatch _punchStopwatch;

        // Handshake state (after PunchState.Connected)
        private bool _resolvedIsPeerA;
        private int _agreedSeed;
        private int _agreedDelay;
        private double _measuredRttMs;
        private bool _hasRtt;
        private int _rttSamples;
        private uint _pingSeq;
        private long _lastPingMs;
        private long _lastHandshakeSendMs;
        private bool _remoteHandshakeReady;
        private bool _handshakeDone;
        private Stopwatch _handshakeStopwatch;
        private Stopwatch _handoffDelayStopwatch;
        private bool _pendingHandoff;

        // Edge detection
        private bool _prevLeftDown;
        private bool _prevEscDown;
        private Vector2 _mouseVirtual;
        private readonly Stopwatch _uiClock = Stopwatch.StartNew();

        public bool IsOpen => _phase != LobbyPhase.Closed;
        public LobbyPhase Phase => _phase;
        public string LocalCode => _localCode;

        private LobbyOverlay()
        {
        }

        public void Open(ScreenManager screenManager)
        {
            lock (_sync)
            {
                // Tear down any lingering session or previous lobby socket cleanly
                LockstepSession.TeardownCurrent(sendDisconnect: true);
                TeardownTransportLocked();

                _screenManager = screenManager ?? App.GetScreenManager();
                _sessionGeneration++;
                int gen = _sessionGeneration;

                _phase = LobbyPhase.DiscoveringNat;
                _directMode = false;
                _directIsHost = true;
                _delaySelection = 0; // Auto

                _localCode = string.Empty;
                _localDirectEndpoint = string.Empty;
                _localDirectLabel = "LAN";
                _directOptions = new List<DirectEndpointOption>();
                _directOptionIndex = 0;
                _localLanIp = null;
                _stunSummary = "Discovering NAT via STUN...";
                _copyFeedback = string.Empty;
                _remoteInput = string.Empty;
                _remoteInputValid = false;
                _remoteFieldFocused = true;
                _remoteValidationText = "Type, press Ctrl+V, or click [Paste Opponent Code]";
                _remoteValidationColor = OverlayRenderer.TextMuted;
                _prevKb = Keyboard.GetState();
                _backspaceHoldStartMs = 0;
                _backspaceLastRepeatMs = 0;

                _statusText = "Discovering NAT...";
                _statusColor = OverlayRenderer.TextAmber;
                _punchStopwatch = null;
                _handshakeStopwatch = null;
                _handoffDelayStopwatch = null;
                _pendingHandoff = false;

                // Prime mouse/key edge state so the click that opened us doesn't immediately click a lobby button
                _prevLeftDown = true;
                _prevEscDown = Keyboard.GetState().IsKeyDown(Keys.Escape);

                PeerLogger.Info($"[LOBBY] Opened Online P2P PvP Lobby (Gen={gen}). Starting background STUN discovery...");

                StunServerEndpoint[] servers = ModEntry.ParseCustomStunServer(ModEntry.Config?.StunServer);
                int requestedPort = ModEntry.Config != null ? ModEntry.Config.LocalPort : 0;

                var transport = new StunUdpTransport(
                    localPort: requestedPort,
                    stunServers: servers,
                    explicitIsPeerA: null,
                    isHostHint: false,
                    enableConsolePrompt: false);

                _transport = transport;

                Task.Run(() => RunBackgroundStunDiscovery(transport, gen));
            }
        }

        public void CloseAndTeardown()
        {
            lock (_sync)
            {
                if (_phase == LobbyPhase.Closed)
                {
                    return;
                }

                PeerLogger.Info($"[LOBBY] Closing lobby and tearing down UDP socket (Phase={_phase}).");
                _sessionGeneration++;
                TeardownTransportLocked();
                _phase = LobbyPhase.Closed;
                _pendingHandoff = false;
            }
        }

        private void RunBackgroundStunDiscovery(StunUdpTransport transport, int gen)
        {
            try
            {
                transport.Start();

                StunClient.DetectLocalAddresses(out IPAddress lanV4, out _);
                string lanStr = lanV4 != null ? $"{lanV4}:{transport.BoundLocalPort}" : $"127.0.0.1:{transport.BoundLocalPort}";
                List<DirectEndpointOption> directOpts = StunClient.BuildDirectEndpointOptions(
                    transport.BoundLocalPort,
                    transport.StunResult?.PublicEndPoint);

                lock (_sync)
                {
                    if (gen != _sessionGeneration || _phase == LobbyPhase.Closed || _transport != transport)
                    {
                        try { transport.Dispose(); } catch { }
                        return;
                    }

                    _localCode = transport.LocalToken ?? string.Empty;
                    _localLanIp = lanV4;
                    _directOptions = directOpts;
                    _directOptionIndex = 0;
                    _localDirectEndpoint = directOpts.Count > 0 ? directOpts[0].EndpointText : lanStr;
                    _localDirectLabel = directOpts.Count > 0 ? directOpts[0].Label : "LAN";

                    StunDiscoveryResult stun = transport.StunResult;
                    if (stun != null && stun.Success)
                    {
                        string natLabel = stun.NatType == NatMappingType.Symmetric
                            ? "NAT: Symmetric/CGNAT (VPN recommended)"
                            : (stun.NatType == NatMappingType.EndpointIndependent ? "NAT: Cone (P2P-ready)" : "NAT: Checked");
                        _stunSummary = $"STUN OK ({stun.ElapsedMs} ms) | {natLabel} | Public {stun.PublicEndPoint}";

                        if (stun.NatType == NatMappingType.Symmetric)
                        {
                            _statusText = "Symmetric NAT/CGNAT detected — try Connect, or use Tailscale/Radmin/ZeroTier in Direct IP:Port";
                            _statusColor = OverlayRenderer.TextAmber;
                        }
                        else
                        {
                            _statusText = "Ready — share your code and paste your opponent's code";
                            _statusColor = OverlayRenderer.TextGreen;
                        }
                    }
                    else
                    {
                        string err = stun != null ? stun.Error : "no response";
                        _stunSummary = $"STUN unavailable ({err}) | LAN {lanStr} (LAN / Direct IP:Port still available)";
                        _statusText = "STUN unavailable — LAN code ready, or switch to Direct IP:Port";
                        _statusColor = OverlayRenderer.TextAmber;
                    }

                    _phase = LobbyPhase.Ready;
                    PeerLogger.Info($"[LOBBY] Discovery finished: {_stunSummary} | DirectDefault={_localDirectLabel}:{_localDirectEndpoint} | LocalToken={_localCode}");
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (gen != _sessionGeneration || _phase == LobbyPhase.Closed)
                    {
                        try { transport.Dispose(); } catch { }
                        return;
                    }

                    _phase = LobbyPhase.Failed;
                    _stunSummary = "Socket/STUN initialization failed";
                    _statusText = "Error: " + ex.Message;
                    _statusColor = OverlayRenderer.TextRed;
                    PeerLogger.Error("[LOBBY] STUN discovery failed: " + ex);
                }
            }
        }

        public void Update()
        {
            if (!IsOpen)
            {
                return;
            }

            // Read live mouse + Escape on main thread
            MouseState ms = Mouse.State;
            KeyboardState kb = Keyboard.GetState();

            _mouseVirtual = Resolution.ScreenToVirtualCoordinates(ms.X, ms.Y);
            bool leftDown = ms.LeftButton == ButtonState.Pressed;
            bool leftClicked = leftDown && !_prevLeftDown;
            _prevLeftDown = leftDown;

            bool escDown = kb.IsKeyDown(Keys.Escape);
            bool escPressed = escDown && !_prevEscDown;
            _prevEscDown = escDown;

            if (escPressed)
            {
                CloseAndTeardown();
                return;
            }

            bool doHandoff = false;
            StunUdpTransport handoffTransport = null;
            bool handoffIsPeerA = false;
            int handoffSeed = 0;
            int handoffDelay = 3;
            double handoffRtt = 0;
            ScreenManager handoffScreenManager = null;

            lock (_sync)
            {
                if (_phase == LobbyPhase.Closed)
                {
                    return;
                }

                // Handle button clicks
                if (leftClicked)
                {
                    HandleClickLocked(_mouseVirtual);
                    if (_phase == LobbyPhase.Closed)
                    {
                        _prevKb = kb;
                        return;
                    }
                }

                // Handle live keyboard editing in the Opponent Code / IP:Port field
                HandleKeyboardInputLocked(kb);
                _prevKb = kb;

                // Clear expired copy feedback toast
                if (!string.IsNullOrEmpty(_copyFeedback) && _uiClock.ElapsedMilliseconds >= _copyFeedbackExpiryMs)
                {
                    _copyFeedback = string.Empty;
                }

                // Pump STUN keepalive & hole-punching
                if (_transport != null && _phase == LobbyPhase.Ready)
                {
                    _transport.FlushPendingSends();
                }
                else if (_transport != null && _phase == LobbyPhase.Punching)
                {
                    _transport.FlushPendingSends();
                    int elapsedSec = _punchStopwatch != null ? (int)(_punchStopwatch.ElapsedMilliseconds / 1000L) : 0;

                    if (_transport.State == PunchState.Connected)
                    {
                        BeginLobbyHandshakeLocked();
                    }
                    else if (_transport.State == PunchState.TimedOut || elapsedSec >= 60)
                    {
                        _phase = LobbyPhase.Failed;
                        string diagHint = _transport.RawPacketsReceived == 0
                            ? "0 UDP replies received (Symmetric NAT/CGNAT or Windows Firewall) — use VPN in Direct IP:Port"
                            : "Hole-punch timed out (60s) — retry or use Direct IP:Port (ZeroTier/Tailscale/Radmin)";
                        _statusText = diagHint;
                        _statusColor = OverlayRenderer.TextRed;
                        PeerLogger.Error(
                            $"[LOBBY] Hole-punch timed out after 60s. [STUN_DIAG] PunchesSent={_transport.PunchesSent}, RawRecv={_transport.RawPacketsReceived}, ValidPunches={_transport.ValidPunchesReceived}, ForeignDropped={_transport.ForeignPacketsDropped}, Keepalives={_transport.KeepalivesSent}, NatType={_transport.StunResult?.NatType}, LastSockErr={_transport.LastSocketError ?? "none"}");
                    }
                    else
                    {
                        _statusText = $"Punching hole ({elapsedSec}s)... ({_transport.PunchesSent} probes sent)";
                        _statusColor = OverlayRenderer.TextAmber;
                    }
                }
                else if (_transport != null && _phase == LobbyPhase.Handshaking)
                {
                    PumpLobbyHandshakeLocked();
                }
                else if (_phase == LobbyPhase.ConnectedHandoff && _pendingHandoff)
                {
                    // Send a couple more HelloAcks during brief 150ms display so peer is guaranteed to advance too
                    if (_transport != null)
                    {
                        SendLobbyHandshakePacketLocked(PacketType.HelloAck);
                        _transport.FlushPendingSends();
                    }

                    if (_handoffDelayStopwatch != null && _handoffDelayStopwatch.ElapsedMilliseconds >= 150)
                    {
                        doHandoff = true;
                        handoffTransport = _transport;
                        _transport = null; // Transfer ownership to LockstepSession!
                        handoffIsPeerA = _resolvedIsPeerA;
                        handoffSeed = _agreedSeed;
                        handoffDelay = _agreedDelay;
                        handoffRtt = _measuredRttMs;
                        handoffScreenManager = _screenManager ?? App.GetScreenManager();
                        _pendingHandoff = false;
                        _phase = LobbyPhase.Closed;
                    }
                }
            }

            if (doHandoff && handoffTransport != null)
            {
                CompleteHandoffToVersus(
                    handoffScreenManager,
                    handoffTransport,
                    handoffIsPeerA,
                    handoffSeed,
                    handoffDelay,
                    handoffRtt);
            }
        }

        private void HandleClickLocked(Vector2 pt)
        {
            // Cancel / Back is always active
            if (OverlayRenderer.Contains(CancelBtnRect, pt))
            {
                PeerLogger.Info("[LOBBY] Cancel / Back clicked.");
                _sessionGeneration++;
                TeardownTransportLocked();
                _phase = LobbyPhase.Closed;
                return;
            }

            bool isBusy = _phase == LobbyPhase.Punching || _phase == LobbyPhase.Handshaking || _phase == LobbyPhase.ConnectedHandoff;

            // Mode toggle tabs
            if (!isBusy && OverlayRenderer.Contains(TabStunRect, pt) && _directMode)
            {
                _directMode = false;
                _remoteInput = string.Empty;
                _remoteInputValid = false;
                _remoteFieldFocused = true;
                _remoteValidationText = "Type, press Ctrl+V, or click [Paste Opponent Code]";
                _remoteValidationColor = OverlayRenderer.TextMuted;
                _prevKb = Keyboard.GetState();
                _backspaceHoldStartMs = 0;
                _backspaceLastRepeatMs = 0;
                if (_phase == LobbyPhase.Failed && !string.IsNullOrEmpty(_localCode))
                {
                    _phase = LobbyPhase.Ready;
                }
                return;
            }

            if (!isBusy && OverlayRenderer.Contains(TabDirectRect, pt) && !_directMode)
            {
                _directMode = true;
                _remoteInput = string.Empty;
                _remoteInputValid = false;
                _remoteFieldFocused = true;
                _remoteValidationText = "Type IP:Port, press Ctrl+V, or click [Paste IP:Port] (e.g. 100.x.y.z:51234)";
                _remoteValidationColor = OverlayRenderer.TextMuted;
                if (_phase == LobbyPhase.Failed && _transport != null)
                {
                    _phase = LobbyPhase.Ready;
                }
                return;
            }

            // Copy My Code / My IP:Port
            if (OverlayRenderer.Contains(CopyMyCodeBtnRect, pt))
            {
                string toCopy = _directMode ? _localDirectEndpoint : _localCode;
                if (!string.IsNullOrWhiteSpace(toCopy))
                {
                    bool ok = ClipboardHelper.SetText(toCopy);
                    _copyFeedback = ok ? "Copied to clipboard!" : "Clipboard busy — retry";
                    _copyFeedbackExpiryMs = _uiClock.ElapsedMilliseconds + 2500;
                    PeerLogger.Info($"[LOBBY] Copied local {(_directMode ? "endpoint" : "token")} to clipboard (ok={ok}): {toCopy}");
                }
                return;
            }

            if (isBusy)
            {
                _remoteFieldFocused = false;
                return;
            }

            // Click inside Opponent Code / IP:Port box focuses it for direct typing
            if (OverlayRenderer.Contains(RemoteCodeBoxRect, pt))
            {
                _remoteFieldFocused = true;
                return;
            }

            // Paste Opponent Code / IP:Port
            if (OverlayRenderer.Contains(PasteRemoteBtnRect, pt))
            {
                _remoteFieldFocused = true;
                string pasted = (ClipboardHelper.GetText() ?? string.Empty).Trim();
                ValidateRemoteInputLocked(pasted, fromPaste: true);
                return;
            }

            // Clicking elsewhere unfocuses the text field
            _remoteFieldFocused = false;

            // Direct mode Host/Join toggle & interface cycler
            if (_directMode)
            {
                if (OverlayRenderer.Contains(DirectRoleHostRect, pt))
                {
                    _directIsHost = true;
                    return;
                }
                if (OverlayRenderer.Contains(DirectRoleJoinRect, pt))
                {
                    _directIsHost = false;
                    return;
                }
                if (_directOptions != null && _directOptions.Count > 1 && OverlayRenderer.Contains(DirectCycleIpRect, pt))
                {
                    _directOptionIndex = (_directOptionIndex + 1) % _directOptions.Count;
                    _localDirectEndpoint = _directOptions[_directOptionIndex].EndpointText;
                    _localDirectLabel = _directOptions[_directOptionIndex].Label;
                    PeerLogger.Info($"[LOBBY] Switched Direct IP option -> {_localDirectLabel}: {_localDirectEndpoint}");
                    return;
                }
            }

            // Delay selector (- / +)
            if (OverlayRenderer.Contains(DelayDecBtnRect, pt))
            {
                _delaySelection = (_delaySelection <= 0) ? 10 : (_delaySelection - 1);
                return;
            }
            if (OverlayRenderer.Contains(DelayIncBtnRect, pt))
            {
                _delaySelection = (_delaySelection >= 10) ? 0 : (_delaySelection + 1);
                return;
            }

            // Connect button
            if (OverlayRenderer.Contains(ConnectBtnRect, pt) && CanConnectLocked())
            {
                BeginConnectLocked();
            }
        }

        private void HandleKeyboardInputLocked(KeyboardState kb)
        {
            bool isBusy = _phase == LobbyPhase.Punching || _phase == LobbyPhase.Handshaking || _phase == LobbyPhase.ConnectedHandoff;
            if (isBusy || !_remoteFieldFocused)
            {
                _backspaceHoldStartMs = 0;
                return;
            }

            bool ctrlDown = kb.IsKeyDown(Keys.LeftControl) || kb.IsKeyDown(Keys.RightControl);
            bool shiftDown = kb.IsKeyDown(Keys.LeftShift) || kb.IsKeyDown(Keys.RightShift);
            long nowMs = _uiClock.ElapsedMilliseconds;

            // Ctrl+V: Paste from clipboard directly into focused input box
            if (ctrlDown && WasKeyJustPressed(kb, Keys.V))
            {
                string pasted = (ClipboardHelper.GetText() ?? string.Empty).Trim();
                ValidateRemoteInputLocked(pasted, fromPaste: true);
                return;
            }

            // Ctrl+C: Copy current typed text
            if (ctrlDown && WasKeyJustPressed(kb, Keys.C))
            {
                if (!string.IsNullOrEmpty(_remoteInput))
                {
                    ClipboardHelper.SetText(_remoteInput);
                }
                return;
            }

            // Delete or Ctrl+Backspace clears the entire field
            if (WasKeyJustPressed(kb, Keys.Delete) || (ctrlDown && WasKeyJustPressed(kb, Keys.Back)))
            {
                if (!string.IsNullOrEmpty(_remoteInput))
                {
                    ValidateRemoteInputLocked(string.Empty, fromPaste: false);
                }
                _backspaceHoldStartMs = 0;
                return;
            }

            // Enter submits Connect if input is valid
            if (WasKeyJustPressed(kb, Keys.Enter))
            {
                if (CanConnectLocked())
                {
                    _remoteFieldFocused = false;
                    BeginConnectLocked();
                }
                return;
            }

            // Backspace with smooth hold-to-repeat
            if (kb.IsKeyDown(Keys.Back))
            {
                bool shouldDelete = false;
                if (!_prevKb.IsKeyDown(Keys.Back))
                {
                    shouldDelete = true;
                    _backspaceHoldStartMs = nowMs;
                    _backspaceLastRepeatMs = nowMs;
                }
                else if (_backspaceHoldStartMs > 0 &&
                         (nowMs - _backspaceHoldStartMs) >= 350 &&
                         (nowMs - _backspaceLastRepeatMs) >= 40)
                {
                    shouldDelete = true;
                    _backspaceLastRepeatMs = nowMs;
                }

                if (shouldDelete && _remoteInput.Length > 0)
                {
                    ValidateRemoteInputLocked(_remoteInput.Substring(0, _remoteInput.Length - 1), fromPaste: false);
                }
            }
            else
            {
                _backspaceHoldStartMs = 0;
            }

            if (ctrlDown)
            {
                return;
            }

            // Printable characters (A-Z, 0-9, -, ., :, [, ])
            bool modified = false;
            string updated = _remoteInput;

            foreach (Keys key in kb.GetPressedKeys())
            {
                if (_prevKb.IsKeyDown(key))
                {
                    continue;
                }

                if (updated.Length >= 96)
                {
                    break;
                }

                if (TryMapKeyToChar(key, shiftDown, _directMode, out char ch))
                {
                    updated += ch;
                    modified = true;
                }
            }

            if (modified)
            {
                ValidateRemoteInputLocked(updated, fromPaste: false);
            }
        }

        private bool WasKeyJustPressed(KeyboardState kb, Keys key)
        {
            return kb.IsKeyDown(key) && !_prevKb.IsKeyDown(key);
        }

        private static bool TryMapKeyToChar(Keys key, bool shiftDown, bool directMode, out char ch)
        {
            ch = '\0';

            if (key >= Keys.A && key <= Keys.Z)
            {
                char upper = (char)('A' + (key - Keys.A));
                ch = (!directMode || shiftDown) ? upper : char.ToLowerInvariant(upper);
                return true;
            }

            if (key >= Keys.D0 && key <= Keys.D9)
            {
                if (shiftDown)
                {
                    return false;
                }
                ch = (char)('0' + (key - Keys.D0));
                return true;
            }

            if (key >= Keys.NumPad0 && key <= Keys.NumPad9)
            {
                ch = (char)('0' + (key - Keys.NumPad0));
                return true;
            }

            switch (key)
            {
                case Keys.OemMinus:
                case Keys.Subtract:
                    ch = '-';
                    return true;
                case Keys.OemPeriod:
                case Keys.Decimal:
                    ch = '.';
                    return true;
                case Keys.OemSemicolon:
                    // Always map to ':' since ';' is never used in invite codes or IP:Port
                    ch = ':';
                    return true;
                case Keys.OemOpenBrackets:
                    ch = '[';
                    return true;
                case Keys.OemCloseBrackets:
                    ch = ']';
                    return true;
                default:
                    return false;
            }
        }

        private void ValidateRemoteInputLocked(string rawInput, bool fromPaste)
        {
            _remoteInput = rawInput ?? string.Empty;
            string trimmed = _remoteInput.Trim();

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                _remoteInputValid = false;
                if (fromPaste)
                {
                    _remoteValidationText = "Clipboard is empty";
                    _remoteValidationColor = OverlayRenderer.TextRed;
                }
                else
                {
                    _remoteValidationText = _directMode
                        ? "Type IP:Port, press Ctrl+V, or click [Paste IP:Port] (e.g. 100.x.y.z:51234)"
                        : "Type, press Ctrl+V, or click [Paste Opponent Code]";
                    _remoteValidationColor = OverlayRenderer.TextMuted;
                }
                return;
            }

            if (_directMode)
            {
                if (StunUdpTransport.TryParseDirectEndPoint(trimmed, out IPEndPoint ep))
                {
                    _remoteInputValid = true;
                    if (IsDifferentPrivateLanSubnet(ep.Address, _localLanIp))
                    {
                        _remoteValidationText = $"Ready ({ep}) — WARNING: private LAN IP on different subnet; use VPN IP over internet!";
                        _remoteValidationColor = OverlayRenderer.TextAmber;
                    }
                    else
                    {
                        _remoteValidationText = $"Ready: Direct UDP {ep}";
                        _remoteValidationColor = OverlayRenderer.TextGreen;
                    }
                    if (fromPaste)
                    {
                        PeerLogger.Info($"[LOBBY] Validated direct endpoint from clipboard: {ep}");
                    }
                }
                else
                {
                    _remoteInputValid = false;
                    _remoteValidationText = "Invalid IP:Port — expected e.g. 100.x.y.z:54321 or 26.x.y.z:54321";
                    _remoteValidationColor = OverlayRenderer.TextRed;
                }
                return;
            }

            // STUN invite code mode: accept PYRE-... Base32 token (or direct IP:Port fallback too)
            if (InviteToken.TryDecode(trimmed, out InvitePayload payload, out string err))
            {
                if (_transport != null && payload.SessionId == _transport.LocalSessionId)
                {
                    _remoteInputValid = false;
                    _remoteValidationText = "Invalid code: that is your own invite code!";
                    _remoteValidationColor = OverlayRenderer.TextRed;
                    return;
                }

                string candidatesDesc = DescribeCandidates(payload);
                _remoteInputValid = true;
                _remoteValidationText = $"Ready: {candidatesDesc}";
                _remoteValidationColor = OverlayRenderer.TextGreen;
                if (fromPaste)
                {
                    PeerLogger.Info($"[LOBBY] Validated opponent invite token from clipboard: {candidatesDesc} (RemoteSession={payload.SessionId:X8})");
                }
            }
            else if (StunUdpTransport.TryParseDirectEndPoint(trimmed, out IPEndPoint directEp))
            {
                _remoteInputValid = true;
                _remoteValidationText = $"Ready: Direct IP:Port ({directEp})";
                _remoteValidationColor = OverlayRenderer.TextGreen;
                if (fromPaste)
                {
                    PeerLogger.Info($"[LOBBY] Accepted direct IP:Port pasted in STUN mode: {directEp}");
                }
            }
            else
            {
                _remoteInputValid = false;
                _remoteValidationText = $"Invalid code ({err})";
                _remoteValidationColor = OverlayRenderer.TextRed;
            }
        }

        private static string DescribeCandidates(InvitePayload p)
        {
            bool hasPub = p.PublicIPv4 != null;
            bool hasLan = p.LanIPv4 != null;
            bool hasV6 = p.IPv6 != null;

            if (hasPub && hasLan && hasV6) return "Public + LAN + IPv6 candidates";
            if (hasPub && hasLan) return "Public + LAN candidates";
            if (hasPub && hasV6) return "Public + IPv6 candidates";
            if (hasLan && hasV6) return "LAN + IPv6 candidates";
            if (hasPub) return "Public candidate";
            if (hasLan) return "LAN candidate";
            if (hasV6) return "IPv6 candidate";
            return "No candidates";
        }

        private bool CanConnectLocked()
        {
            return (_phase == LobbyPhase.Ready || _phase == LobbyPhase.Failed) &&
                   _transport != null &&
                   _remoteInputValid &&
                   !string.IsNullOrWhiteSpace(_remoteInput);
        }

        private void BeginConnectLocked()
        {
            if (_transport == null || !_remoteInputValid)
            {
                return;
            }

            if (!_transport.TryApplyRemoteTokenOrDirect(_remoteInput))
            {
                _phase = LobbyPhase.Failed;
                _statusText = "Failed to apply opponent code / endpoint";
                _statusColor = OverlayRenderer.TextRed;
                return;
            }

            _punchStopwatch = Stopwatch.StartNew();
            _phase = LobbyPhase.Punching;
            _statusText = _directMode ? "Contacting direct endpoint..." : "Punching hole (0s)...";
            _statusColor = OverlayRenderer.TextAmber;
            PeerLogger.Info($"[LOBBY] Connect started (DirectMode={_directMode}, DelaySelection={(_delaySelection == 0 ? "Auto" : _delaySelection.ToString())}).");

            if (_transport.State == PunchState.Connected)
            {
                BeginLobbyHandshakeLocked();
            }
        }

        private void BeginLobbyHandshakeLocked()
        {
            _phase = LobbyPhase.Handshaking;
            _resolvedIsPeerA = _directMode ? _directIsHost : _transport.ResolvedIsPeerA;
            _agreedSeed = ((Environment.TickCount ^ (int)_transport.LocalSessionId) & 0x7FFFFFFF);
            if (_agreedSeed == 0) _agreedSeed = 1337;
            _agreedDelay = _delaySelection == 0 ? 3 : _delaySelection;
            _measuredRttMs = 0.0;
            _hasRtt = false;
            _rttSamples = 0;
            _pingSeq = 0;
            _lastPingMs = -1000;
            _lastHandshakeSendMs = -1000;
            _remoteHandshakeReady = false;
            _handshakeDone = false;
            _handshakeStopwatch = Stopwatch.StartNew();

            _statusText = "Hole punched! Measuring RTT & syncing handshake...";
            _statusColor = OverlayRenderer.TextAmber;

            PeerLogger.Info($"[LOBBY] Connected at UDP layer ({_transport.LockedRemoteEndPoint}, {_transport.LockedCandidateTag}). Role={(_resolvedIsPeerA ? "P1/A" : "P2/B")}. Starting RTT ping check + lobby handshake...");
        }

        private void PumpLobbyHandshakeLocked()
        {
            if (_transport == null || _handshakeStopwatch == null)
            {
                return;
            }

            long elapsedMs = _handshakeStopwatch.ElapsedMilliseconds;
            int handshakeTimeoutMs = _directMode ? 30000 : 15000;
            if (elapsedMs > handshakeTimeoutMs)
            {
                _phase = LobbyPhase.Failed;
                _statusText = _directMode
                    ? $"Direct handshake timed out ({handshakeTimeoutMs / 1000}s) — check VPN IP, port, Host/Join roles, and firewall"
                    : "Handshake timed out (15s) — opponent may have cancelled";
                _statusColor = OverlayRenderer.TextRed;
                PeerLogger.Error(
                    $"[LOBBY] Lobby handshake timed out after {handshakeTimeoutMs / 1000}s. [STUN_DIAG] Direct={_directMode}, Remote={_transport.LockedRemoteEndPoint}, RawRecv={_transport.RawPacketsReceived}, ForeignDropped={_transport.ForeignPacketsDropped}, LastSockErr={_transport.LastSocketError ?? "none"}");
                return;
            }

            // Phase A of handshake: send Ping probes every 60ms until 3 RTT samples collected (or 400ms elapsed)
            bool rttPhaseComplete = _rttSamples >= 3 || (_hasRtt && elapsedMs >= 300) || elapsedMs >= 500;
            if (!rttPhaseComplete && elapsedMs - _lastPingMs >= 60)
            {
                var ping = new PingPacket
                {
                    Type = PacketType.Ping,
                    PeerId = (byte)(_resolvedIsPeerA ? 0 : 1),
                    Sequence = ++_pingSeq,
                    TimestampTicks = Stopwatch.GetTimestamp()
                };
                int pn = PacketCodec.WritePing(_netSendBuf, in ping);
                _transport.Send(_netSendBuf, pn);
                _lastPingMs = elapsedMs;
            }

            // Once RTT phase completes, compute Auto delay (if Peer A) and send Hello/HelloAck every 50ms
            if (rttPhaseComplete && elapsedMs - _lastHandshakeSendMs >= 50)
            {
                if (_resolvedIsPeerA)
                {
                    _agreedDelay = _delaySelection == 0
                        ? DelayCalculator.ComputeAutoDelayFrames(_measuredRttMs)
                        : _delaySelection;
                }
                SendLobbyHandshakePacketLocked(_remoteHandshakeReady ? PacketType.HelloAck : PacketType.Hello);
                _lastHandshakeSendMs = elapsedMs;
            }

            _transport.FlushPendingSends();

            int len;
            while ((len = _transport.Receive(_netRecvBuf)) > 0)
            {
                if (!PacketCodec.TryPeekType(_netRecvBuf, len, out PacketType type))
                {
                    continue;
                }

                byte localPeerId = (byte)(_resolvedIsPeerA ? 0 : 1);

                if (type == PacketType.Ping || type == PacketType.Pong)
                {
                    if (PacketCodec.TryReadPing(_netRecvBuf, len, out PingPacket pkt) && pkt.PeerId != localPeerId)
                    {
                        if (type == PacketType.Ping)
                        {
                            var pong = new PingPacket
                            {
                                Type = PacketType.Pong,
                                PeerId = localPeerId,
                                Sequence = pkt.Sequence,
                                TimestampTicks = pkt.TimestampTicks
                            };
                            int n = PacketCodec.WritePing(_netSendBuf, in pong);
                            _transport.Send(_netSendBuf, n);
                        }
                        else
                        {
                            double sampleMs = (Stopwatch.GetTimestamp() - pkt.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
                            if (sampleMs >= 0.0 && sampleMs < 5000.0)
                            {
                                _measuredRttMs = _hasRtt ? (_measuredRttMs * 0.5 + sampleMs * 0.5) : sampleMs;
                                _hasRtt = true;
                                _rttSamples++;
                            }
                        }
                    }
                }
                else if (type == PacketType.Hello || type == PacketType.HelloAck)
                {
                    if (PacketCodec.TryReadHandshake(_netRecvBuf, len, out HandshakePacket hs) &&
                        hs.PeerId != localPeerId &&
                        hs.BarrierId == 0)
                    {
                        if (hs.ReadyFlag != 0)
                        {
                            _remoteHandshakeReady = true;
                        }

                        if (!_resolvedIsPeerA && hs.PeerId == 0)
                        {
                            _agreedSeed = hs.MatchSeed;
                            _agreedDelay = Math.Max(1, Math.Min(15, (int)hs.DelayFrames));
                            if (!_hasRtt && hs.MeasuredRttMs > 0)
                            {
                                _measuredRttMs = hs.MeasuredRttMs;
                                _hasRtt = true;
                            }
                        }

                        if (type == PacketType.Hello && rttPhaseComplete)
                        {
                            SendLobbyHandshakePacketLocked(PacketType.HelloAck);
                        }

                        if (rttPhaseComplete && _remoteHandshakeReady)
                        {
                            _handshakeDone = true;
                        }
                    }
                }
            }

            if (_handshakeDone)
            {
                for (int i = 0; i < 3; i++)
                {
                    SendLobbyHandshakePacketLocked(PacketType.HelloAck);
                }
                _transport.FlushPendingSends();

                _phase = LobbyPhase.ConnectedHandoff;
                _pendingHandoff = true;
                _handoffDelayStopwatch = Stopwatch.StartNew();
                _statusText = $"Connected — {Math.Round(_measuredRttMs):F0} ms RTT (Delay {_agreedDelay}f) — Entering Versus...";
                _statusColor = OverlayRenderer.TextGreen;
                PeerLogger.Info($"[LOBBY] Handshake complete! Role={(_resolvedIsPeerA ? "P1/A" : "P2/B")}, Seed={_agreedSeed}, Delay={_agreedDelay}f, RTT={_measuredRttMs:F1}ms");
            }
        }

        private void SendLobbyHandshakePacketLocked(PacketType type)
        {
            var hs = new HandshakePacket
            {
                Type = type,
                PeerId = (byte)(_resolvedIsPeerA ? 0 : 1),
                MatchSeed = _agreedSeed,
                DelayFrames = (byte)_agreedDelay,
                ReadyFlag = 1,
                BarrierId = 0,
                MeasuredRttMs = (ushort)Math.Max(0, Math.Min(65535, (int)Math.Round(_measuredRttMs)))
            };
            int n = PacketCodec.WriteHandshake(_netSendBuf, in hs);
            _transport.Send(_netSendBuf, n);
        }

        private static void CompleteHandoffToVersus(
            ScreenManager screenManager,
            StunUdpTransport transport,
            bool isPeerA,
            int matchSeed,
            int delayFrames,
            double rttMs)
        {
            try
            {
                // Enforce identical LocalMPScreen initial ConfigOptions on both peers regardless of local save profile
                ConfigOptions.LocalMP = true;
                ConfigOptions.LocalMPReady = false;
                ConfigOptions.LocalMPNeedSpoilerWarning = false;
                ConfigOptions.LocalMPHumanTeamA = true;
                ConfigOptions.LocalMPHumanTeamB = true;
                ConfigOptions.LocalMPTeamADraft = true;
                ConfigOptions.LocalMPTeamBDraft = true;
                ConfigOptions.LocalMPTeamAIndex = 1;
                ConfigOptions.LocalMPTeamBIndex = 2;
                ConfigOptions.LocalMPTeamAPyreHealth = 100;
                ConfigOptions.LocalMPTeamBPyreHealth = 100;
                ConfigOptions.LocalMPMap = "MatchSiteA";
                ConfigOptions.LocalMPIntroPresentation = "LocalMP_Intro_Short";
                ConfigOptions.LocalMPUseItems = false;
                ConfigOptions.LocalMPUseConstellations = false;
                ConfigOptions.LocalMPCharacterLevel = 1;
                ConfigOptions.LocalMPMouseIndex = 0;
                ConfigOptions.PlayerOneAI = false;
                ConfigOptions.PlayerTwoAI = false;
                ConfigOptions.DisableFluidWorkerThread = true;
                ConfigOptions.UseMouse = true;
                ConfigOptions.DirectControl = true;
                ConfigOptions.AllowControlHotSwap = false;

                // Synchronize menu clocks & PRNG before opening LocalMPScreen
                SetScreenElapsedTime?.Invoke(0.0);
                SetScreenFrame?.Invoke(0);
                if (ScriptManager.LuaInterface != null)
                {
                    try { ScriptManager.LuaInterface.DoString("_screenTime = 0;"); } catch { }
                }

                LockstepSession.AttachFromLobby(
                    ModEntry.Config,
                    transport,
                    isPeerA,
                    matchSeed,
                    delayFrames,
                    rttMs);

                MatchHudOverlay.Instance.NotifyOnlineVersusEntered();

                if (screenManager != null)
                {
                    screenManager.AddScreen("LocalMPScreen");
                }

                PeerLogger.Info($"[LOBBY_HANDOFF] Opened native LocalMPScreen on Peer-{(isPeerA ? "A" : "B")} (Seed={matchSeed}, Delay={delayFrames}f, RTT={rttMs:F1}ms).");
            }
            catch (Exception ex)
            {
                PeerLogger.Error("[LOBBY_HANDOFF] Failed transitioning to LocalMPScreen: " + ex);
                LockstepSession.TeardownCurrent(sendDisconnect: true);
                try { transport.Dispose(); } catch { }
            }
        }

        private void TeardownTransportLocked()
        {
            if (_transport != null)
            {
                try { _transport.Dispose(); } catch { }
                _transport = null;
            }
        }

        public void Draw(SpriteBatch sb)
        {
            if (!IsOpen || sb == null)
            {
                return;
            }

            LobbyPhase phase;
            bool directMode;
            bool directIsHost;
            int delaySel;
            string localCode;
            string localDirect;
            string localDirectLabel;
            int directOptionCount;
            int directOptionIdx;
            string stunSummary;
            string copyFeedback;
            string remoteInput;
            bool remoteFocused;
            string remoteValidation;
            Color remoteValidationColor;
            string statusText;
            Color statusColor;
            bool canConnect;
            Vector2 mouse;

            lock (_sync)
            {
                if (_phase == LobbyPhase.Closed)
                {
                    return;
                }

                phase = _phase;
                directMode = _directMode;
                directIsHost = _directIsHost;
                delaySel = _delaySelection;
                localCode = _localCode;
                localDirect = _localDirectEndpoint;
                localDirectLabel = _localDirectLabel;
                directOptionCount = _directOptions != null ? _directOptions.Count : 0;
                directOptionIdx = _directOptionIndex;
                stunSummary = _stunSummary;
                copyFeedback = _copyFeedback;
                remoteInput = _remoteInput;
                remoteFocused = _remoteFieldFocused;
                remoteValidation = _remoteValidationText;
                remoteValidationColor = _remoteValidationColor;
                statusText = _statusText;
                statusColor = _statusColor;
                canConnect = CanConnectLocked();
                mouse = _mouseVirtual;
            }

            bool isBusy = phase == LobbyPhase.Punching || phase == LobbyPhase.Handshaking || phase == LobbyPhase.ConnectedHandoff;

            DrawManager.Begin(sb);

            // Fullscreen dark scrim
            DrawManager.DrawRectangle(sb, new RectangleF(0, 0, 1920, 1080), new Color(6, 8, 14, 200));

            // Main modal panel
            OverlayRenderer.DrawPanel(sb, PanelRect, OverlayRenderer.PanelBg, OverlayRenderer.GoldBorder, 2.5f);

            // Header
            OverlayRenderer.DrawText(
                sb,
                "ONLINE P2P PVP  —  LOCKSTEP LOBBY",
                new Vector2(960, 142),
                OverlayRenderer.TextGold,
                Fonts.UiText,
                0.95f,
                Justification.CENTER);

            OverlayRenderer.DrawText(
                sb,
                stunSummary,
                new Vector2(960, 180),
                OverlayRenderer.TextMuted,
                Fonts.Debug,
                0.78f,
                Justification.CENTER);

            // Mode tabs
            OverlayRenderer.DrawButton(
                sb,
                TabStunRect,
                "STUN Invite Code (Internet / LAN)",
                !isBusy && OverlayRenderer.Contains(TabStunRect, mouse),
                enabled: !isBusy,
                selected: !directMode,
                fontScale: 0.8f);

            OverlayRenderer.DrawButton(
                sb,
                TabDirectRect,
                "Direct IP:Port (ZeroTier / Tailscale / LAN)",
                !isBusy && OverlayRenderer.Contains(TabDirectRect, mouse),
                enabled: !isBusy,
                selected: directMode,
                fontScale: 0.8f);

            // Section 1: My Code / My IP:Port
            OverlayRenderer.DrawText(
                sb,
                directMode ? $"YOUR UDP ENDPOINT — {localDirectLabel.ToUpperInvariant()} (SHARE WITH OPPONENT)" : "YOUR INVITE CODE (SHARE WITH OPPONENT)",
                new Vector2(440, 290),
                OverlayRenderer.TextGold,
                Fonts.Menu,
                0.72f);

            OverlayRenderer.DrawPanel(sb, MyCodeBoxRect, OverlayRenderer.PanelInnerBg, OverlayRenderer.SubtleBorder, 1.5f);
            string myDisplay = directMode
                ? (string.IsNullOrEmpty(localDirect) ? "Binding local UDP port..." : localDirect)
                : (string.IsNullOrEmpty(localCode) ? "Discovering NAT..." : localCode);

            OverlayRenderer.DrawText(
                sb,
                myDisplay,
                new Vector2(MyCodeBoxRect.X + 18, MyCodeBoxRect.Y + MyCodeBoxRect.Height * 0.5f),
                string.IsNullOrEmpty(localCode) && !directMode ? OverlayRenderer.TextAmber : Color.White,
                Fonts.Debug,
                1.18f);

            OverlayRenderer.DrawButton(
                sb,
                CopyMyCodeBtnRect,
                directMode ? "Copy My IP:Port" : "Copy My Code",
                OverlayRenderer.Contains(CopyMyCodeBtnRect, mouse),
                enabled: !string.IsNullOrEmpty(directMode ? localDirect : localCode),
                fontScale: 0.82f);

            if (!string.IsNullOrEmpty(copyFeedback))
            {
                OverlayRenderer.DrawText(
                    sb,
                    copyFeedback,
                    new Vector2(CopyMyCodeBtnRect.X + CopyMyCodeBtnRect.Width * 0.5f, CopyMyCodeBtnRect.Y + 78),
                    OverlayRenderer.TextGreen,
                    Fonts.Debug,
                    0.95f,
                    Justification.CENTER);
            }

            // Section 2: Opponent Code / IP:Port (editable text box + Paste button)
            OverlayRenderer.DrawText(
                sb,
                directMode ? "OPPONENT IP:PORT (CLICK TO TYPE, CTRL+V, OR PASTE)" : "OPPONENT INVITE CODE (CLICK TO TYPE, CTRL+V, OR PASTE)",
                new Vector2(440, 420),
                OverlayRenderer.TextGold,
                Fonts.Menu,
                0.72f);

            bool remoteHovered = !isBusy && OverlayRenderer.Contains(RemoteCodeBoxRect, mouse);
            bool showCaret = !isBusy && remoteFocused && ((_uiClock.ElapsedMilliseconds / 500L) % 2L == 0L);
            Color boxFill = (!isBusy && remoteFocused) ? new Color(28, 36, 54, 245) : OverlayRenderer.PanelInnerBg;
            Color boxBorder = (!isBusy && remoteFocused)
                ? OverlayRenderer.GoldBorder
                : (remoteHovered ? new Color(150, 130, 90, 235) : OverlayRenderer.SubtleBorder);

            OverlayRenderer.DrawPanel(sb, RemoteCodeBoxRect, boxFill, boxBorder, (!isBusy && remoteFocused) ? 2.2f : 1.5f);

            string remoteDisplay;
            Color remoteTextColor;
            if (string.IsNullOrEmpty(remoteInput))
            {
                if (!isBusy && remoteFocused)
                {
                    remoteDisplay = (showCaret ? "| " : "  ") + (directMode ? "Type IP:Port or press Ctrl+V..." : "Type code or press Ctrl+V...");
                }
                else
                {
                    remoteDisplay = directMode ? "<click to type IP:Port or Paste>" : "<click to type code or Paste>";
                }
                remoteTextColor = OverlayRenderer.TextMuted;
            }
            else
            {
                string visible = (!isBusy && remoteFocused)
                    ? FormatEditableTail(remoteInput, 46)
                    : TruncateMiddle(remoteInput, 48);
                remoteDisplay = (!isBusy && remoteFocused && showCaret) ? (visible + "|") : visible;
                remoteTextColor = Color.White;
            }

            OverlayRenderer.DrawText(
                sb,
                remoteDisplay,
                new Vector2(RemoteCodeBoxRect.X + 18, RemoteCodeBoxRect.Y + RemoteCodeBoxRect.Height * 0.5f),
                remoteTextColor,
                Fonts.Debug,
                1.15f);

            OverlayRenderer.DrawButton(
                sb,
                PasteRemoteBtnRect,
                directMode ? "Paste IP:Port" : "Paste Opponent Code",
                !isBusy && OverlayRenderer.Contains(PasteRemoteBtnRect, mouse),
                enabled: !isBusy,
                fontScale: 0.78f);

            // Inline validation feedback
            OverlayRenderer.DrawText(
                sb,
                remoteValidation,
                new Vector2(445, 528),
                remoteValidationColor,
                Fonts.Debug,
                1.0f);

            // Direct mode role toggle
            if (directMode)
            {
                OverlayRenderer.DrawButton(
                    sb,
                    DirectRoleHostRect,
                    "Role: Host (P1)",
                    !isBusy && OverlayRenderer.Contains(DirectRoleHostRect, mouse),
                    enabled: !isBusy,
                    selected: directIsHost,
                    fontScale: 0.78f);

                OverlayRenderer.DrawButton(
                    sb,
                    DirectRoleJoinRect,
                    "Role: Join (P2)",
                    !isBusy && OverlayRenderer.Contains(DirectRoleJoinRect, mouse),
                    enabled: !isBusy,
                    selected: !directIsHost,
                    fontScale: 0.78f);

                if (directOptionCount > 1)
                {
                    OverlayRenderer.DrawButton(
                        sb,
                        DirectCycleIpRect,
                        $"Switch IP ({directOptionIdx + 1}/{directOptionCount}: {localDirectLabel})",
                        !isBusy && OverlayRenderer.Contains(DirectCycleIpRect, mouse),
                        enabled: !isBusy,
                        fontScale: 0.72f);
                }
            }

            // Section 3: Input Delay selector
            OverlayRenderer.DrawText(
                sb,
                "LOCKSTEP INPUT DELAY",
                new Vector2(440, 624),
                OverlayRenderer.TextGold,
                Fonts.Menu,
                0.72f);

            OverlayRenderer.DrawButton(
                sb,
                DelayDecBtnRect,
                "-",
                !isBusy && OverlayRenderer.Contains(DelayDecBtnRect, mouse),
                enabled: !isBusy,
                fontScale: 1.0f);

            OverlayRenderer.DrawPanel(sb, DelayValBoxRect, OverlayRenderer.PanelInnerBg, OverlayRenderer.SubtleBorder, 1.5f);
            string delayLabel = delaySel == 0
                ? "Delay: Auto (2-8 frames)"
                : $"Delay: {delaySel} frame{(delaySel == 1 ? "" : "s")} ({delaySel * 16.67:F0} ms)";

            OverlayRenderer.DrawText(
                sb,
                delayLabel,
                new Vector2(DelayValBoxRect.X + DelayValBoxRect.Width * 0.5f, DelayValBoxRect.Y + DelayValBoxRect.Height * 0.5f),
                Color.White,
                Fonts.Menu,
                0.82f,
                Justification.CENTER);

            OverlayRenderer.DrawButton(
                sb,
                DelayIncBtnRect,
                "+",
                !isBusy && OverlayRenderer.Contains(DelayIncBtnRect, mouse),
                enabled: !isBusy,
                fontScale: 1.0f);

            OverlayRenderer.DrawText(
                sb,
                "Auto: ceil((RTT/2)/16.67)+1, clamped 2-8f",
                new Vector2(990, 672),
                OverlayRenderer.TextMuted,
                Fonts.Debug,
                0.92f);

            // Section 4: Live Status bar
            OverlayRenderer.DrawPanel(sb, StatusBoxRect, OverlayRenderer.PanelInnerBg, statusColor, 1.5f);
            OverlayRenderer.DrawText(
                sb,
                statusText,
                new Vector2(StatusBoxRect.X + StatusBoxRect.Width * 0.5f, StatusBoxRect.Y + StatusBoxRect.Height * 0.5f),
                statusColor,
                Fonts.Menu,
                0.88f,
                Justification.CENTER);

            // Action Buttons: Connect & Cancel/Back
            OverlayRenderer.DrawButton(
                sb,
                ConnectBtnRect,
                isBusy ? "Connecting..." : "Connect",
                canConnect && OverlayRenderer.Contains(ConnectBtnRect, mouse),
                enabled: canConnect,
                accent: true,
                fontScale: 0.95f);

            OverlayRenderer.DrawButton(
                sb,
                CancelBtnRect,
                "Cancel / Back  (Esc)",
                OverlayRenderer.Contains(CancelBtnRect, mouse),
                enabled: true,
                fontScale: 0.9f);

            DrawManager.End();
        }

        private static bool IsDifferentPrivateLanSubnet(IPAddress remoteIp, IPAddress localLanIp)
        {
            if (remoteIp == null || !StunClient.IsPrivateLanIPv4(remoteIp))
            {
                return false;
            }
            if (localLanIp == null || localLanIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return false;
            }
            byte[] r = remoteIp.GetAddressBytes();
            byte[] l = localLanIp.GetAddressBytes();
            // Specifically flag 192.168.A.x vs 192.168.B.x mismatch (common when two friends paste home Wi-Fi IPs over internet)
            return r[0] == 192 && r[1] == 168 && l[0] == 192 && l[1] == 168 && r[2] != l[2];
        }

        private static string FormatEditableTail(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
            {
                return text;
            }
            return "..." + text.Substring(text.Length - (maxLen - 3));
        }

        private static string TruncateMiddle(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
            {
                return text;
            }
            int half = (maxLen - 3) / 2;
            return text.Substring(0, half) + "..." + text.Substring(text.Length - half);
        }
    }
}
