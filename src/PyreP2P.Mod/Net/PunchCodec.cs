using System;
using System.Collections.Generic;
using System.Net;

namespace PyreP2P.Mod.Net
{
    public enum PunchState
    {
        Unstarted,
        DiscoveringStun,
        WaitingForRemoteToken,
        Punching,
        Connected,
        TimedOut,
        Closed
    }

    public enum PunchCandidateTag : byte
    {
        Unknown       = 0,
        PublicIPv4    = 1,
        LanIPv4       = 2,
        IPv6          = 3,
        PeerReflexive = 4,
        Direct        = 5
    }

    public struct PunchCandidate
    {
        public IPEndPoint EndPoint;
        public PunchCandidateTag Tag;

        public PunchCandidate(IPEndPoint endPoint, PunchCandidateTag tag)
        {
            EndPoint = endPoint;
            Tag = tag;
        }
    }

    public struct PunchPacket
    {
        public bool IsAck;
        public uint SenderSessionId;
        public uint TargetSessionId;
        public PunchCandidateTag CandidateTag;
    }

    /// <summary>
    /// Binary codec for lightweight 13-byte UDP hole-punching packets (Punch = 10, PunchAck = 11).
    /// Shares magic 'P','Y' + version 1 with PacketCodec using disjoint PacketType values.
    /// </summary>
    public static class PunchCodec
    {
        public const byte Magic0 = (byte)'P';
        public const byte Magic1 = (byte)'Y';
        public const byte ProtocolVersion = 1;
        public const byte PacketTypePunch = 10;
        public const byte PacketTypePunchAck = 11;
        public const int PacketLength = 13;

        public static int Write(byte[] buf, in PunchPacket pkt)
        {
            int o = 0;
            buf[o++] = Magic0;
            buf[o++] = Magic1;
            buf[o++] = ProtocolVersion;
            buf[o++] = pkt.IsAck ? PacketTypePunchAck : PacketTypePunch;
            WriteUInt32LE(buf, ref o, pkt.SenderSessionId);
            WriteUInt32LE(buf, ref o, pkt.TargetSessionId);
            buf[o++] = (byte)pkt.CandidateTag;
            return o;
        }

        public static bool TryRead(byte[] buf, int length, out PunchPacket pkt)
        {
            pkt = default;
            if (buf == null || length < PacketLength)
            {
                return false;
            }
            if (buf[0] != Magic0 || buf[1] != Magic1 || buf[2] != ProtocolVersion)
            {
                return false;
            }
            byte type = buf[3];
            if (type != PacketTypePunch && type != PacketTypePunchAck)
            {
                return false;
            }

            int o = 4;
            pkt.IsAck = (type == PacketTypePunchAck);
            pkt.SenderSessionId = ReadUInt32LE(buf, ref o);
            pkt.TargetSessionId = ReadUInt32LE(buf, ref o);
            pkt.CandidateTag = (PunchCandidateTag)buf[o];
            return true;
        }

        private static void WriteUInt32LE(byte[] buf, ref int o, uint v)
        {
            buf[o++] = (byte)(v & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
            buf[o++] = (byte)((v >> 16) & 0xFF);
            buf[o++] = (byte)((v >> 24) & 0xFF);
        }

        private static uint ReadUInt32LE(byte[] buf, ref int o)
        {
            uint v = (uint)(buf[o] | (buf[o + 1] << 8) | (buf[o + 2] << 16) | (buf[o + 3] << 24));
            o += 4;
            return v;
        }
    }

    /// <summary>
    /// Pure, socket-independent state machine governing NAT keepalive cadence, 200ms simultaneous
    /// hole-punching, 60s timeout, endpoint locking on first valid PunchAck, and deterministic role resolution.
    /// </summary>
    public sealed class PunchStateMachine
    {
        public const long PunchIntervalMs = 200;
        public const long PunchTimeoutMs = 60000;
        public const long KeepaliveIntervalMs = 15000;

        private readonly List<PunchCandidate> _candidates = new List<PunchCandidate>(4);
        private long _punchStartMs;
        private long _lastPunchSendMs = long.MinValue;
        private long _lastKeepaliveMs = long.MinValue;
        private IPEndPoint _lastValidPunchSender;

