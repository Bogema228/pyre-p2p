using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace PyreP2P.Mod.Net
{
    public struct StunServerEndpoint
    {
        public string Host;
        public int Port;

        public StunServerEndpoint(string host, int port)
        {
            Host = host;
            Port = port;
        }

        public override string ToString() => $"{Host}:{Port}";
    }

    public sealed class StunDiscoveryResult
    {
        public bool Success { get; set; }
        public IPEndPoint PublicEndPoint { get; set; }
        public IPEndPoint StunServerAddress { get; set; }
        public string ServerUsed { get; set; }
        public long ElapsedMs { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Minimal RFC 5389 / 8489 STUN Binding Request/Response client (pure managed C# UDP).
    /// Supports XOR-MAPPED-ADDRESS (0x0020 / legacy 0x8020) with fallback to MAPPED-ADDRESS (0x0001),
    /// covering both IPv4 and IPv6 families.
    /// </summary>
    public static class StunClient
    {
        public const ushort BindingRequestType = 0x0001;
        public const ushort BindingSuccessResponseType = 0x0101;
        public const uint MagicCookie = 0x2112A442u;
        public const int HeaderLength = 20;
        public const int TransactionIdLength = 12;

        public const ushort AttrMappedAddress = 0x0001;
        public const ushort AttrXorMappedAddress = 0x0020;
        public const ushort AttrXorMappedAddressLegacy = 0x8020;

        public static readonly StunServerEndpoint[] DefaultServers =
        {
            new StunServerEndpoint("stun.l.google.com", 19302),
            new StunServerEndpoint("stun.cloudflare.com", 3478),
            new StunServerEndpoint("stun.stunprotocol.org", 3478)
        };

        public static byte[] GenerateTransactionId()
        {
            byte[] tid = new byte[TransactionIdLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(tid);
            }
            return tid;
        }

        /// <summary>
        /// Builds a 20-byte RFC 5389 STUN Binding Request with the given 12-byte transaction ID.
        /// </summary>
        public static byte[] BuildBindingRequest(byte[] transactionId)
        {
            if (transactionId == null || transactionId.Length != TransactionIdLength)
            {
                throw new ArgumentException($"Transaction ID must be exactly {TransactionIdLength} bytes.", nameof(transactionId));
            }

            byte[] packet = new byte[HeaderLength];
            // Message Type: 0x0001 (Binding Request)
            packet[0] = (byte)(BindingRequestType >> 8);
            packet[1] = (byte)(BindingRequestType & 0xFF);
            // Message Length: 0 (no attributes)
            packet[2] = 0x00;
            packet[3] = 0x00;
            // Magic Cookie: 0x2112A442
            packet[4] = (byte)((MagicCookie >> 24) & 0xFF);
            packet[5] = (byte)((MagicCookie >> 16) & 0xFF);
            packet[6] = (byte)((MagicCookie >> 8) & 0xFF);
            packet[7] = (byte)(MagicCookie & 0xFF);
            // Transaction ID (12 bytes)
            Buffer.BlockCopy(transactionId, 0, packet, 8, TransactionIdLength);
            return packet;
        }

        /// <summary>
        /// Fast check for whether a datagram starts with a valid RFC 5389 STUN header (top 2 bits == 00 and Magic Cookie matches).
        /// </summary>
        public static bool IsStunPacket(byte[] buffer, int length)
        {
            if (buffer == null || length < HeaderLength)
            {
                return false;
            }
            if ((buffer[0] & 0xC0) != 0)
            {
                return false;
            }
            uint cookie = ReadUInt32BE(buffer, 4);
            return cookie == MagicCookie;
        }

        /// <summary>
        /// Parses an RFC 5389 STUN Binding Success Response (0x0101), preferring XOR-MAPPED-ADDRESS
        /// and falling back to MAPPED-ADDRESS. Validates Magic Cookie and Transaction ID (when expectedTransactionId != null).
        /// </summary>
        public static bool TryParseBindingResponse(
            byte[] buffer,
            int length,
            byte[] expectedTransactionId,
            out IPEndPoint mappedEndPoint)
        {
            mappedEndPoint = null;
            if (!IsStunPacket(buffer, length))
            {
                return false;
            }

            ushort msgType = ReadUInt16BE(buffer, 0);
            if (msgType != BindingSuccessResponseType)
            {
                return false;
            }

            ushort msgLen = ReadUInt16BE(buffer, 2);
            if (HeaderLength + msgLen > length)
            {
                return false;
            }

            if (expectedTransactionId != null)
            {
                if (expectedTransactionId.Length != TransactionIdLength)
                {
                    return false;
                }
                for (int i = 0; i < TransactionIdLength; i++)
                {
                    if (buffer[8 + i] != expectedTransactionId[i])
                    {
                        return false;
                    }
                }
            }

            IPEndPoint xorMapped = null;
            IPEndPoint plainMapped = null;

            int offset = HeaderLength;
            int end = HeaderLength + msgLen;

            while (offset + 4 <= end)
            {
                ushort attrType = ReadUInt16BE(buffer, offset);
                ushort attrLen = ReadUInt16BE(buffer, offset + 2);
                int valueStart = offset + 4;

                if (valueStart + attrLen > end)
                {
                    break;
                }

                if (attrType == AttrXorMappedAddress || attrType == AttrXorMappedAddressLegacy)
                {
                    if (TryParseAddressAttribute(buffer, valueStart, attrLen, xor: true, out IPEndPoint ep))
                    {
                        xorMapped = ep;
                    }
                }
                else if (attrType == AttrMappedAddress)
                {
                    if (TryParseAddressAttribute(buffer, valueStart, attrLen, xor: false, out IPEndPoint ep))
                    {
                        plainMapped = ep;
                    }
                }

                int paddedLen = (attrLen + 3) & ~3;
                offset = valueStart + paddedLen;
            }

            mappedEndPoint = xorMapped ?? plainMapped;
            return mappedEndPoint != null;
        }

        private static bool TryParseAddressAttribute(byte[] packet, int valueStart, int attrLen, bool xor, out IPEndPoint endPoint)
        {
            endPoint = null;
            if (attrLen < 8)
            {
                return false;
            }

            byte family = packet[valueStart + 1];
            ushort rawPort = ReadUInt16BE(packet, valueStart + 2);
            int port = xor ? (rawPort ^ (ushort)(MagicCookie >> 16)) : rawPort;

            if (family == 0x01) // IPv4
            {
                if (attrLen < 8)
                {
                    return false;
                }

                byte[] addr = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    byte b = packet[valueStart + 4 + i];
                    if (xor)
                    {
                        b ^= packet[4 + i]; // Magic Cookie bytes
                    }
                    addr[i] = b;
                }
                endPoint = new IPEndPoint(new IPAddress(addr), port);
                return true;
            }
            else if (family == 0x02) // IPv6
            {
                if (attrLen < 20)
                {
                    return false;
                }

                byte[] addr = new byte[16];
                for (int i = 0; i < 16; i++)
                {
                    byte b = packet[valueStart + 4 + i];
                    if (xor)
                    {
                        b ^= packet[4 + i]; // Magic Cookie (4 bytes) + Transaction ID (12 bytes)
                    }
                    addr[i] = b;
                }
                endPoint = new IPEndPoint(new IPAddress(addr), port);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Queries the configured fallback list of public STUN servers on the caller's already-bound UDP socket
        /// so the discovered NAT mapping corresponds to that exact local socket.
        /// </summary>
        public static StunDiscoveryResult DiscoverPublicEndPoint(
            Socket udpSocket,
            StunServerEndpoint[] servers = null,
            int perServerTimeoutMs = 1800)
        {
            if (udpSocket == null)
            {
                throw new ArgumentNullException(nameof(udpSocket));
            }

            StunServerEndpoint[] serverList = (servers != null && servers.Length > 0) ? servers : DefaultServers;
            var totalSw = Stopwatch.StartNew();
            byte[] recvBuf = new byte[512];
            var errors = new List<string>();

            foreach (StunServerEndpoint server in serverList)
            {
                IPAddress resolvedIp = null;
                try
                {
                    IPAddress[] addrs = Dns.GetHostAddresses(server.Host);
                    for (int i = 0; i < addrs.Length; i++)
                    {
                        if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                        {
                            resolvedIp = addrs[i];
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{server}: DNS failed ({ex.Message})");
                    continue;
                }

                if (resolvedIp == null)
                {
                    errors.Add($"{server}: no IPv4 address");
                    continue;
                }

                IPEndPoint targetEp = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
                    ? new IPEndPoint(resolvedIp.MapToIPv6(), server.Port)
                    : new IPEndPoint(resolvedIp, server.Port);

                byte[] tid = GenerateTransactionId();
                byte[] request = BuildBindingRequest(tid);

                var serverSw = Stopwatch.StartNew();
                long lastSendMs = -1000;
                int attempts = 0;

                while (serverSw.ElapsedMilliseconds < perServerTimeoutMs)
                {
                    if (attempts < 3 && serverSw.ElapsedMilliseconds - lastSendMs >= 500)
                    {
                        try
                        {
                            udpSocket.SendTo(request, 0, request.Length, SocketFlags.None, targetEp);
                            lastSendMs = serverSw.ElapsedMilliseconds;
                            attempts++;
                        }
                        catch (SocketException ex)
                        {
                            errors.Add($"{server}: SendTo failed ({ex.SocketErrorCode})");
                            break;
                        }
                    }

                    try
                    {
                        while (udpSocket.Available > 0)
                        {
                            EndPoint sender = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
                                ? new IPEndPoint(IPAddress.IPv6Any, 0)
                                : new IPEndPoint(IPAddress.Any, 0);
                            int n = udpSocket.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref sender);
                            if (TryParseBindingResponse(recvBuf, n, tid, out IPEndPoint mapped))
                            {
                                return new StunDiscoveryResult
                                {
                                    Success = true,
                                    PublicEndPoint = mapped,
                                    StunServerAddress = new IPEndPoint(resolvedIp, server.Port),
                                    ServerUsed = server.ToString(),
                                    ElapsedMs = totalSw.ElapsedMilliseconds
                                };
                            }
                        }
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                    }

                    Thread.Sleep(10);
                }

                errors.Add($"{server}: timed out after {perServerTimeoutMs}ms");
            }

            return new StunDiscoveryResult
            {
                Success = false,
                ElapsedMs = totalSw.ElapsedMilliseconds,
                Error = string.Join("; ", errors)
            };
        }

        /// <summary>
        /// Sends a single fire-and-forget STUN Binding Request to keep the router's NAT pinhole alive.
        /// </summary>
        public static bool SendKeepalive(Socket udpSocket, IPEndPoint stunServerAddress)
        {
            if (udpSocket == null || stunServerAddress == null)
            {
                return false;
            }

            try
            {
                byte[] tid = GenerateTransactionId();
                byte[] req = BuildBindingRequest(tid);
                IPEndPoint target = udpSocket.AddressFamily == AddressFamily.InterNetworkV6 &&
                                    stunServerAddress.AddressFamily == AddressFamily.InterNetwork
                    ? new IPEndPoint(stunServerAddress.Address.MapToIPv6(), stunServerAddress.Port)
                    : stunServerAddress;

                udpSocket.SendTo(req, 0, req.Length, SocketFlags.None, target);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Detects the best non-loopback local LAN IPv4 address (and optional global IPv6 address) for candidate exchange.
        /// </summary>
        public static void DetectLocalAddresses(out IPAddress lanIPv4, out IPAddress globalIPv6)
        {
            lanIPv4 = null;
            globalIPv6 = null;

            // Preferred IPv4 via OS routing table (UDP connect does not send packets)
            try
            {
                using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    probe.Connect("8.8.8.8", 53);
                    if (probe.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                    {
                        lanIPv4 = ep.Address;
                    }
                }
            }
            catch
            {
            }

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        IPAddress addr = uni.Address;
                        if (lanIPv4 == null &&
                            addr.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(addr))
                        {
                            byte[] b = addr.GetAddressBytes();
                            if (!(b[0] == 169 && b[1] == 254)) // Skip APIPA link-local
                            {
                                lanIPv4 = addr;
                            }
                        }
                        else if (globalIPv6 == null &&
                                 addr.AddressFamily == AddressFamily.InterNetworkV6 &&
                                 !IPAddress.IsLoopback(addr) &&
                                 !addr.IsIPv6LinkLocal &&
                                 !addr.IsIPv6SiteLocal &&
                                 !addr.IsIPv6Teredo)
                        {
                            byte[] b = addr.GetAddressBytes();
                            // Exclude ULA (fc00::/7); keep global unicast (2000::/3)
                            if ((b[0] & 0xE0) == 0x20)
                            {
                                globalIPv6 = addr;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            if (lanIPv4 == null)
            {
                lanIPv4 = IPAddress.Loopback;
            }
        }

        private static ushort ReadUInt16BE(byte[] buf, int offset)
        {
            return (ushort)((buf[offset] << 8) | buf[offset + 1]);
        }

        private static uint ReadUInt32BE(byte[] buf, int offset)
        {
            return ((uint)buf[offset] << 24)
                 | ((uint)buf[offset + 1] << 16)
                 | ((uint)buf[offset + 2] << 8)
                 | buf[offset + 3];
        }
    }
}
