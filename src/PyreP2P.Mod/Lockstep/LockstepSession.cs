using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using GSGE;
using GSGE.Code.GUI.Input;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using PyreP2P.Mod.Determinism;
using PyreP2P.Mod.Net;

namespace PyreP2P.Mod.Lockstep
{
    /// <summary>
    /// Coordinates delay-based lockstep:
    /// - Handshake & per-map barriers exchanging matchSeed, delayFrames, and BarrierId
    /// - Redundant 4-tick UDP input packets + ACK-driven retransmission under packet loss
    /// - Live RTT ping-pong measurement, 5-second disconnect detection, and live DESYNC auto-dump
    /// - Clean UDP socket teardown so subsequent lobby sessions never hit port-in-use errors
    /// </summary>
    public sealed class LockstepSession : IDisposable
    {
        public const float FixedDt = 1f / 60f;
        public const int HashIntervalTicks = 30;
        public const int DisconnectTimeoutMs = 5000;
        private const int RetransmitIntervalMs = 15;
        private const int PingIntervalMs = 1000;
        private const int LoadingKeepaliveMs = 400;

        public static LockstepSession Instance { get; private set; }

        private readonly ModConfig _config;
        private readonly INetTransport _transport;
        private readonly StateHasher _hasher = new StateHasher();

        private readonly Dictionary<int, TickInput> _p1Inputs = new Dictionary<int, TickInput>(128);
        private readonly Dictionary<int, TickInput> _p2Inputs = new Dictionary<int, TickInput>(128);
        private readonly Dictionary<int, StateSnapshot> _localSnapshots = new Dictionary<int, StateSnapshot>(64);
        private readonly Dictionary<int, uint> _remoteHashes = new Dictionary<int, uint>(64);

        private readonly byte[] _sendBuf = new byte[PacketCodec.MaxPacketSize];
        private readonly byte[] _recvBuf = new byte[PacketCodec.MaxPacketSize];

        private bool _localReady;
        private bool _remoteSeen;
        private bool _remoteReady;
        private bool _handshakeComplete;
        private byte _barrierId;
        private bool _inBarrierWait;
        private bool _disposed;

        private int _latestLocalSampledTick = -1;
        private int _remoteAckTick = 0;
        private int _latestHashTick = -1;
        private uint _latestStateHash = 0;
        private long _lastSendTimestamp;
        private long _lastStallLogTimestamp;
        private long _lastRemotePacketTimestamp;
        private long _lastPingSentTimestamp;
        private uint _pingSeq;
        private long _stallCount;
        private bool _targetReachedLogged;
        private bool _hasRttSample;

        public ModConfig Config => _config;
        public INetTransport Transport => _transport;
        public int MatchSeed { get; private set; }
        public int DelayFrames { get; private set; }
        public int CurrentTick { get; private set; }
        public bool IsOnlineLobbySession { get; private set; }
        public bool IsSimulationActive { get; set; }
        public bool IsMatchActive { get; set; }
        public bool IsLoadingMap { get; set; }
        public bool IsSeedLocked { get; private set; }

        public double RttMs { get; private set; }
        public bool IsPeerDisconnected { get; private set; }
        public string DisconnectReason { get; private set; }
        public bool DesyncDetected { get; private set; }
        public int DesyncTick { get; private set; } = -1;
        public uint DesyncLocalHash { get; private set; }
        public uint DesyncRemoteHash { get; private set; }
        public string DesyncDumpPath { get; private set; }

        public TickInput CurrentP1Input { get; private set; }
        public TickInput CurrentP2Input { get; private set; }
        public TickInput PreviousP1Input { get; private set; }
        public TickInput PreviousP2Input { get; private set; }
        public uint PreviousP1Mask => PreviousP1Input.InputMask;
        public uint PreviousP2Mask => PreviousP2Input.InputMask;

        public LockstepSession(ModConfig config, INetTransport transport)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            MatchSeed = config.Seed;
            DelayFrames = Math.Max(1, Math.Min(15, config.DelayFrames));
            _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
            _lastPingSentTimestamp = Stopwatch.GetTimestamp();
            Instance = this;
        }

