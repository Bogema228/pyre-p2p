using System;

namespace PyreP2P.Mod.Net
{
    public enum PacketType : byte
    {
        Hello = 1,
        HelloAck = 2,
        InputBundle = 3,
        Ping = 4,
        Pong = 5,
        Disconnect = 6
    }

    public struct HandshakePacket
    {
        public PacketType Type;
        public byte PeerId;
        public int MatchSeed;
        public byte DelayFrames;
        public byte ReadyFlag;
        public byte BarrierId;
        public ushort MeasuredRttMs;
    }

    public struct PingPacket
    {
        public PacketType Type;
        public byte PeerId;
        public uint Sequence;
        public long TimestampTicks;
    }

    public struct DisconnectPacket
    {
        public byte PeerId;
        public byte Reason;
    }

    public struct InputBundlePacket
    {
        public byte PeerId;
        public int AckTick;          // Next tick this peer needs from remote
        public int LatestHashTick;
        public uint LatestStateHash;
        public byte Count;           // 1..4 redundant ticks
        public TickInput T0;
        public TickInput T1;
        public TickInput T2;
        public TickInput T3;

        public TickInput GetEntry(int index)
        {
            switch (index)
            {
                case 0: return T0;
                case 1: return T1;
                case 2: return T2;
                case 3: return T3;
                default: throw new ArgumentOutOfRangeException(nameof(index));
            }
        }
    }

    public static class PacketCodec
    {
        private const byte Magic0 = (byte)'P';
        private const byte Magic1 = (byte)'Y';
        private const byte ProtocolVersion = 2;

        public const int MaxPacketSize = 128;

        public static int WriteHandshake(byte[] buf, in HandshakePacket pkt)
        {
            int o = 0;
            buf[o++] = Magic0;
            buf[o++] = Magic1;
            buf[o++] = ProtocolVersion;
            buf[o++] = (byte)pkt.Type;
            buf[o++] = pkt.PeerId;
            WriteInt32(buf, ref o, pkt.MatchSeed);
            buf[o++] = pkt.DelayFrames;
            buf[o++] = pkt.ReadyFlag;
            buf[o++] = pkt.BarrierId;
            WriteUInt16(buf, ref o, pkt.MeasuredRttMs);
            return o; // 14 bytes
        }

        public static int WritePing(byte[] buf, in PingPacket pkt)
        {
            int o = 0;
            buf[o++] = Magic0;
            buf[o++] = Magic1;
            buf[o++] = ProtocolVersion;
            buf[o++] = (byte)pkt.Type;
            buf[o++] = pkt.PeerId;
            WriteUInt32(buf, ref o, pkt.Sequence);
            WriteInt64(buf, ref o, pkt.TimestampTicks);
            return o; // 17 bytes
        }

        public static int WriteDisconnect(byte[] buf, in DisconnectPacket pkt)
        {
            int o = 0;
            buf[o++] = Magic0;
            buf[o++] = Magic1;
            buf[o++] = ProtocolVersion;
            buf[o++] = (byte)PacketType.Disconnect;
            buf[o++] = pkt.PeerId;
            buf[o++] = pkt.Reason;
            return o; // 6 bytes
        }

        public static int WriteInputBundle(byte[] buf, in InputBundlePacket pkt)
        {
            int o = 0;
            buf[o++] = Magic0;
            buf[o++] = Magic1;
            buf[o++] = ProtocolVersion;
            buf[o++] = (byte)PacketType.InputBundle;
            buf[o++] = pkt.PeerId;
            WriteInt32(buf, ref o, pkt.AckTick);
            WriteInt32(buf, ref o, pkt.LatestHashTick);
            WriteUInt32(buf, ref o, pkt.LatestStateHash);
            buf[o++] = pkt.Count;

            for (int i = 0; i < pkt.Count; i++)
            {
                TickInput entry = pkt.GetEntry(i);
                WriteInt32(buf, ref o, entry.Tick);
                WriteUInt32(buf, ref o, entry.InputMask);
                WriteInt16(buf, ref o, entry.AxisX);
                WriteInt16(buf, ref o, entry.AxisY);
                WriteInt16(buf, ref o, entry.CursorX);
                WriteInt16(buf, ref o, entry.CursorY);
            }

            return o; // 18 + Count * 16 (max 82 bytes)
        }

        public static bool TryPeekType(byte[] buf, int length, out PacketType type)
        {
            type = 0;
            if (length < 4 || buf[0] != Magic0 || buf[1] != Magic1 || buf[2] != ProtocolVersion)
            {
                return false;
            }
            type = (PacketType)buf[3];
            return true;
        }

