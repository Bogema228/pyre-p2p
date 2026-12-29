using System;
using System.Linq;
using System.Net;
using System.Reflection;
using HarmonyLib;
using PyreP2P.Mod.Determinism;
using PyreP2P.Mod.Lockstep;
using PyreP2P.Mod.Net;

namespace PyreP2P.Mod
{
    public static class ModEntry
    {
        public const string HarmonyId = "com.pyrep2p.mod";

        public static ModConfig Config { get; private set; }
        private static Harmony _harmony;

        public static void Initialize(ModConfig config)
        {
            Config = config ?? throw new ArgumentNullException(nameof(config));
            PeerLogger.Initialize(config.Peer, config.LogFilePath);
            PeerLogger.Info(
                $"Initializing PyreP2P.Mod (AutoStart={config.AutoStartSession}, Transport={config.TransportMode}, Peer={config.Peer}, LocalPort={config.LocalPort}, RemotePort={config.RemotePort}, Direct={config.DirectRemote ?? "<none>"}, Seed={config.Seed}, Delay={config.DelayFrames}, Lag={config.LatencyMs}ms, Loss={config.LossPct}%, Scripted={config.ScriptedInput}, 64Bit={Environment.Is64BitProcess}, CLR={Environment.Version})");

            // Seed shared deterministic PRNG before any game or script initialization runs
            DeterministicRandom.Shared.Reset(config.Seed);

            if (config.AutoStartSession)
            {
                INetTransport transport = CreateTransport(config);
                var session = new LockstepSession(config, transport);
                session.Start();
            }
            else
            {
                PeerLogger.Info("Running in interactive Menu/Lobby mode (no UDP socket bound until Online P2P PvP is opened).");
            }

            _harmony = new Harmony(HarmonyId);
            _harmony.PatchAll(typeof(ModEntry).Assembly);

            var patchedMethods = _harmony.GetPatchedMethods().ToList();
            PeerLogger.Info($"Harmony applied {patchedMethods.Count} patched target(s):");
            foreach (MethodBase method in patchedMethods)
            {
                string typeName = method.DeclaringType != null ? method.DeclaringType.FullName : "<global>";
                PeerLogger.Info($"  -> {typeName}.{method.Name}");
            }
        }

        private static INetTransport CreateTransport(ModConfig config)
        {
            if (string.Equals(config.TransportMode, "direct", StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(config.DirectRemote))
            {
                if (!StunUdpTransport.TryParseDirectEndPoint(config.DirectRemote, out IPEndPoint directEp))
                {
                    throw new ArgumentException($"Invalid --direct endpoint '{config.DirectRemote}'. Expected ip:port or [ipv6]:port.");
                }

                return new StunUdpTransport(
                    localPort: config.LocalPort,
                    directRemoteEndPoint: directEp,
                    explicitIsPeerA: config.ExplicitPeer ? (bool?)config.IsPeerA : null,
                    isHostHint: config.IsHostHint);
            }

            if (string.Equals(config.TransportMode, "stun-manual", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(config.TransportMode, "stun", StringComparison.OrdinalIgnoreCase))
            {
                StunServerEndpoint[] servers = ParseCustomStunServer(config.StunServer);
                bool promptConsole = string.IsNullOrWhiteSpace(config.RemoteToken) &&
                                     string.IsNullOrWhiteSpace(config.ReadTokenFile);

                return new StunUdpTransport(
                    localPort: config.LocalPort,
                    stunServers: servers,
                    explicitIsPeerA: config.ExplicitPeer ? (bool?)config.IsPeerA : null,
                    isHostHint: config.IsHostHint,
                    initialRemoteToken: config.RemoteToken,
                    writeTokenFile: config.WriteTokenFile,
                    readTokenFile: config.ReadTokenFile,
                    enableConsolePrompt: promptConsole);
            }

            return new LocalUdpTransport(
                config.LocalPort,
                config.RemotePort,
                config.LatencyMs,
                config.LossPct,
                rngSeed: config.Seed ^ (config.IsPeerA ? 0x1111 : 0x2222));
        }

        public static StunServerEndpoint[] ParseCustomStunServer(string stunServer)
        {
            if (string.IsNullOrWhiteSpace(stunServer))
            {
                return StunClient.DefaultServers;
            }

            string s = stunServer.Trim();
            int colon = s.LastIndexOf(':');
            if (colon > 0 && int.TryParse(s.Substring(colon + 1), out int port) && port > 0 && port <= 65535)
            {
                string host = s.Substring(0, colon);
                var list = new StunServerEndpoint[StunClient.DefaultServers.Length + 1];
                list[0] = new StunServerEndpoint(host, port);
                Array.Copy(StunClient.DefaultServers, 0, list, 1, StunClient.DefaultServers.Length);
                return list;
            }

            return StunClient.DefaultServers;
        }
    }
}