        public uint LocalSessionId { get; }
        public uint RemoteSessionId { get; private set; }
        public PunchState State { get; private set; } = PunchState.Unstarted;
        public IPEndPoint LockedRemoteEndPoint { get; private set; }
        public PunchCandidateTag LockedCandidateTag { get; private set; } = PunchCandidateTag.Unknown;
        public IReadOnlyList<PunchCandidate> Candidates => _candidates;

        public PunchStateMachine(uint localSessionId)
        {
            LocalSessionId = localSessionId;
        }

        public void MarkWaitingForToken(long nowMs)
        {
            State = PunchState.WaitingForRemoteToken;
            _lastKeepaliveMs = nowMs;
        }

        public void BeginPunching(uint remoteSessionId, IEnumerable<PunchCandidate> candidates, long nowMs)
        {
            if (candidates == null)
            {
                throw new ArgumentNullException(nameof(candidates));
            }

            RemoteSessionId = remoteSessionId;
            _candidates.Clear();
            foreach (PunchCandidate c in candidates)
            {
                if (c.EndPoint != null)
                {
                    AddCandidateIfMissing(NormalizeEndPoint(c.EndPoint), c.Tag);
                }
            }

            if (_candidates.Count == 0)
            {
                throw new ArgumentException("At least one remote candidate endpoint is required.", nameof(candidates));
            }

            State = PunchState.Punching;
            _punchStartMs = nowMs;
            _lastPunchSendMs = long.MinValue;
            _lastValidPunchSender = null;
            LockedRemoteEndPoint = null;
            LockedCandidateTag = PunchCandidateTag.Unknown;
        }

        public void ConnectDirect(IPEndPoint directEndPoint)
        {
            if (directEndPoint == null)
            {
                throw new ArgumentNullException(nameof(directEndPoint));
            }

            LockedRemoteEndPoint = NormalizeEndPoint(directEndPoint);
            LockedCandidateTag = PunchCandidateTag.Direct;
            State = PunchState.Connected;
        }

        public void MarkClosed()
        {
            State = PunchState.Closed;
        }

        public bool ShouldSendKeepalive(long nowMs)
        {
            if (State != PunchState.WaitingForRemoteToken && State != PunchState.Punching)
            {
                return false;
            }
            if (_lastKeepaliveMs == long.MinValue || (nowMs - _lastKeepaliveMs) >= KeepaliveIntervalMs)
            {
                _lastKeepaliveMs = nowMs;
                return true;
            }
            return false;
        }