        /// <summary>
        /// Creates and activates an online lockstep session handed off from the Phase 3 Lobby overlay
        /// after STUN/direct hole-punching and lobby handshake have already completed.
        /// </summary>
        public static LockstepSession AttachFromLobby(
            ModConfig baseConfig,
            INetTransport connectedTransport,
            bool isPeerA,
            int matchSeed,
            int delayFrames,
            double initialRttMs)
        {
            TeardownCurrent(sendDisconnect: false);

            var sessionConfig = new ModConfig
            {
                Peer = isPeerA ? "A" : "B",
                ExplicitPeer = true,
                AutoStartSession = false,
                TransportMode = "lobby",
                Seed = matchSeed,
                DelayFrames = Math.Max(1, Math.Min(15, delayFrames)),
                ScriptedInput = false,
                LogFilePath = baseConfig?.LogFilePath,
                HashCsvPath = BuildOnlineHashCsvPath(baseConfig?.LogFilePath, isPeerA ? "A" : "B")
            };

            PeerLogger.SetPeerLabel(sessionConfig.Peer);

            var session = new LockstepSession(sessionConfig, connectedTransport)
            {
                IsOnlineLobbySession = true,
                _localReady = true,
                _remoteSeen = true,
                _remoteReady = true,
                _handshakeComplete = true,
                _barrierId = 0,
                RttMs = Math.Max(0.0, initialRttMs),
                _hasRttSample = initialRttMs > 0.0
            };

            session._hasher.InitializeCsv(sessionConfig.HashCsvPath);
            session._lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
            session._lastPingSentTimestamp = Stopwatch.GetTimestamp();
            session.PrepareMatchTickZero();
            session.IsSimulationActive = true;
            session.IsMatchActive = false; // Becomes true once World.BeginWorld() loads the Rite arena

            PeerLogger.Info(
                $"Online Lobby session attached! Role=Peer-{sessionConfig.Peer}, Seed={matchSeed}, Delay={session.DelayFrames}f, InitialRTT={initialRttMs:F1}ms, HashCSV={sessionConfig.HashCsvPath}");
            return session;
        }

        public static void TeardownCurrent(bool sendDisconnect)
        {
            LockstepSession existing = Instance;
            if (existing == null)
            {
                return;
            }

            if (sendDisconnect)
            {
                existing.SendGracefulDisconnect();
            }

            existing.Dispose();
        }

        public void Start()
        {
            _transport.Start();
            _hasher.InitializeCsv(_config.HashCsvPath);
            _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
            SendHandshake(PacketType.Hello);
            PeerLogger.Info($"LockstepSession started (Peer={_config.Peer}, LocalPort={_config.LocalPort}, RemotePort={_config.RemotePort}, Seed={MatchSeed}, Delay={DelayFrames}, Lag={_config.LatencyMs}ms, Loss={_config.LossPct}%, Scripted={_config.ScriptedInput})");
        }

        /// <summary>
        /// Blocks cleanly at World.BeginWorld() until both peers have loaded the arena and reached the same BarrierId.
        /// Ensures identical (MatchSeed, DelayFrames) before OnAnyLoad / StartLocalMP runs.
        /// </summary>
        public bool WaitForMatchBarrier(int timeoutMs = 25000)
        {
            if (_disposed || IsPeerDisconnected)
            {
                return false;
            }

            if (_transport is StunUdpTransport stun && !stun.IsConnected)
            {
                PeerLogger.Info("Waiting for STUN invite token exchange and UDP hole-punching...");
                bool punched = stun.WaitUntilConnected(timeoutMs: 65000);
                if (!punched)
                {
                    PeerLogger.Error("STUN hole-punching failed to connect before timeout.");
                }
                else if (!_config.ExplicitPeer)
                {
                    _config.ApplyResolvedRole(stun.ResolvedIsPeerA);
                    PeerLogger.Info($"Adopted deterministically resolved role: Peer-{_config.Peer} (PlayerId={_config.LocalPeerId})");
                }
            }
            else if (_transport is StunUdpTransport stunAlreadyConnected && !_config.ExplicitPeer)
            {
                _config.ApplyResolvedRole(stunAlreadyConnected.ResolvedIsPeerA);
                PeerLogger.Info($"Adopted deterministically resolved role: Peer-{_config.Peer} (PlayerId={_config.LocalPeerId})");
            }

            _barrierId = (byte)((_barrierId + 1) & 0xFF);
            if (_barrierId == 0)
            {
                _barrierId = 1;
            }

            _inBarrierWait = true;
            _localReady = true;
            _remoteReady = false;
            _handshakeComplete = false;
            _p1Inputs.Clear();
            _p2Inputs.Clear();

            var sw = Stopwatch.StartNew();
            long lastHelloMs = -100;

            PeerLogger.Info($"Reached World.BeginWorld match barrier (BarrierId={_barrierId}); waiting for remote peer handshake...");

            while (sw.ElapsedMilliseconds < timeoutMs && !_disposed)
            {
                if (sw.ElapsedMilliseconds - lastHelloMs >= 40)
                {
                    SendHandshake(_remoteSeen ? PacketType.HelloAck : PacketType.Hello);
                    lastHelloMs = sw.ElapsedMilliseconds;
                }

                PumpNetwork();

                if (IsPeerDisconnected)
                {
                    _inBarrierWait = false;
                    PeerLogger.Error($"Match barrier aborted: {DisconnectReason}");
                    return false;
                }

                if (_remoteReady && _handshakeComplete)
                {
                    // Send redundant ACKs so remote exits barrier promptly even under packet loss.
                    for (int i = 0; i < 4; i++)
                    {
                        SendHandshake(PacketType.HelloAck);
                    }
                    _transport.FlushPendingSends();
                    _inBarrierWait = false;
                    IsLoadingMap = false;
                    _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
                    PrepareMatchTickZero();
                    PeerLogger.Info($"Handshake complete (BarrierId={_barrierId}) in {sw.ElapsedMilliseconds}ms! Agreed MatchSeed={MatchSeed}, DelayFrames={DelayFrames}");
                    return true;
                }

                Thread.Sleep(5);
            }

            _inBarrierWait = false;
            PeerLogger.Error($"Match barrier handshake timed out after {timeoutMs}ms (BarrierId={_barrierId}, remoteSeen={_remoteSeen}, remoteReady={_remoteReady}).");
            if (IsOnlineLobbySession)
            {
                IsPeerDisconnected = true;
                DisconnectReason = "Peer timed out during arena load";
            }
            else
            {
                PrepareMatchTickZero();
            }
            return false;
        }

