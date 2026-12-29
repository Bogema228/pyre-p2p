using System;

namespace PyreP2P.Mod.Net
{
    /// <summary>
    /// Abstraction for peer-to-peer datagram transport.
    /// Phase 1 uses LocalUdpTransport (127.0.0.1); Phase 2+ swaps in STUN/ICE transport behind this interface.
    /// </summary>
    public interface INetTransport : IDisposable
    {
        bool IsOpen { get; }

        void Start();

        void Send(byte[] data, int length);

        /// <summary>
        /// Non-blocking receive. Returns number of bytes copied into buffer, or 0 if no datagram is available.
        /// </summary>
        int Receive(byte[] buffer);

        /// <summary>
        /// Flushes any queued outbound packets whose artificial delay has elapsed.
        /// </summary>
        void FlushPendingSends();

        void Close();
    }
}
