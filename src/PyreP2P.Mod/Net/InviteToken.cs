using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PyreP2P.Mod.Net
{
    public sealed class InvitePayload
    {
        public const byte CurrentVersion = 1;

        public byte Version { get; set; } = CurrentVersion;
        public uint SessionId { get; set; }
        public IPEndPoint PublicIPv4 { get; set; }
        public IPEndPoint LanIPv4 { get; set; }
        public IPEndPoint IPv6 { get; set; }
        public bool IsHostHint { get; set; }
    }

    /// <summary>
    /// Compact Base32 invite token codec (e.g., PYRE-XXXX-XXXX-XXXX-XXXX-...) with CRC-16/CCITT-FALSE checksum.
    /// Packs version + flags + 32-bit sessionId + public IPv4:port + LAN IPv4:port + optional IPv6:port.
    /// </summary>
    public static class InviteToken
    {
        private const string Prefix = "PYRE";
        private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        private const byte FlagHasPublicIPv4 = 1 << 0;
        private const byte FlagHasLanIPv4    = 1 << 1;
        private const byte FlagHasIPv6       = 1 << 2;
        private const byte FlagIsHostHint    = 1 << 3;

        public static string Encode(InvitePayload payload)
        {
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }
            if (payload.Version == 0 || payload.Version > 15)
            {
                throw new ArgumentOutOfRangeException(nameof(payload), "Version must be in [1..15].");
            }

            byte flags = 0;
            int bodySize = 1 + 4; // header + sessionId

            if (payload.PublicIPv4 != null)
            {
                ValidateIPv4(payload.PublicIPv4, nameof(payload.PublicIPv4));
                flags |= FlagHasPublicIPv4;
                bodySize += 6;
            }
            if (payload.LanIPv4 != null)
            {
                ValidateIPv4(payload.LanIPv4, nameof(payload.LanIPv4));
                flags |= FlagHasLanIPv4;
                bodySize += 6;
            }
            if (payload.IPv6 != null)
            {
                ValidateIPv6(payload.IPv6, nameof(payload.IPv6));
                flags |= FlagHasIPv6;
                bodySize += 18;
            }
            if (payload.IsHostHint)
            {
                flags |= FlagIsHostHint;
            }

            byte[] raw = new byte[bodySize + 2]; // +2 for CRC-16
            int o = 0;
            raw[o++] = (byte)((payload.Version << 4) | (flags & 0x0F));
            WriteUInt32BE(raw, ref o, payload.SessionId);

            if (payload.PublicIPv4 != null)
            {
                WriteIPv4EndPoint(raw, ref o, payload.PublicIPv4);
            }
            if (payload.LanIPv4 != null)
            {
                WriteIPv4EndPoint(raw, ref o, payload.LanIPv4);
            }
            if (payload.IPv6 != null)
            {
                WriteIPv6EndPoint(raw, ref o, payload.IPv6);
            }

            ushort crc = ComputeCrc16Ccitt(raw, 0, bodySize);
            raw[o++] = (byte)(crc >> 8);
            raw[o++] = (byte)(crc & 0xFF);

            string b32 = Base32Encode(raw);
            return FormatGrouped(b32);
        }

        public static bool TryDecode(string token, out InvitePayload payload, out string error)
        {
            payload = null;
            error = null;

            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Token is empty.";
                return false;
            }

            string cleaned = token.Trim().ToUpperInvariant();
            if (cleaned.StartsWith(Prefix + "-", StringComparison.Ordinal))
            {
                cleaned = cleaned.Substring(Prefix.Length + 1);
            }
            else if (cleaned.StartsWith(Prefix, StringComparison.Ordinal) && cleaned.Length > Prefix.Length + 4)
            {
                // Allow missing dash right after PYRE only if stripped cleanly
                string stripped = StripSeparators(cleaned);
                if (stripped.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    cleaned = stripped.Substring(Prefix.Length);
                }
            }

            cleaned = StripSeparators(cleaned);
            if (cleaned.Length < 10)
            {
                error = "Token is too short.";
                return false;
            }

            if (!TryBase32Decode(cleaned, out byte[] raw))
            {
                error = "Token contains invalid Base32 characters.";
                return false;
            }

            if (raw.Length < 7) // 1 header + 4 sessionId + 2 CRC16
            {
                error = "Decoded payload too short.";
                return false;
            }

            byte header = raw[0];
            byte version = (byte)((header >> 4) & 0x0F);
            byte flags = (byte)(header & 0x0F);

            if (version != InvitePayload.CurrentVersion)
            {
                error = $"Unsupported token version {version}.";
                return false;
            }

            int expectedBodySize = 1 + 4;
            if ((flags & FlagHasPublicIPv4) != 0) expectedBodySize += 6;
            if ((flags & FlagHasLanIPv4) != 0) expectedBodySize += 6;
            if ((flags & FlagHasIPv6) != 0) expectedBodySize += 18;

            int expectedTotalSize = expectedBodySize + 2;
            if (raw.Length != expectedTotalSize)
            {
                error = $"Payload length mismatch (got {raw.Length} bytes, expected {expectedTotalSize}).";
                return false;
            }

            ushort expectedCrc = ComputeCrc16Ccitt(raw, 0, expectedBodySize);
            ushort actualCrc = (ushort)((raw[expectedBodySize] << 8) | raw[expectedBodySize + 1]);
            if (expectedCrc != actualCrc)
            {
                error = $"Checksum mismatch (expected {expectedCrc:X4}, got {actualCrc:X4}).";
                return false;
            }

            int o = 1;
            uint sessionId = ReadUInt32BE(raw, ref o);

            IPEndPoint pub4 = (flags & FlagHasPublicIPv4) != 0 ? ReadIPv4EndPoint(raw, ref o) : null;
            IPEndPoint lan4 = (flags & FlagHasLanIPv4) != 0 ? ReadIPv4EndPoint(raw, ref o) : null;
            IPEndPoint ipv6 = (flags & FlagHasIPv6) != 0 ? ReadIPv6EndPoint(raw, ref o) : null;

            payload = new InvitePayload
            {
                Version = version,
                SessionId = sessionId,
                PublicIPv4 = pub4,
                LanIPv4 = lan4,
                IPv6 = ipv6,
                IsHostHint = (flags & FlagIsHostHint) != 0
            };
            return true;
        }

        private static string FormatGrouped(string b32)
        {
            var sb = new StringBuilder(Prefix.Length + 1 + b32.Length + b32.Length / 4);
            sb.Append(Prefix);
            for (int i = 0; i < b32.Length; i++)
            {
                if (i % 4 == 0)
                {
                    sb.Append('-');
                }
                sb.Append(b32[i]);
            }
            return sb.ToString();
        }

        private static string StripSeparators(string input)
        {
            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '-' || c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static string Base32Encode(byte[] data)
        {
            var sb = new StringBuilder((data.Length * 8 + 4) / 5);
            int bitBuffer = 0;
            int bitsInBuffer = 0;

            for (int i = 0; i < data.Length; i++)
            {
                bitBuffer = (bitBuffer << 8) | data[i];
                bitsInBuffer += 8;
                while (bitsInBuffer >= 5)
                {
                    bitsInBuffer -= 5;
                    int idx = (bitBuffer >> bitsInBuffer) & 0x1F;
                    sb.Append(Base32Alphabet[idx]);
                }
            }

            if (bitsInBuffer > 0)
            {
                int idx = (bitBuffer << (5 - bitsInBuffer)) & 0x1F;
                sb.Append(Base32Alphabet[idx]);
            }

            return sb.ToString();
        }

        private static bool TryBase32Decode(string b32, out byte[] bytes)
        {
            bytes = null;
            var output = new List<byte>((b32.Length * 5) / 8);
            int bitBuffer = 0;
            int bitsInBuffer = 0;

            for (int i = 0; i < b32.Length; i++)
            {
                char c = b32[i];
                int val;
                if (c >= 'A' && c <= 'Z')
                {
                    val = c - 'A';
                }
                else if (c >= '2' && c <= '7')
                {
                    val = (c - '2') + 26;
                }
                else
                {
                    return false;
                }

                bitBuffer = (bitBuffer << 5) | val;
                bitsInBuffer += 5;
                if (bitsInBuffer >= 8)
                {
                    bitsInBuffer -= 8;
                    output.Add((byte)((bitBuffer >> bitsInBuffer) & 0xFF));
                }
            }

            // Reject non-zero trailing padding bits (catches extra corruption on final char)
            if (bitsInBuffer > 0)
            {
                int mask = (1 << bitsInBuffer) - 1;
                if ((bitBuffer & mask) != 0)
                {
                    return false;
                }
            }

            bytes = output.ToArray();
            return true;
        }

        public static ushort ComputeCrc16Ccitt(byte[] data, int offset, int length)
        {
            ushort crc = 0xFFFF;
            for (int i = offset; i < offset + length; i++)
            {
                crc ^= (ushort)(data[i] << 8);
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x8000) != 0
                        ? (ushort)((crc << 1) ^ 0x1021)
                        : (ushort)(crc << 1);
                }
            }
            return crc;
        }

        private static void ValidateIPv4(IPEndPoint ep, string name)
        {
            if (ep.Address.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new ArgumentException($"{name} must be an IPv4 endpoint.", name);
            }
            if (ep.Port < 0 || ep.Port > 65535)
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }

        private static void ValidateIPv6(IPEndPoint ep, string name)
        {
            if (ep.Address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new ArgumentException($"{name} must be an IPv6 endpoint.", name);
            }
            if (ep.Port < 0 || ep.Port > 65535)
            {
                throw new ArgumentOutOfRangeException(name);
            }
        }

        private static void WriteUInt32BE(byte[] buf, ref int o, uint v)
        {
            buf[o++] = (byte)((v >> 24) & 0xFF);
            buf[o++] = (byte)((v >> 16) & 0xFF);
            buf[o++] = (byte)((v >> 8) & 0xFF);
            buf[o++] = (byte)(v & 0xFF);
        }

        private static uint ReadUInt32BE(byte[] buf, ref int o)
        {
            uint v = ((uint)buf[o] << 24) | ((uint)buf[o + 1] << 16) | ((uint)buf[o + 2] << 8) | buf[o + 3];
            o += 4;
            return v;
        }

        private static void WriteIPv4EndPoint(byte[] buf, ref int o, IPEndPoint ep)
        {
            byte[] addr = ep.Address.GetAddressBytes();
            Buffer.BlockCopy(addr, 0, buf, o, 4);
            o += 4;
            buf[o++] = (byte)((ep.Port >> 8) & 0xFF);
            buf[o++] = (byte)(ep.Port & 0xFF);
        }

        private static IPEndPoint ReadIPv4EndPoint(byte[] buf, ref int o)
        {
            byte[] addr = new byte[4];
            Buffer.BlockCopy(buf, o, addr, 0, 4);
            o += 4;
            int port = (buf[o] << 8) | buf[o + 1];
            o += 2;
            return new IPEndPoint(new IPAddress(addr), port);
        }

        private static void WriteIPv6EndPoint(byte[] buf, ref int o, IPEndPoint ep)
        {
            byte[] addr = ep.Address.GetAddressBytes();
            Buffer.BlockCopy(addr, 0, buf, o, 16);
            o += 16;
            buf[o++] = (byte)((ep.Port >> 8) & 0xFF);
            buf[o++] = (byte)(ep.Port & 0xFF);
        }

        private static IPEndPoint ReadIPv6EndPoint(byte[] buf, ref int o)
        {
            byte[] addr = new byte[16];
            Buffer.BlockCopy(buf, o, addr, 0, 16);
            o += 16;
            int port = (buf[o] << 8) | buf[o + 1];
            o += 2;
            return new IPEndPoint(new IPAddress(addr), port);
        }
    }
}