        private void PrepareMatchTickZero()
        {
            // Keep any remote inputs >= DelayFrames that already arrived while we exited the handshake barrier
            Dictionary<int, TickInput> localMap = _config.IsPeerA ? _p1Inputs : _p2Inputs;
            localMap.Clear();

            CurrentTick = 0;
            PreviousP1Input = TickInput.Neutral(0);
            PreviousP2Input = TickInput.Neutral(0);
            CurrentP1Input = TickInput.Neutral(0);
            CurrentP2Input = TickInput.Neutral(0);
            _remoteAckTick = 0;
            _latestHashTick = -1;
            _latestStateHash = 0;
            _localSnapshots.Clear();
            _remoteHashes.Clear();
            _stallCount = 0;
            _lastStallLogTimestamp = Stopwatch.GetTimestamp();
            _targetReachedLogged = false;

            // Pre-populate neutral inputs for initial delay window [0 .. DelayFrames - 1]
            for (int t = 0; t < DelayFrames; t++)
            {
                TickInput neutral = TickInput.Neutral(t);
                _p1Inputs[t] = neutral;
                _p2Inputs[t] = neutral;
            }
            _latestLocalSampledTick = DelayFrames - 1;

            IsSeedLocked = true;
            DeterministicRandom.Shared.Reset(MatchSeed);
            DeterministicRandom.Visual.Reset(MatchSeed ^ 0x5A5A5A5A);
        }