        public static bool TryReadHandshake(byte[] buf, int length, out HandshakePacket pkt)
        {
            pkt = default;
            if (length < 14 || !TryPeekType(buf, length, out PacketType type))
            {
                return false;
            }
            if (type != PacketType.Hello && type != PacketType.HelloAck)
            {
                return false;
            }

            int o = 4;
            pkt.Type = type;
            pkt.PeerId = buf[o++];
            pkt.MatchSeed = ReadInt32(buf, ref o);
            pkt.DelayFrames = buf[o++];
            pkt.ReadyFlag = buf[o++];
            pkt.BarrierId = buf[o++];
            pkt.MeasuredRttMs = ReadUInt16(buf, ref o);
            return true;
        }

        public static bool TryReadPing(byte[] buf, int length, out PingPacket pkt)
        {
            pkt = default;
            if (length < 17 || !TryPeekType(buf, length, out PacketType type))
            {
                return false;
            }
            if (type != PacketType.Ping && type != PacketType.Pong)
            {
                return false;
            }

            int o = 4;
            pkt.Type = type;
            pkt.PeerId = buf[o++];
            pkt.Sequence = ReadUInt32(buf, ref o);
            pkt.TimestampTicks = ReadInt64(buf, ref o);
            return true;
        }

        public static bool TryReadDisconnect(byte[] buf, int length, out DisconnectPacket pkt)
        {
            pkt = default;
            if (length < 6 || !TryPeekType(buf, length, out PacketType type) || type != PacketType.Disconnect)
            {
                return false;
            }

            pkt.PeerId = buf[4];
            pkt.Reason = buf[5];
            return true;
        }

        public static bool TryReadInputBundle(byte[] buf, int length, out InputBundlePacket pkt)
        {
            pkt = default;
            if (length < 18 || !TryPeekType(buf, length, out PacketType type) || type != PacketType.InputBundle)
            {
                return false;
            }

            int o = 4;
            pkt.PeerId = buf[o++];
            pkt.AckTick = ReadInt32(buf, ref o);
            pkt.LatestHashTick = ReadInt32(buf, ref o);
            pkt.LatestStateHash = ReadUInt32(buf, ref o);
            pkt.Count = buf[o++];

            if (pkt.Count == 0 || pkt.Count > 4)
            {
                return false;
            }

            if (length < 18 + pkt.Count * 16)
            {
                return false;
            }

            for (int i = 0; i < pkt.Count; i++)
            {
                var entry = new TickInput
                {
                    Tick = ReadInt32(buf, ref o),
                    InputMask = ReadUInt32(buf, ref o),
                    AxisX = ReadInt16(buf, ref o),
                    AxisY = ReadInt16(buf, ref o),
                    CursorX = ReadInt16(buf, ref o),
                    CursorY = ReadInt16(buf, ref o)
                };
                switch (i)
                {
                    case 0: pkt.T0 = entry; break;
                    case 1: pkt.T1 = entry; break;
                    case 2: pkt.T2 = entry; break;
                    case 3: pkt.T3 = entry; break;
                }
            }

            return true;
        }

        private static void WriteUInt16(byte[] buf, ref int o, ushort v)
        {
            buf[o++] = (byte)(v & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteInt16(byte[] buf, ref int o, short v)
        {
            buf[o++] = (byte)(v & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteInt32(byte[] buf, ref int o, int v)
        {
            buf[o++] = (byte)(v & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
            buf[o++] = (byte)((v >> 16) & 0xFF);
            buf[o++] = (byte)((v >> 24) & 0xFF);
        }

        private static void WriteUInt32(byte[] buf, ref int o, uint v)
        {
            buf[o++] = (byte)(v & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
            buf[o++] = (byte)((v >> 16) & 0xFF);
            buf[o++] = (byte)((v >> 24) & 0xFF);
        }

        private static void WriteInt64(byte[] buf, ref int o, long v)
        {
            WriteInt32(buf, ref o, (int)(v & 0xFFFFFFFFL));
            WriteInt32(buf, ref o, (int)((v >> 32) & 0xFFFFFFFFL));
        }

        private static ushort ReadUInt16(byte[] buf, ref int o)
        {
            int v = buf[o] | (buf[o + 1] << 8);
            o += 2;
            return (ushort)v;
        }

        private static short ReadInt16(byte[] buf, ref int o)
        {
            int v = buf[o] | (buf[o + 1] << 8);
            o += 2;
            return (short)v;
        }

        private static int ReadInt32(byte[] buf, ref int o)
        {
            int v = buf[o] | (buf[o + 1] << 8) | (buf[o + 2] << 16) | (buf[o + 3] << 24);
            o += 4;
            return v;
        }

        private static uint ReadUInt32(byte[] buf, ref int o)
        {
            uint v = (uint)(buf[o] | (buf[o + 1] << 8) | (buf[o + 2] << 16) | (buf[o + 3] << 24));
            o += 4;
            return v;
        }

        private static long ReadInt64(byte[] buf, ref int o)
        {
            uint lo = ReadUInt32(buf, ref o);
            uint hi = ReadUInt32(buf, ref o);
            return (long)(((ulong)hi << 32) | lo);
        }
    }
}
