using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PyreP2P.Mod.Net
{
    /// <summary>
    /// Loopback UDP transport (127.0.0.1) with optional simulated one-way latency and packet drop.
    /// Uses an isolated Random instance so simulated packet loss never perturbs gameplay PRNG state.
    /// </summary>
    public sealed class LocalUdpTransport : INetTransport
    {
        private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

        private struct QueuedPacket
        {
            public long ReleaseTimestamp;
            public byte[] Payload;
        }

        private readonly int _localPort;
        private readonly IPEndPoint _remoteEndPoint;
        private readonly int _latencyMs;
        private readonly int _lossPct;
        private readonly Random _lossRng;
        private readonly Queue<QueuedPacket> _sendQueue = new Queue<QueuedPacket>();
        private readonly object _sync = new object();

        private Socket _socket;
        private long _packetsSent;
        private long _packetsDropped;
        private long _packetsReceived;

        public bool IsOpen => _socket != null;
        public long PacketsSent => _packetsSent;
        public long PacketsDropped => _packetsDropped;
        public long PacketsReceived => _packetsReceived;
        public int PendingSendCount { get { lock (_sync) return _sendQueue.Count; } }

        public LocalUdpTransport(int localPort, int remotePort, int latencyMs = 0, int lossPct = 0, int rngSeed = 4242)
        {
            _localPort = localPort;
            _remoteEndPoint = new IPEndPoint(IPAddress.Loopback, remotePort);
            _latencyMs = Math.Max(0, latencyMs);
            _lossPct = Math.Max(0, Math.Min(100, lossPct));
            _lossRng = new Random(rngSeed ^ localPort);
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_socket != null)
                {
                    return;
                }

                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    // Suppress Windows WSAECONNRESET (10054) when remote peer hasn't bound its port yet.
                    sock.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch
                {
                    // Ignore on platforms/environments where IOControl is unavailable.
                }

                sock.Blocking = false;
                sock.ReceiveBufferSize = 262144;
                sock.SendBufferSize = 262144;
                sock.Bind(new IPEndPoint(IPAddress.Loopback, _localPort));
                _socket = sock;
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
                if (_socket == null)
                {
                    return;
                }

                if (_lossPct > 0 && _lossRng.Next(100) < _lossPct)
                {
                    _packetsDropped++;
                    return;
                }

                if (_latencyMs <= 0)
                {
                    SendNow(data, length);
                    return;
                }

                byte[] copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);

                long delayTicks = (long)(_latencyMs * (Stopwatch.Frequency / 1000.0));
                _sendQueue.Enqueue(new QueuedPacket
                {
                    ReleaseTimestamp = Stopwatch.GetTimestamp() + delayTicks,
                    Payload = copy
                });
            }
        }

        public void FlushPendingSends()
        {
            lock (_sync)
            {
                if (_socket == null || _sendQueue.Count == 0)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                while (_sendQueue.Count > 0 && _sendQueue.Peek().ReleaseTimestamp <= now)
                {
                    QueuedPacket pkt = _sendQueue.Dequeue();
                    SendNow(pkt.Payload, pkt.Payload.Length);
                }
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
                if (_socket == null)
                {
                    return 0;
                }

                try
                {
                    if (_socket.Available <= 0)
                    {
                        return 0;
                    }

                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n = _socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref remote);
                    if (n > 0)
                    {
                        _packetsReceived++;
                        return n;
                    }
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    return 0;
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }

                return 0;
            }
        }

        private void SendNow(byte[] data, int length)
        {
            try
            {
                _socket.SendTo(data, 0, length, SocketFlags.None, _remoteEndPoint);
                _packetsSent++;
            }
            catch (SocketException)
            {
                // Ignore transient loopback send errors (e.g. peer not yet bound).
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Close()
        {
            lock (_sync)
            {
                _sendQueue.Clear();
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
    }
}