        public void PumpNetworkAndKeepalive()
        {
            if (_disposed)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double sincePingMs = (now - _lastPingSentTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (sincePingMs >= LoadingKeepaliveMs)
            {
                SendPing();
            }

            PumpNetwork();
        }

        public void PumpNetwork()
        {
            if (_disposed)
            {
                return;
            }

            _transport.FlushPendingSends();

            // Periodic RTT ping once connected
            if (_handshakeComplete && !_inBarrierWait && !IsPeerDisconnected)
            {
                long now = Stopwatch.GetTimestamp();
                double sincePingMs = (now - _lastPingSentTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (sincePingMs >= PingIntervalMs)
                {
                    SendPing();
                }
            }

            int len;
            while ((len = _transport.Receive(_recvBuf)) > 0)
            {
                if (!PacketCodec.TryPeekType(_recvBuf, len, out PacketType type))
                {
                    continue;
                }

                if (type == PacketType.Disconnect)
                {
                    if (PacketCodec.TryReadDisconnect(_recvBuf, len, out DisconnectPacket disc) &&
                        disc.PeerId != _config.LocalPeerId)
                    {
                        if (!IsPeerDisconnected)
                        {
                            IsPeerDisconnected = true;
                            DisconnectReason = "Opponent left the match";
                            PeerLogger.Error($"Received graceful Disconnect packet from remote peer (Reason={disc.Reason}).");
                        }
                    }
                    continue;
                }

                if (type == PacketType.Ping || type == PacketType.Pong)
                {
                    if (PacketCodec.TryReadPing(_recvBuf, len, out PingPacket ping) &&
                        ping.PeerId != _config.LocalPeerId)
                    {
                        _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
                        if (type == PacketType.Ping)
                        {
                            var pong = new PingPacket
                            {
                                Type = PacketType.Pong,
                                PeerId = _config.LocalPeerId,
                                Sequence = ping.Sequence,
                                TimestampTicks = ping.TimestampTicks
                            };
                            int n = PacketCodec.WritePing(_sendBuf, in pong);
                            _transport.Send(_sendBuf, n);
                        }
                        else
                        {
                            long nowTicks = Stopwatch.GetTimestamp();
                            double sampleMs = (nowTicks - ping.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
                            if (sampleMs >= 0.0 && sampleMs < 10000.0)
                            {
                                RttMs = _hasRttSample ? (RttMs * 0.7 + sampleMs * 0.3) : sampleMs;
                                _hasRttSample = true;
                            }
                        }
                    }
                    continue;
                }

                if (type == PacketType.Hello || type == PacketType.HelloAck)
                {
                    if (PacketCodec.TryReadHandshake(_recvBuf, len, out HandshakePacket hs) &&
                        hs.PeerId != _config.LocalPeerId)
                    {
                        _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
                        _remoteSeen = true;

                        // Only match handshake packets for the current barrier generation
                        if (hs.BarrierId == _barrierId)
                        {
                            if (hs.ReadyFlag != 0)
                            {
                                _remoteReady = true;
                            }

                            // Peer A is authoritative for (MatchSeed, DelayFrames)
                            if (!_config.IsPeerA && hs.PeerId == 0)
                            {
                                MatchSeed = hs.MatchSeed;
                                DelayFrames = Math.Max(1, Math.Min(15, (int)hs.DelayFrames));
                            }

                            if (_localReady && _remoteReady)
                            {
                                _handshakeComplete = true;
                            }

                            if (type == PacketType.Hello)
                            {
                                SendHandshake(PacketType.HelloAck);
                            }
                        }
                        else if (!_inBarrierWait && hs.BarrierId == (byte)((_barrierId + 1) & 0xFF))
                        {
                            // Remote already reached the next World.BeginWorld barrier slightly ahead of us;
                            // keep alive, we will meet them there in a moment.
                        }
                    }
                }
                else if (type == PacketType.InputBundle)
                {
                    if (PacketCodec.TryReadInputBundle(_recvBuf, len, out InputBundlePacket bundle) &&
                        bundle.PeerId != _config.LocalPeerId)
                    {
                        _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();

                        // While waiting at a World.BeginWorld barrier, ignore stale InputBundles from previous screen
                        if (_inBarrierWait)
                        {
                            continue;
                        }

                        _remoteSeen = true;
                        _remoteReady = true;
                        _handshakeComplete = true;

                        if (bundle.AckTick > _remoteAckTick)
                        {
                            _remoteAckTick = bundle.AckTick;
                        }

                        Dictionary<int, TickInput> remoteMap = bundle.PeerId == 0 ? _p1Inputs : _p2Inputs;
                        for (int i = 0; i < bundle.Count; i++)
                        {
                            TickInput entry = bundle.GetEntry(i);
                            if (entry.Tick >= CurrentTick && !remoteMap.ContainsKey(entry.Tick))
                            {
                                remoteMap[entry.Tick] = entry;
                            }
                        }

                        // Live hash comparison during active Rite match
                        if (IsMatchActive && bundle.LatestHashTick >= 0)
                        {
                            RecordAndVerifyRemoteHash(bundle.LatestHashTick, bundle.LatestStateHash);
                        }

                        // Targeted recovery bundle if remote fell behind our rolling 4-tick window
                        if (bundle.AckTick <= _latestLocalSampledTick - 4 && bundle.AckTick >= 0)
                        {
                            SendInputBundleEndingAt(Math.Min(_latestLocalSampledTick, bundle.AckTick + 3));
                        }
                    }
                }
            }
        }

        public void ResetDisconnectTimer()
        {
            _lastRemotePacketTimestamp = Stopwatch.GetTimestamp();
        }

        public bool CheckDisconnectTimeout()
        {
            if (_disposed || IsPeerDisconnected || !IsOnlineLobbySession || !_handshakeComplete || IsLoadingMap || _inBarrierWait)
            {
                return IsPeerDisconnected;
            }

            long now = Stopwatch.GetTimestamp();
            double silentMs = (now - _lastRemotePacketTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (silentMs >= DisconnectTimeoutMs)
            {
                IsPeerDisconnected = true;
                DisconnectReason = string.Format(System.Globalization.CultureInfo.InvariantCulture, "No packets received for {0:F1}s", silentMs / 1000.0);
                PeerLogger.Error($"[DISCONNECT] Peer timed out at Tick={CurrentTick}: {DisconnectReason}");
            }

            return IsPeerDisconnected;
        }

        /// <summary>
        /// Attempts to gate and begin CurrentTick. Returns false (stalling simulation) if remote input has not arrived.
        /// </summary>
        public bool TryBeginTick()
        {
            PumpNetwork();
            if (CheckDisconnectTimeout())
            {
                return false;
            }

            // Sample local input for CurrentTick + DelayFrames if not already sampled
            int sampleTick = CurrentTick + DelayFrames;
            Dictionary<int, TickInput> localMap = _config.IsPeerA ? _p1Inputs : _p2Inputs;

            if (sampleTick > _latestLocalSampledTick)
            {
                TickInput sampled = SampleLocalInput(sampleTick);
                localMap[sampleTick] = sampled;
                _latestLocalSampledTick = sampleTick;
                SendInputBundleEndingAt(_latestLocalSampledTick);
            }

            bool hasP1 = _p1Inputs.TryGetValue(CurrentTick, out TickInput p1);
            bool hasP2 = _p2Inputs.TryGetValue(CurrentTick, out TickInput p2);

            if (!hasP1 || !hasP2)
            {
                _stallCount++;
                long now = Stopwatch.GetTimestamp();
                double elapsedMs = (now - _lastSendTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs >= RetransmitIntervalMs)
                {
                    SendInputBundleEndingAt(_latestLocalSampledTick);
                    if (_remoteAckTick <= _latestLocalSampledTick - 4 && _remoteAckTick >= 0)
                    {
                        SendInputBundleEndingAt(Math.Min(_latestLocalSampledTick, _remoteAckTick + 3));
                    }
                    _transport.FlushPendingSends();
                }

                double stallLogMs = (now - _lastStallLogTimestamp) * 1000.0 / Stopwatch.Frequency;
                if (stallLogMs >= 2000.0)
                {
                    _lastStallLogTimestamp = now;
                    if (_transport is LocalUdpTransport udp)
                    {
                        PeerLogger.Info(
                            $"[STALL] Tick={CurrentTick} hasP1={hasP1} hasP2={hasP2} latestLocal={_latestLocalSampledTick} remoteAck={_remoteAckTick} stalls={_stallCount} sent={udp.PacketsSent} dropped={udp.PacketsDropped} recv={udp.PacketsReceived} queued={udp.PendingSendCount}");
                    }
                    else if (_transport is StunUdpTransport stun)
                    {
                        PeerLogger.Info(
                            $"[STALL] Tick={CurrentTick} hasP1={hasP1} hasP2={hasP2} latestLocal={_latestLocalSampledTick} remoteAck={_remoteAckTick} stalls={_stallCount} state={stun.State} remote={stun.LockedRemoteEndPoint} sent={stun.PacketsSent} recv={stun.PacketsReceived}");
                    }
                }
                return false;
            }

            CurrentP1Input = p1;
            CurrentP2Input = p2;
            return true;
        }

        public void EndTick()
        {
            int completedTick = CurrentTick;

            if (IsMatchActive && completedTick % HashIntervalTicks == 0)
            {
                StateSnapshot snap = _hasher.CaptureAndLog(completedTick);
                _latestHashTick = snap.Tick;
                _latestStateHash = snap.StateHash;
                _localSnapshots[snap.Tick] = snap;

                if (_remoteHashes.TryGetValue(snap.Tick, out uint remoteHash))
                {
                    CompareHashes(snap, remoteHash);
                }

                if (completedTick % 300 == 0 || (_config.TargetTicks > 0 && completedTick == _config.TargetTicks))
                {
                    PeerLogger.Info(
                        $"[Tick={snap.Tick}] Hash={snap.StateHash:X8} Orb=({snap.OrbXBits},{snap.OrbYBits}) PyreHP=({snap.LeftPyreHP},{snap.RightPyreHP}) RNG={snap.RngState} RTT={RttMs:F0}ms Delay={DelayFrames}f Stalls={_stallCount}");
                }

                if (_config.TargetTicks > 0 && completedTick >= _config.TargetTicks && !_targetReachedLogged)
                {
                    _targetReachedLogged = true;
                    PeerLogger.Info($"Reached TargetTicks={_config.TargetTicks} (FinalHash={snap.StateHash:X8}, Stalls={_stallCount}).");
                }

                // Prune old snapshots beyond 40 checkpoints
                if (_localSnapshots.Count > 40)
                {
                    int cutoff = completedTick - HashIntervalTicks * 32;
                    PruneSnapshotsOlderThan(cutoff);
                }
            }

            PreviousP1Input = CurrentP1Input;
            PreviousP2Input = CurrentP2Input;
            CurrentTick++;

            // Prune old inputs far behind both local CurrentTick and remote AckTick
            int pruneBelow = Math.Min(CurrentTick, _remoteAckTick) - 32;
            if (pruneBelow > 0 && (CurrentTick & 31) == 0)
            {
                PruneOlderThan(_p1Inputs, pruneBelow);
                PruneOlderThan(_p2Inputs, pruneBelow);
            }
        }

        private void RecordAndVerifyRemoteHash(int hashTick, uint remoteHash)
        {
            if (!_remoteHashes.ContainsKey(hashTick))
            {
                _remoteHashes[hashTick] = remoteHash;
            }

            if (_localSnapshots.TryGetValue(hashTick, out StateSnapshot localSnap))
            {
                CompareHashes(localSnap, remoteHash);
            }
        }

        private void CompareHashes(StateSnapshot localSnap, uint remoteHash)
        {
            if (localSnap.StateHash == remoteHash || DesyncDetected)
            {
                return;
            }

            DesyncDetected = true;
            DesyncTick = localSnap.Tick;
            DesyncLocalHash = localSnap.StateHash;
            DesyncRemoteHash = remoteHash;

            PeerLogger.Error(
                $"[DESYNC] Live hash mismatch at Tick={localSnap.Tick}! Local={localSnap.StateHash:X8} Remote={remoteHash:X8} Orb=({localSnap.OrbXBits},{localSnap.OrbYBits}) PyreHP=({localSnap.LeftPyreHP},{localSnap.RightPyreHP}) RNG={localSnap.RngState}");

            DumpDesyncDiagnostics(localSnap, remoteHash);
        }

        private void DumpDesyncDiagnostics(StateSnapshot snap, uint remoteHash)
        {
            try
            {
                string logDir = !string.IsNullOrWhiteSpace(PeerLogger.LogFilePath)
                    ? Path.GetDirectoryName(PeerLogger.LogFilePath)
                    : AppDomain.CurrentDomain.BaseDirectory;
                if (string.IsNullOrEmpty(logDir))
                {
                    logDir = AppDomain.CurrentDomain.BaseDirectory;
                }

                string fileName = $"desync-dump-peer-{_config.Peer}-tick-{snap.Tick}-{DateTime.Now:yyyyMMdd-HHmmss}.log";
                string dumpPath = Path.Combine(logDir, fileName);

                var sb = new StringBuilder(2048);
                sb.AppendLine("=== PYRE P2P LIVE DESYNC DIAGNOSTIC DUMP ===");
                sb.AppendLine($"Timestamp:   {DateTime.Now:O}");
                sb.AppendLine($"Peer:        {_config.Peer} (LocalPeerId={_config.LocalPeerId})");
                sb.AppendLine($"DivergeTick: {snap.Tick}");
                sb.AppendLine($"LocalHash:   {snap.StateHash:X8}");
                sb.AppendLine($"RemoteHash:  {remoteHash:X8}");
                sb.AppendLine($"MatchSeed:   {MatchSeed}");
                sb.AppendLine($"DelayFrames: {DelayFrames}");
                sb.AppendLine($"RTT_ms:      {RttMs:F1}");
                sb.AppendLine($"OrbBits:     X={snap.OrbXBits} Y={snap.OrbYBits} VX={snap.OrbVXBits} VY={snap.OrbVYBits}");
                sb.AppendLine($"PyreHP:      Left={snap.LeftPyreHP} Right={snap.RightPyreHP}");
                sb.AppendLine($"RngState:    {snap.RngState}");
                sb.AppendLine($"Exiles:      {snap.ExileSummary}");
                sb.AppendLine();
                sb.AppendLine("--- Recent Local Checkpoints ---");
                var keys = new List<int>(_localSnapshots.Keys);
                keys.Sort();
                for (int i = Math.Max(0, keys.Count - 10); i < keys.Count; i++)
                {
                    int k = keys[i];
                    StateSnapshot s = _localSnapshots[k];
                    string rStr = _remoteHashes.TryGetValue(k, out uint rh) ? rh.ToString("X8") : "<pending>";
                    sb.AppendLine($"  Tick={k} Local={s.StateHash:X8} Remote={rStr} Pyre=({s.LeftPyreHP},{s.RightPyreHP}) RNG={s.RngState}");
                }

                if (!string.IsNullOrWhiteSpace(PeerLogger.LogFilePath) && File.Exists(PeerLogger.LogFilePath))
                {
                    sb.AppendLine();
                    sb.AppendLine("--- Peer Log Tail ---");
                    try
                    {
                        using (var fs = new FileStream(PeerLogger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var sr = new StreamReader(fs))
                        {
                            var lines = new Queue<string>(120);
                            string line;
                            while ((line = sr.ReadLine()) != null)
                            {
                                if (lines.Count >= 120) lines.Dequeue();
                                lines.Enqueue(line);
                            }
                            foreach (string l in lines)
                            {
                                sb.AppendLine(l);
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                File.WriteAllText(dumpPath, sb.ToString());
                DesyncDumpPath = dumpPath;
                PeerLogger.Error($"Wrote live desync dump to: {dumpPath}");
            }
            catch (Exception ex)
            {
                PeerLogger.Error("Failed writing desync dump: " + ex);
            }
        }

        private TickInput SampleLocalInput(int tick)
        {
            if (_config.ScriptedInput)
            {
                return ScriptedInputDriver.Generate(_config.LocalPeerId, tick);
            }

            // Live local player input sampling (keyboard + mouse + primary gamepad)
            KeyboardState kb = Keyboard.GetState();
            MouseState ms = Mouse.State;
            GamePadState gp = GamePad.GetState(ControllerIndex.One);

            Vector2 virtualCursor = Resolution.ScreenToVirtualCoordinates(ms.X, ms.Y);
            short cursorX = TickInput.QuantizeCursor(virtualCursor.X);
            short cursorY = TickInput.QuantizeCursor(virtualCursor.Y);

            bool onMenuScreen = false;
            try
            {
                ScreenManager sm = App.GetScreenManager();
                onMenuScreen = sm != null && sm.HasNonGameplayScreen();
            }
            catch
            {
            }

            float ax = 0f;
            float ay = 0f;

            if (kb.IsKeyDown(Keys.A) || kb.IsKeyDown(Keys.Left)) ax -= 1f;
            if (kb.IsKeyDown(Keys.D) || kb.IsKeyDown(Keys.Right)) ax += 1f;
            if (kb.IsKeyDown(Keys.W) || kb.IsKeyDown(Keys.Up)) ay += 1f;
            if (kb.IsKeyDown(Keys.S) || kb.IsKeyDown(Keys.Down)) ay -= 1f;

            if (gp.IsConnected)
            {
                Vector2 stick = gp.ThumbSticks.Left;
                if (stick.LengthSquared() > 0.04f)
                {
                    ax = stick.X;
                    ay = stick.Y;
                }
            }

            InputBits mask = InputBits.None;
            if (kb.IsKeyDown(Keys.W) || kb.IsKeyDown(Keys.Up) || gp.DPad.Up == ButtonState.Pressed) mask |= InputBits.Up;
            if (kb.IsKeyDown(Keys.S) || kb.IsKeyDown(Keys.Down) || gp.DPad.Down == ButtonState.Pressed) mask |= InputBits.Down;
            if (kb.IsKeyDown(Keys.A) || kb.IsKeyDown(Keys.Left) || gp.DPad.Left == ButtonState.Pressed) mask |= InputBits.Left;
            if (kb.IsKeyDown(Keys.D) || kb.IsKeyDown(Keys.Right) || gp.DPad.Right == ButtonState.Pressed) mask |= InputBits.Right;

            // Menu/Draft controls
            if (ms.LeftButton == ButtonState.Pressed || gp.Buttons.A == ButtonState.Pressed) mask |= InputBits.Select;
            if (ms.RightButton == ButtonState.Pressed) mask |= InputBits.AltSelect;
            if (kb.IsKeyDown(Keys.Back) || gp.Buttons.B == ButtonState.Pressed) mask |= InputBits.Cancel;
            if (kb.IsKeyDown(Keys.Enter)) mask |= InputBits.Confirm;
            if (kb.IsKeyDown(Keys.Q) || gp.Buttons.LeftShoulder == ButtonState.Pressed) mask |= InputBits.GuideBookLeft;
            if (kb.IsKeyDown(Keys.E) || gp.Buttons.RightShoulder == ButtonState.Pressed) mask |= InputBits.GuideBookRight;

            // Gameplay Rite controls
            if (kb.IsKeyDown(Keys.J) || (!onMenuScreen && ms.LeftButton == ButtonState.Pressed) || gp.Buttons.B == ButtonState.Pressed) mask |= InputBits.Cast;
            if (kb.IsKeyDown(Keys.Space) || gp.Buttons.X == ButtonState.Pressed) mask |= InputBits.Jump;
            if (kb.IsKeyDown(Keys.LeftShift) || gp.Triggers.Right > 0.5f) mask |= InputBits.Sprint;
            if (kb.IsKeyDown(Keys.K) || (!onMenuScreen && ms.RightButton == ButtonState.Pressed) || gp.Buttons.A == ButtonState.Pressed) mask |= InputBits.Pass;
            if (kb.IsKeyDown(Keys.Z) || kb.IsKeyDown(Keys.Q) || gp.Buttons.LeftShoulder == ButtonState.Pressed) mask |= InputBits.CycleLeft;
            if (kb.IsKeyDown(Keys.X) || kb.IsKeyDown(Keys.E) || gp.Buttons.RightShoulder == ButtonState.Pressed) mask |= InputBits.CycleRight;
            if (kb.IsKeyDown(Keys.T) || gp.Buttons.Y == ButtonState.Pressed) mask |= InputBits.Taunt;

            return new TickInput
            {
                Tick = tick,
                InputMask = (uint)mask,
                AxisX = TickInput.QuantizeAxis(ax),
                AxisY = TickInput.QuantizeAxis(ay),
                CursorX = cursorX,
                CursorY = cursorY
            };
        }

        private void SendHandshake(PacketType type)
        {
            var hs = new HandshakePacket
            {
                Type = type,
                PeerId = _config.LocalPeerId,
                MatchSeed = MatchSeed,
                DelayFrames = (byte)DelayFrames,
                ReadyFlag = (byte)(_localReady ? 1 : 0),
                BarrierId = _barrierId,
                MeasuredRttMs = (ushort)Math.Max(0, Math.Min(65535, (int)Math.Round(RttMs)))
            };
            int n = PacketCodec.WriteHandshake(_sendBuf, in hs);
            _transport.Send(_sendBuf, n);
            _lastSendTimestamp = Stopwatch.GetTimestamp();
        }

        private void SendPing()
        {
            var ping = new PingPacket
            {
                Type = PacketType.Ping,
                PeerId = _config.LocalPeerId,
                Sequence = ++_pingSeq,
                TimestampTicks = Stopwatch.GetTimestamp()
            };
            int n = PacketCodec.WritePing(_sendBuf, in ping);
            _transport.Send(_sendBuf, n);
            _lastPingSentTimestamp = ping.TimestampTicks;
        }

        public void SendGracefulDisconnect(byte reason = 1)
        {
            if (_disposed || _transport == null || !_transport.IsOpen)
            {
                return;
            }

            try
            {
                var disc = new DisconnectPacket
                {
                    PeerId = _config.LocalPeerId,
                    Reason = reason
                };
                int n = PacketCodec.WriteDisconnect(_sendBuf, in disc);
                for (int i = 0; i < 3; i++)
                {
                    _transport.Send(_sendBuf, n);
                }
                _transport.FlushPendingSends();
            }
            catch
            {
            }
        }

        private void SendInputBundleEndingAt(int endTick)
        {
            Dictionary<int, TickInput> localMap = _config.IsPeerA ? _p1Inputs : _p2Inputs;
            int startTick = Math.Max(0, endTick - 3);

            var bundle = new InputBundlePacket
            {
                PeerId = _config.LocalPeerId,
                AckTick = CurrentTick,
                LatestHashTick = IsMatchActive ? _latestHashTick : -1,
                LatestStateHash = IsMatchActive ? _latestStateHash : 0u,
                Count = 0
            };

            byte idx = 0;
            for (int t = startTick; t <= endTick && idx < 4; t++)
            {
                if (localMap.TryGetValue(t, out TickInput entry))
                {
                    switch (idx)
                    {
                        case 0: bundle.T0 = entry; break;
                        case 1: bundle.T1 = entry; break;
                        case 2: bundle.T2 = entry; break;
                        case 3: bundle.T3 = entry; break;
                    }
                    idx++;
                }
            }

            if (idx == 0)
            {
                return;
            }

            bundle.Count = idx;
            int n = PacketCodec.WriteInputBundle(_sendBuf, in bundle);
            _transport.Send(_sendBuf, n);
            _lastSendTimestamp = Stopwatch.GetTimestamp();
        }

        private static string BuildOnlineHashCsvPath(string logFilePath, string peer)
        {
            try
            {
                string dir = !string.IsNullOrWhiteSpace(logFilePath)
                    ? Path.GetDirectoryName(logFilePath)
                    : AppDomain.CurrentDomain.BaseDirectory;
                if (string.IsNullOrEmpty(dir))
                {
                    return null;
                }
                return Path.Combine(dir, $"online-hashes-peer-{peer}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            }
            catch
            {
                return null;
            }
        }

        private void PruneSnapshotsOlderThan(int cutoff)
        {
            var toRemove = new List<int>();
            foreach (int k in _localSnapshots.Keys)
            {
                if (k < cutoff) toRemove.Add(k);
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                _localSnapshots.Remove(toRemove[i]);
                _remoteHashes.Remove(toRemove[i]);
            }
        }

        private static void PruneOlderThan(Dictionary<int, TickInput> map, int minTick)
        {
            var toRemove = new List<int>();
            foreach (int k in map.Keys)
            {
                if (k < minTick)
                {
                    toRemove.Add(k);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                map.Remove(toRemove[i]);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            IsSimulationActive = false;
            IsMatchActive = false;
            IsSeedLocked = false;
            _hasher.Dispose();
            _transport.Dispose();
            if (Instance == this)
            {
                Instance = null;
            }
            PeerLogger.Info($"LockstepSession disposed cleanly (Peer={_config.Peer}).");
        }
    }
}
