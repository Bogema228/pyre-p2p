using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace PyreP2P.Mod.Net
{
    /// <summary>
    /// Serverless internet P2P UDP transport implementing:
    /// 1. RFC 5389/8489 STUN discovery on the bound UDP socket
    /// 2. 15-second STUN NAT keepalive while waiting for manual invite-token exchange
    /// 3. Simultaneous 200ms UDP hole-punching to remote public + LAN (+ optional IPv6) candidates up to 60s
    /// 4. Direct IP:Port override for VPNs (ZeroTier / Tailscale / Radmin)
    /// 5. Seamless handoff into Phase 1 lockstep traffic on the exact same UDP socket
    /// </summary>
    public sealed class StunUdpTransport : INetTransport
    {
        private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

        private readonly int _requestedLocalPort;
        private readonly StunServerEndpoint[] _stunServers;
        private readonly bool _isDirectMode;
        private readonly IPEndPoint _directRemoteEndPoint;
        private readonly bool? _explicitIsPeerA;
        private readonly bool _isHostHint;
        private readonly string _writeTokenFile;
        private readonly string _readTokenFile;
        private readonly string _initialRemoteToken;
        private readonly bool _enableConsolePrompt;

        private readonly object _sync = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly byte[] _punchSendBuf = new byte[PunchCodec.PacketLength];
        private readonly byte[] _rawRecvBuf = new byte[2048];
        private readonly Queue<byte[]> _pendingGamePackets = new Queue<byte[]>();

        private Socket _socket;
        private bool _isDualMode;
        private PunchStateMachine _punch;
        private StunDiscoveryResult _stunResult;
        private InvitePayload _localInvite;
        private InvitePayload _remoteInvite;
        private long _lastTokenFilePollMs = -1000;
        private string _consoleTokenInput;
        private Thread _consoleThread;

        private long _packetsSent;
        private long _packetsReceived;
        private long _punchesSent;
        private long _keepalivesSent;
        private string _lastSocketError;

        public bool IsOpen => _socket != null;
        public PunchState State => _punch != null ? _punch.State : PunchState.Unstarted;
        public bool IsConnected => State == PunchState.Connected;
        public uint LocalSessionId { get; }
        public int BoundLocalPort { get; private set; }
        public string LocalToken { get; private set; }
        public StunDiscoveryResult StunResult => _stunResult;
        public IPEndPoint LockedRemoteEndPoint => _punch?.LockedRemoteEndPoint;
        public PunchCandidateTag LockedCandidateTag => _punch != null ? _punch.LockedCandidateTag : PunchCandidateTag.Unknown;
        public bool ResolvedIsPeerA { get; private set; }
        public long PacketsSent => _packetsSent;
        public long PacketsReceived => _packetsReceived;
        public long PunchesSent => _punchesSent;
        public long KeepalivesSent => _keepalivesSent;
        public long RawPacketsReceived => _punch != null ? _punch.RawPacketsReceived : 0;
        public long ValidPunchesReceived => _punch != null ? _punch.ValidPunchesReceived : 0;
        public long ForeignPacketsDropped => _punch != null ? _punch.ForeignPacketsDropped : 0;
        public string LastSocketError => _lastSocketError;

        public StunUdpTransport(
            int localPort = 0,
            StunServerEndpoint[] stunServers = null,
            IPEndPoint directRemoteEndPoint = null,
            bool? explicitIsPeerA = null,
            bool isHostHint = false,
            string initialRemoteToken = null,
            string writeTokenFile = null,
            string readTokenFile = null,
            bool enableConsolePrompt = false,
            uint? sessionIdOverride = null)
        {
            _requestedLocalPort = Math.Max(0, localPort);
            _stunServers = stunServers;
            _directRemoteEndPoint = directRemoteEndPoint;
            _isDirectMode = directRemoteEndPoint != null;
            _explicitIsPeerA = explicitIsPeerA;
            _isHostHint = isHostHint;
            _initialRemoteToken = initialRemoteToken;
            _writeTokenFile = writeTokenFile;
            _readTokenFile = readTokenFile;
            _enableConsolePrompt = enableConsolePrompt;

            LocalSessionId = sessionIdOverride ?? GenerateSessionId();
            ResolvedIsPeerA = explicitIsPeerA ?? isHostHint;
            _punch = new PunchStateMachine(LocalSessionId);
        }

        public static uint GenerateSessionId()
        {
            byte[] b = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(b);
            }
            uint v = BitConverter.ToUInt32(b, 0);
            return v != 0u ? v : 1u;
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_socket != null)
                {
                    return;
                }

                BindSocket();

                if (_isDirectMode)
                {
                    _punch.ConnectDirect(_directRemoteEndPoint);
                    PeerLogger.Info($"StunUdpTransport started in DIRECT mode (LocalPort={BoundLocalPort}, Remote={_punch.LockedRemoteEndPoint}).");
                    return;
                }

                // 1. Discover public IPv4:port via RFC 5389 STUN on this exact UDP socket
                _stunResult = StunClient.DiscoverPublicEndPoint(_socket, _stunServers);
                StunClient.DetectLocalAddresses(out IPAddress lanV4, out IPAddress globalV6);

                IPEndPoint publicV4 = (_stunResult.Success && _stunResult.PublicEndPoint != null &&
                                       _stunResult.PublicEndPoint.AddressFamily == AddressFamily.InterNetwork)
                    ? _stunResult.PublicEndPoint
                    : null;

                IPEndPoint lanEp = lanV4 != null ? new IPEndPoint(lanV4, BoundLocalPort) : null;
                IPEndPoint ipv6Ep = (_isDualMode && globalV6 != null) ? new IPEndPoint(globalV6, BoundLocalPort) : null;

                _localInvite = new InvitePayload
                {
                    Version = InvitePayload.CurrentVersion,
                    SessionId = LocalSessionId,
                    PublicIPv4 = publicV4,
                    LanIPv4 = lanEp,
                    IPv6 = ipv6Ep,
                    IsHostHint = _isHostHint
                };

                LocalToken = InviteToken.Encode(_localInvite);
                _punch.MarkWaitingForToken(_clock.ElapsedMilliseconds);

                PeerLogger.Info(
                    $"STUN discovery: Success={_stunResult.Success}, NatType={_stunResult.NatType}, Server={_stunResult.ServerUsed ?? "<none>"}, Secondary={_stunResult.SecondaryServerUsed ?? "<none>"} ({_stunResult.SecondaryPublicEndPoint?.ToString() ?? "<none>"}), Elapsed={_stunResult.ElapsedMs}ms, Public={publicV4?.ToString() ?? "<none>"}, LAN={lanEp?.ToString() ?? "<none>"}, IPv6={ipv6Ep?.ToString() ?? "<none>"}" +
                    (_stunResult.Success ? "" : $", Error={_stunResult.Error}"));
                PeerLogger.Info($"Local Invite Token (len={LocalToken.Length}): {LocalToken}");

                Console.WriteLine();
                Console.WriteLine("============================================================");
                Console.WriteLine($"  PYRE P2P INVITE TOKEN (length {LocalToken.Length}):");
                Console.WriteLine($"  {LocalToken}");
                Console.WriteLine("============================================================");
                Console.WriteLine();

                WriteTokenFileIfConfigured();

                if (!string.IsNullOrWhiteSpace(_initialRemoteToken))
                {
                    TryApplyRemoteTokenOrDirect(_initialRemoteToken);
                }
                else if (_enableConsolePrompt && string.IsNullOrWhiteSpace(_readTokenFile))
                {
                    StartConsoleTokenReader();
                }
            }
        }

        /// <summary>
        /// Supplies the remote peer's PYRE-... invite token (or direct ip:port override) to begin hole-punching.
        /// </summary>
        public bool TryApplyRemoteTokenOrDirect(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            string trimmed = input.Trim();

            // Support direct ip:port override pasted manually in stun-manual mode too
            if (TryParseDirectEndPoint(trimmed, out IPEndPoint directEp))
            {
                lock (_sync)
                {
                    _punch.ConnectDirect(directEp);
                    PeerLogger.Info($"Direct override accepted: locked onto {directEp}");
                    return true;
                }
            }

            if (!InviteToken.TryDecode(trimmed, out InvitePayload remote, out string err))
            {
                PeerLogger.Error($"Invalid remote invite token: {err}");
                return false;
            }

            lock (_sync)
            {
                if (_socket == null)
                {
                    return false;
                }

                _remoteInvite = remote;
                ResolvedIsPeerA = PunchStateMachine.ResolveIsPeerA(
                    LocalSessionId,
                    remote.SessionId,
                    _explicitIsPeerA,
                    _isHostHint,
                    remote.IsHostHint);

                var candidates = new List<PunchCandidate>(4);
                if (remote.PublicIPv4 != null)
                {
                    candidates.Add(new PunchCandidate(remote.PublicIPv4, PunchCandidateTag.PublicIPv4));
                }
                if (remote.LanIPv4 != null)
                {
                    candidates.Add(new PunchCandidate(remote.LanIPv4, PunchCandidateTag.LanIPv4));
                }
                if (remote.IPv6 != null && _isDualMode)
                {
                    candidates.Add(new PunchCandidate(remote.IPv6, PunchCandidateTag.IPv6));
                }

                if (candidates.Count == 0)
                {
                    PeerLogger.Error("Remote invite token contained no usable candidate endpoints.");
                    return false;
                }

                _punch.BeginPunching(remote.SessionId, candidates, _clock.ElapsedMilliseconds);
                PeerLogger.Info(
                    $"Remote token decoded (RemoteSession={remote.SessionId:X8}, ResolvedRole={(ResolvedIsPeerA ? "P1/A" : "P2/B")}, Candidates={candidates.Count}: Public={remote.PublicIPv4?.ToString() ?? "none"}, LAN={remote.LanIPv4?.ToString() ?? "none"}, IPv6={remote.IPv6?.ToString() ?? "none"}). Starting 200ms UDP hole-punching...");

                // Fire first punch burst immediately
                PumpInternal();
                return true;
            }
        }

        /// <summary>
        /// Blocks cleanly until the remote token is obtained and UDP hole-punching locks onto an endpoint.
        /// Sends STUN NAT keepalives every 15s while waiting and fires punch bursts every 200ms.
        /// </summary>
        public bool WaitUntilConnected(int timeoutMs = 65000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                FlushPendingSends();

                PunchState s = State;
                if (s == PunchState.Connected)
                {
                    PeerLogger.Info(
                        $"UDP hole-punching CONNECTED in {sw.ElapsedMilliseconds}ms! LockedRemote={LockedRemoteEndPoint} ({LockedCandidateTag}), PunchesSent={_punchesSent}, KeepalivesSent={_keepalivesSent}, Role={(ResolvedIsPeerA ? "P1/A" : "P2/B")}");
                    return true;
                }
                if (s == PunchState.TimedOut || s == PunchState.Closed)
                {
                    PeerLogger.Error($"StunUdpTransport terminated in state {s} after {sw.ElapsedMilliseconds}ms.");
                    return false;
                }

                Thread.Sleep(10);
            }

            PeerLogger.Error($"StunUdpTransport WaitUntilConnected timed out after {timeoutMs}ms (State={State}).");
            return false;
        }

        public void FlushPendingSends()
        {
            lock (_sync)
            {
                PumpInternal();
            }
        }

        public void Send(byte[] data, int length)
        {
            if (data == null || length <= 0)
            {
                return;
            }

            lock (_sync)
            {
                if (_socket == null || _punch.State != PunchState.Connected || _punch.LockedRemoteEndPoint == null)
                {
                    return;
                }

                SendRaw(data, length, _punch.LockedRemoteEndPoint);
                _packetsSent++;
            }
        }

        public int Receive(byte[] buffer)
        {
            if (buffer == null || buffer.Length == 0)
            {
                return 0;
            }

            lock (_sync)
            {
                PumpInternal();

                if (_pendingGamePackets.Count == 0)
                {
                    return 0;
                }

                byte[] pkt = _pendingGamePackets.Dequeue();
                int copyLen = Math.Min(buffer.Length, pkt.Length);
                Buffer.BlockCopy(pkt, 0, buffer, 0, copyLen);
                return copyLen;
            }
        }

        public void Close()
        {
            lock (_sync)
            {
                _punch?.MarkClosed();
                _pendingGamePackets.Clear();
                if (_socket != null)
                {
                    try { _socket.Close(); } catch { }
                    try { _socket.Dispose(); } catch { }
                    _socket = null;
                }
            }
        }

        public void Dispose()
        {
            Close();
        }

        private void PumpInternal()
        {
            if (_socket == null)
            {
                return;
            }

            long nowMs = _clock.ElapsedMilliseconds;

            // Check console or file-based remote token arrival while waiting
            if (_punch.State == PunchState.WaitingForRemoteToken)
            {
                if (!string.IsNullOrWhiteSpace(_consoleTokenInput))
                {
                    string pasted = _consoleTokenInput;
                    _consoleTokenInput = null;
                    TryApplyRemoteTokenOrDirect(pasted);
                }
                else if (!string.IsNullOrWhiteSpace(_readTokenFile) && (nowMs - _lastTokenFilePollMs) >= 150)
                {
                    _lastTokenFilePollMs = nowMs;
                    TryReadRemoteTokenFromFile();
                }
            }

            // 15-second STUN NAT keepalive while waiting in lobby or punching
            if (_stunResult != null && _stunResult.Success && _stunResult.StunServerAddress != null && _punch.ShouldSendKeepalive(nowMs))
            {
                if (StunClient.SendKeepalive(_socket, _stunResult.StunServerAddress))
                {
                    _keepalivesSent++;
                }
            }

            // 200ms simultaneous hole-punch burst to all candidates (Public + LAN + IPv6 + PeerReflexive)
            if (_punch.ShouldSendPunch(nowMs))
            {
                IReadOnlyList<PunchCandidate> candidates = _punch.Candidates;
                for (int i = 0; i < candidates.Count; i++)
                {
                    var pkt = new PunchPacket
                    {
                        IsAck = false,
                        SenderSessionId = LocalSessionId,
                        TargetSessionId = _punch.RemoteSessionId,
                        CandidateTag = candidates[i].Tag
                    };
                    int n = PunchCodec.Write(_punchSendBuf, in pkt);
                    SendRaw(_punchSendBuf, n, candidates[i].EndPoint);
                    _punchesSent++;
                }
            }

            // Drain all available incoming UDP datagrams and demux STUN / Punch / Game
            try
            {
                while (_socket != null && _socket.Available > 0)
                {
                    EndPoint remote = _isDualMode
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);

                    int len = _socket.ReceiveFrom(_rawRecvBuf, 0, _rawRecvBuf.Length, SocketFlags.None, ref remote);
                    if (len <= 0 || !(remote is IPEndPoint senderEp))
                    {
                        continue;
                    }

                    PunchState prevState = _punch.State;
                    _punch.OnPacketReceived(
                        _rawRecvBuf,
                        len,
                        senderEp,
                        out bool sendAck,
                        out IPEndPoint ackTarget,
                        out PunchCandidateTag ackTag,
                        out bool passToGame);

                    if (sendAck && ackTarget != null)
                    {
                        var ackPkt = new PunchPacket
                        {
                            IsAck = true,
                            SenderSessionId = LocalSessionId,
                            TargetSessionId = _punch.RemoteSessionId,
                            CandidateTag = ackTag
                        };
                        int ackLen = PunchCodec.Write(_punchSendBuf, in ackPkt);
                        // Send 2 ACKs on transition to Connected for loss resilience
                        int copies = (prevState != PunchState.Connected && _punch.State == PunchState.Connected) ? 2 : 1;
                        for (int c = 0; c < copies; c++)
                        {
                            SendRaw(_punchSendBuf, ackLen, ackTarget);
                        }
                    }

                    if (prevState != PunchState.Connected && _punch.State == PunchState.Connected)
                    {
                        PeerLogger.Info(
                            $"UDP hole-punching CONNECTED! LockedRemote={LockedRemoteEndPoint} ({LockedCandidateTag}), PunchesSent={_punchesSent}, KeepalivesSent={_keepalivesSent}, Role={(ResolvedIsPeerA ? "P1/A" : "P2/B")}");
                    }

                    if (passToGame)
                    {
                        _packetsReceived++;
                        byte[] copy = new byte[len];
                        Buffer.BlockCopy(_rawRecvBuf, 0, copy, 0, len);
                        _pendingGamePackets.Enqueue(copy);
                    }
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void BindSocket()
        {
            Socket sock = null;
            bool dualMode = false;

            // Prefer dual-mode IPv6+IPv4 socket so one bound port can punch both IPv4 and IPv6 candidates.
            if (!_isDirectMode || _directRemoteEndPoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                try
                {
                    sock = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                    sock.DualMode = true;
                    ConfigureSocketCommon(sock);
                    sock.Bind(new IPEndPoint(IPAddress.IPv6Any, _requestedLocalPort));
                    dualMode = true;
                }
                catch
                {
                    if (sock != null)
                    {
                        try { sock.Dispose(); } catch { }
                        sock = null;
                    }
                }
            }

            if (sock == null)
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                ConfigureSocketCommon(sock);
                sock.Bind(new IPEndPoint(IPAddress.Any, _requestedLocalPort));
                dualMode = false;
            }

            _socket = sock;
            _isDualMode = dualMode;
            BoundLocalPort = ((IPEndPoint)sock.LocalEndPoint).Port;
        }

        private static void ConfigureSocketCommon(Socket sock)
        {
            try
            {
                sock.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
            }

            sock.Blocking = false;
            sock.ReceiveBufferSize = 262144;
            sock.SendBufferSize = 262144;
        }

        private void SendRaw(byte[] data, int length, IPEndPoint target)
        {
            if (_socket == null || target == null)
            {
                return;
            }

            try
            {
                IPEndPoint sendTarget = target;
                if (_isDualMode && target.AddressFamily == AddressFamily.InterNetwork)
                {
                    sendTarget = new IPEndPoint(target.Address.MapToIPv6(), target.Port);
                }
                else if (!_isDualMode && target.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (target.Address.IsIPv4MappedToIPv6)
                    {
                        sendTarget = new IPEndPoint(target.Address.MapToIPv4(), target.Port);
                    }
                    else
                    {
                        return; // IPv4-only socket cannot send to pure IPv6
                    }
                }

                _socket.SendTo(data, 0, length, SocketFlags.None, sendTarget);
            }
            catch (SocketException ex)
            {
                _lastSocketError = ex.SocketErrorCode.ToString();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void WriteTokenFileIfConfigured()
        {
            if (string.IsNullOrWhiteSpace(_writeTokenFile) || string.IsNullOrWhiteSpace(LocalToken))
            {
                return;
            }

            try
            {
                string dir = Path.GetDirectoryName(_writeTokenFile);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmp = _writeTokenFile + ".tmp";
                File.WriteAllText(tmp, LocalToken + Environment.NewLine);
                if (File.Exists(_writeTokenFile))
                {
                    File.Delete(_writeTokenFile);
                }
                File.Move(tmp, _writeTokenFile);
            }
            catch (Exception ex)
            {
                PeerLogger.Error($"Failed writing token file '{_writeTokenFile}': {ex.Message}");
            }
        }

        private void TryReadRemoteTokenFromFile()
        {
            try
            {
                if (!File.Exists(_readTokenFile))
                {
                    return;
                }
                string text = File.ReadAllText(_readTokenFile).Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    TryApplyRemoteTokenOrDirect(text);
                }
            }
            catch
            {
                // Ignore transient file read while other peer is writing
            }
        }

        private void StartConsoleTokenReader()
        {
            _consoleThread = new Thread(() =>
            {
                try
                {
                    Console.Write("Paste remote peer's PYRE-... invite token (or IP:Port for direct VPN): ");
                    string line = Console.ReadLine();
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        _consoleTokenInput = line.Trim();
                    }
                }
                catch
                {
                }
            })
            {
                Name = "PyreP2P Console Token Reader",
                IsBackground = true
            };
            _consoleThread.Start();
        }

        public static bool TryParseDirectEndPoint(string text, out IPEndPoint endPoint)
        {
            endPoint = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string s = text.Trim();
            string hostPart;
            string portPart;

            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1 || close + 2 > s.Length || s[close + 1] != ':')
                {
                    return false;
                }
                hostPart = s.Substring(1, close - 1);
                portPart = s.Substring(close + 2);
            }
            else
            {
                int colon = s.LastIndexOf(':');
                if (colon <= 0 || colon >= s.Length - 1)
                {
                    return false;
                }
                // Avoid misinterpreting bare IPv6 without brackets
                if (s.IndexOf(':') != colon)
                {
                    return false;
                }
                hostPart = s.Substring(0, colon);
                portPart = s.Substring(colon + 1);
            }

            if (!int.TryParse(portPart, out int port) || port <= 0 || port > 65535)
            {
                return false;
            }

            if (!IPAddress.TryParse(hostPart, out IPAddress ip))
            {
                return false;
            }

            endPoint = new IPEndPoint(ip, port);
            return true;
        }
    }
}
