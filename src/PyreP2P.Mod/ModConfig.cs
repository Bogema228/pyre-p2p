using System;

namespace PyreP2P.Mod
{
    public sealed class ModConfig
    {
        public string Peer { get; set; } = "A";
        public bool ExplicitPeer { get; set; } = true;
        public bool IsHostHint { get; set; } = false;
        public bool AutoStartSession { get; set; } = false;

        public string TransportMode { get; set; } = "lobby"; // "lobby", "local", "stun-manual", "direct"
        public string DirectRemote { get; set; }
        public string RemoteToken { get; set; }
        public string WriteTokenFile { get; set; }
        public string ReadTokenFile { get; set; }
        public string StunServer { get; set; }

        public int LocalPort { get; set; } = 0;
        public int RemotePort { get; set; } = 7778;
        public int Seed { get; set; } = 1337;
        public int DelayFrames { get; set; } = 3;
        public int TargetTicks { get; set; } = 0;
        public int LatencyMs { get; set; } = 0;
        public int LossPct { get; set; } = 0;
        public bool ScriptedInput { get; set; } = false;
        public string HashCsvPath { get; set; }
        public string LogFilePath { get; set; }

        public bool IsPeerA => string.Equals(Peer, "A", StringComparison.OrdinalIgnoreCase);
        public byte LocalPeerId => (byte)(IsPeerA ? 0 : 1);

        public void ApplyResolvedRole(bool isPeerA)
        {
            Peer = isPeerA ? "A" : "B";
            PeerLogger.SetPeerLabel(Peer);
        }
    }
}