        public bool ShouldSendPunch(long nowMs)
        {
            if (State != PunchState.Punching)
            {
                return false;
            }
            if ((nowMs - _punchStartMs) >= PunchTimeoutMs)
            {
                State = PunchState.TimedOut;
                return false;
            }
            if (_lastPunchSendMs == long.MinValue || (nowMs - _lastPunchSendMs) >= PunchIntervalMs)
            {
                _lastPunchSendMs = nowMs;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Processes an incoming UDP datagram and decides whether to emit a PunchAck, lock onto the sender,
        /// and/or forward the packet to the upper lockstep layer.
        /// </summary>
        public void OnPacketReceived(
            byte[] data,
            int length,
            IPEndPoint rawSender,
            out bool sendPunchAck,
            out IPEndPoint ackTarget,
            out PunchCandidateTag ackTag,
            out bool passToGame)
        {
            sendPunchAck = false;
            ackTarget = null;
            ackTag = PunchCandidateTag.Unknown;
            passToGame = false;

            if (data == null || length <= 0 || rawSender == null)
            {
                return;
            }

            IPEndPoint sender = NormalizeEndPoint(rawSender);

            // Consume STUN responses (e.g. from 15s NAT keepalives) silently
            if (StunClient.IsStunPacket(data, length))
            {
                return;
            }

            // Handle Punch / PunchAck packets
            if (PunchCodec.TryRead(data, length, out PunchPacket punch))
            {
                if (State != PunchState.Punching && State != PunchState.Connected)
                {
                    return;
                }

                // Strictly verify both session IDs to reject stray internet UDP traffic
                if (punch.SenderSessionId != RemoteSessionId || punch.TargetSessionId != LocalSessionId)
                {
                    return;
                }

                if (!punch.IsAck)
                {
                    // Valid Punch from remote peer -> add peer-reflexive endpoint and reply with PunchAck
                    AddCandidateIfMissing(sender, PunchCandidateTag.PeerReflexive);
                    _lastValidPunchSender = sender;
                    sendPunchAck = true;
                    ackTarget = sender;
                    ackTag = ResolveCandidateTag(sender, punch.CandidateTag);
                    return;
                }
                else
                {
                    // Valid PunchAck from remote peer -> lock onto this endpoint if not yet connected
                    if (State == PunchState.Punching)
                    {
                        LockedRemoteEndPoint = sender;
                        LockedCandidateTag = ResolveCandidateTag(sender, punch.CandidateTag);
                        State = PunchState.Connected;
                        // Emit a final PunchAck back so remote also transitions cleanly if our earlier ACK dropped
                        sendPunchAck = true;
                        ackTarget = sender;
                        ackTag = LockedCandidateTag;
                    }
                    return;
                }
            }

            // Handle upper-layer lockstep game packets (Hello / HelloAck / InputBundle)
            if (PacketCodec.TryPeekType(data, length, out PacketType gameType) &&
                (gameType == PacketType.Hello || gameType == PacketType.HelloAck || gameType == PacketType.InputBundle))
            {
                if (State == PunchState.Connected)
                {
                    if (EndpointsEqual(sender, LockedRemoteEndPoint))
                    {
                        passToGame = true;
                    }
                    return;
                }

                if (State == PunchState.Punching)
                {
                    // If remote already locked on our PunchAck and transitioned to sending Hello, lock on immediately
                    // provided the sender matches a known candidate or previously authenticated Punch sender.
                    bool known = (_lastValidPunchSender != null && EndpointsEqual(sender, _lastValidPunchSender)) ||
                                 HasCandidate(sender);
                    if (known)
                    {
                        LockedRemoteEndPoint = sender;
                        LockedCandidateTag = ResolveCandidateTag(sender, PunchCandidateTag.PeerReflexive);
                        State = PunchState.Connected;
                        sendPunchAck = true;
                        ackTarget = sender;
                        ackTag = LockedCandidateTag;
                        passToGame = true;
                    }
                }
            }
        }

        /// <summary>
        /// Deterministically assigns Peer A (P1 / Host) vs Peer B (P2 / Client).
        /// Explicit CLI role overrides first; then Host/Join hint in token; then lowest sessionId wins P1.
        /// </summary>
        public static bool ResolveIsPeerA(
            uint localSessionId,
            uint remoteSessionId,
            bool? explicitIsPeerA,
            bool localIsHostHint,
            bool remoteIsHostHint)
        {
            if (explicitIsPeerA.HasValue)
            {
                return explicitIsPeerA.Value;
            }
            if (localIsHostHint != remoteIsHostHint)
            {
                return localIsHostHint;
            }
            return localSessionId < remoteSessionId;
        }

        private void AddCandidateIfMissing(IPEndPoint ep, PunchCandidateTag tag)
        {
            if (!HasCandidate(ep))
            {
                _candidates.Add(new PunchCandidate(ep, tag));
            }
        }

        private bool HasCandidate(IPEndPoint ep)
        {
            for (int i = 0; i < _candidates.Count; i++)
            {
                if (EndpointsEqual(_candidates[i].EndPoint, ep))
                {
                    return true;
                }
            }
            return false;
        }

        private PunchCandidateTag ResolveCandidateTag(IPEndPoint ep, PunchCandidateTag fallback)
        {
            for (int i = 0; i < _candidates.Count; i++)
            {
                if (EndpointsEqual(_candidates[i].EndPoint, ep))
                {
                    return _candidates[i].Tag;
                }
            }
            return fallback;
        }

        public static IPEndPoint NormalizeEndPoint(IPEndPoint ep)
        {
            if (ep == null)
            {
                return null;
            }
            if (ep.Address.IsIPv4MappedToIPv6)
            {
                return new IPEndPoint(ep.Address.MapToIPv4(), ep.Port);
            }
            return ep;
        }

        public static bool EndpointsEqual(IPEndPoint a, IPEndPoint b)
        {
            if (a == null || b == null)
            {
                return false;
            }
            return a.Port == b.Port && a.Address.Equals(b.Address);
        }
    }
}
