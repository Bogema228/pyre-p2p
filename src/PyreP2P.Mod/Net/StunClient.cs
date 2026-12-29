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
    public enum NatMappingType
    {
        Unknown,
        EndpointIndependent, // Cone NAT (same external port across STUN servers — hole-punch friendly)
        Symmetric            // Symmetric NAT / CGNAT (external port changes per destination — VPN recommended)
    }

    public sealed class DirectEndpointOption
    {
        public string Label { get; set; }
        public string EndpointText { get; set; }
        public bool IsVpn { get; set; }
        public bool IsPublic { get; set; }
    }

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
        public IPEndPoint SecondaryPublicEndPoint { get; set; }
        public NatMappingType NatType { get; set; } = NatMappingType.Unknown;
        public IPEndPoint StunServerAddress { get; set; }
        public string ServerUsed { get; set; }
        public string SecondaryServerUsed { get; set; }
        public long ElapsedMs { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Minimal RFC 5389 / 8489 STUN Binding Request/Response client (pure managed C# UDP).
    /// Supports XOR-MAPPED-ADDRESS (0x0020 / legacy 0x8020) with fallback to MAPPED-ADDRESS (0x0001),
    /// dual-server Symmetric NAT detection, and VPN/LAN interface discovery for Direct IP:Port mode.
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

        public static byte[] BuildBindingRequest(byte[] transactionId)
        {
            if (transactionId == null || transactionId.Length != TransactionIdLength)
            {
                throw new ArgumentException($"Transaction ID must be exactly {TransactionIdLength} bytes.", nameof(transactionId));
            }

            byte[] packet = new byte[HeaderLength];
            packet[0] = (byte)(BindingRequestType >> 8);
            packet[1] = (byte)(BindingRequestType & 0xFF);
            packet[2] = 0x00;
            packet[3] = 0x00;
            packet[4] = (byte)((MagicCookie >> 24) & 0xFF);
            packet[5] = (byte)((MagicCookie >> 16) & 0xFF);
            packet[6] = (byte)((MagicCookie >> 8) & 0xFF);
            packet[7] = (byte)(MagicCookie & 0xFF);
            Buffer.BlockCopy(transactionId, 0, packet, 8, TransactionIdLength);
            return packet;
        }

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
                byte[] addr = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    byte b = packet[valueStart + 4 + i];
                    if (xor)
                    {
                        b ^= packet[4 + i];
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
                        b ^= packet[4 + i];
                    }
                    addr[i] = b;
                }
                endPoint = new IPEndPoint(new IPAddress(addr), port);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Classifies NAT mapping behavior by comparing external endpoints reported by two distinct STUN servers
        /// queried from the exact same bound UDP socket.
        /// </summary>
        public static NatMappingType ClassifyNatMapping(IPEndPoint firstMapped, IPEndPoint secondMapped)
        {
            if (firstMapped == null || secondMapped == null)
            {
                return NatMappingType.Unknown;
            }

            return firstMapped.Port == secondMapped.Port && firstMapped.Address.Equals(secondMapped.Address)
                ? NatMappingType.EndpointIndependent
                : NatMappingType.Symmetric;
        }

        /// <summary>
        /// Queries the configured fallback list of public STUN servers on the caller's already-bound UDP socket.
        /// After the first server succeeds, probes a second distinct STUN server (short timeout) to detect Symmetric NAT.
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
            var errors = new List<string>();

            StunDiscoveryResult primary = null;
            int primaryIndex = -1;

            for (int i = 0; i < serverList.Length; i++)
            {
                if (TryQuerySingleServer(udpSocket, serverList[i], perServerTimeoutMs, out IPEndPoint mapped, out IPEndPoint resolvedServer, out string err))
                {
                    primary = new StunDiscoveryResult
                    {
                        Success = true,
                        PublicEndPoint = mapped,
                        StunServerAddress = resolvedServer,
                        ServerUsed = serverList[i].ToString(),
                        ElapsedMs = totalSw.ElapsedMilliseconds
                    };
                    primaryIndex = i;
                    break;
                }
                errors.Add(err);
            }

            if (primary == null)
            {
                return new StunDiscoveryResult
                {
                    Success = false,
                    ElapsedMs = totalSw.ElapsedMilliseconds,
                    Error = string.Join("; ", errors)
                };
            }

            // Secondary probe on a different STUN server to detect Symmetric NAT / CGNAT
            for (int j = 0; j < serverList.Length; j++)
            {
                if (j == primaryIndex)
                {
                    continue;
                }
                if (string.Equals(serverList[j].Host, serverList[primaryIndex].Host, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryQuerySingleServer(udpSocket, serverList[j], 900, out IPEndPoint secondMapped, out _, out _))
                {
                    primary.SecondaryPublicEndPoint = secondMapped;
                    primary.SecondaryServerUsed = serverList[j].ToString();
                    primary.NatType = ClassifyNatMapping(primary.PublicEndPoint, secondMapped);
                    primary.ElapsedMs = totalSw.ElapsedMilliseconds;
                    break;
                }
            }

            return primary;
        }

        private static bool TryQuerySingleServer(
            Socket udpSocket,
            StunServerEndpoint server,
            int timeoutMs,
            out IPEndPoint mappedEndPoint,
            out IPEndPoint resolvedServerEp,
            out string error)
        {
            mappedEndPoint = null;
            resolvedServerEp = null;
            error = null;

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
                error = $"{server}: DNS failed ({ex.Message})";
                return false;
            }

            if (resolvedIp == null)
            {
                error = $"{server}: no IPv4 address";
                return false;
            }

            resolvedServerEp = new IPEndPoint(resolvedIp, server.Port);
            IPEndPoint targetEp = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPEndPoint(resolvedIp.MapToIPv6(), server.Port)
                : resolvedServerEp;

            byte[] tid = GenerateTransactionId();
            byte[] request = BuildBindingRequest(tid);
            byte[] recvBuf = new byte[512];

            var serverSw = Stopwatch.StartNew();
            long lastSendMs = -1000;
            int attempts = 0;

            while (serverSw.ElapsedMilliseconds < timeoutMs)
            {
                if (attempts < 3 && serverSw.ElapsedMilliseconds - lastSendMs >= 450)
                {
                    try
                    {
                        udpSocket.SendTo(request, 0, request.Length, SocketFlags.None, targetEp);
                        lastSendMs = serverSw.ElapsedMilliseconds;
                        attempts++;
                    }
                    catch (SocketException ex)
                    {
                        error = $"{server}: SendTo failed ({ex.SocketErrorCode})";
                        return false;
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
                            mappedEndPoint = mapped;
                            return true;
                        }
                    }
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                }

                Thread.Sleep(10);
            }

            error = $"{server}: timed out after {timeoutMs}ms";
            return false;
        }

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
        /// Builds prioritized Direct IP:Port options for the Lobby overlay:
        /// 1. Active VPN virtual LAN IPs (Tailscale, Radmin VPN, ZeroTier, Hamachi, WireGuard/OpenVPN)
        /// 2. Public IP:Port (from STUN, useful if router has port-forwarding or UPnP)
        /// 3. Local LAN IPv4:Port (for same-Wi-Fi / same-router play)
        /// </summary>
        public static List<DirectEndpointOption> BuildDirectEndpointOptions(int boundPort, IPEndPoint publicEndPoint)
        {
            var list = new List<DirectEndpointOption>(6);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Scan active virtual VPN interfaces first
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress addr = uni.Address;
                        if (addr.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr))
                        {
                            continue;
                        }

                        string vpnTag = ClassifyVpnInterface(nic.Name, nic.Description, addr);
                        if (vpnTag != null)
                        {
                            string ep = $"{addr}:{boundPort}";
                            if (seen.Add(ep))
                            {
                                list.Add(new DirectEndpointOption
                                {
                                    Label = vpnTag,
                                    EndpointText = ep,
                                    IsVpn = true
                                });
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            // 2. Public IP:Port from STUN
            if (publicEndPoint != null && publicEndPoint.AddressFamily == AddressFamily.InterNetwork)
            {
                string pub = $"{publicEndPoint.Address}:{publicEndPoint.Port}";
                if (seen.Add(pub))
                {
                    list.Add(new DirectEndpointOption
                    {
                        Label = "Public",
                        EndpointText = pub,
                        IsPublic = true
                    });
                }
            }

            // 3. Default LAN IPv4
            DetectLocalAddresses(out IPAddress lanV4, out _);
            if (lanV4 != null)
            {
                string lan = $"{lanV4}:{boundPort}";
                if (seen.Add(lan))
                {
                    list.Add(new DirectEndpointOption
                    {
                        Label = "LAN",
                        EndpointText = lan
                    });
                }
            }

            if (list.Count == 0)
            {
                list.Add(new DirectEndpointOption
                {
                    Label = "Loopback",
                    EndpointText = $"127.0.0.1:{boundPort}"
                });
            }

            return list;
        }

        public static string ClassifyVpnInterface(string name, string description, IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return null;
            }

            byte[] b = ip.GetAddressBytes();
            string combined = ((name ?? "") + " " + (description ?? "")).ToLowerInvariant();

            if (combined.Contains("tailscale") || (b[0] == 100 && (b[1] & 0xC0) == 64))
            {
                return "Tailscale VPN";
            }
            if (combined.Contains("radmin") || b[0] == 26)
            {
                return "Radmin VPN";
            }
            if (combined.Contains("zerotier"))
            {
                return "ZeroTier VPN";
            }
            if (combined.Contains("hamachi") || b[0] == 25)
            {
                return "Hamachi VPN";
            }
            if (combined.Contains("wireguard") || combined.Contains("wintun") || combined.Contains("openvpn") || combined.Contains("tap-windows"))
            {
                return "VPN";
            }
            return null;
        }

        public static bool IsPrivateLanIPv4(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }
            byte[] b = ip.GetAddressBytes();
            return (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 10) ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
        }

        public static void DetectLocalAddresses(out IPAddress lanIPv4, out IPAddress globalIPv6)
        {
            lanIPv4 = null;
            globalIPv6 = null;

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
                            if (!(b[0] == 169 && b[1] == 254))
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
