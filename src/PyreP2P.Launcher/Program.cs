using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using PyreP2P.Mod;

namespace PyreP2P.Launcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string sandboxRoot = Path.GetFullPath(Path.Combine(baseDir, ".."));

            ModConfig config = ParseArguments(args, sandboxRoot, out List<string> gameArgs);

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                PeerLogger.Error("UnhandledException: " + e.ExceptionObject);
                Console.Error.WriteLine("UnhandledException: " + e.ExceptionObject);
            };

            try
            {
                // Ensure Pyre.exe's Path.GetFullPath("..\\") resolves to the sandbox root.
                Directory.SetCurrentDirectory(baseDir);

                string pyreExePath = Path.Combine(baseDir, "Pyre.exe");
                if (!File.Exists(pyreExePath))
                {
                    PeerLogger.Initialize(config.Peer, config.LogFilePath);
                    string err = "Pyre.exe not found at: " + pyreExePath;
                    PeerLogger.Error(err);
                    Console.Error.WriteLine(err);
                    return 2;
                }

                // Load Pyre.exe before Harmony.PatchAll so Game.Windows.* types (e.g. WindowsFile)
                // can be patched prior to Program.Main executing.
                Assembly pyreAssembly = Assembly.LoadFrom(pyreExePath);

                ModEntry.Initialize(config);

                // Isolate per-peer UserDataPath and DebugLog when running in dual-sandbox test harnesses
                // (so real Steam/GOG players keep their standard Pyre profile seamlessly).
                string sandboxTag = new DirectoryInfo(sandboxRoot).Name;
                bool isSandboxDir = sandboxTag.StartsWith("peer-", StringComparison.OrdinalIgnoreCase);
                if (isSandboxDir || config.AutoStartSession)
                {
                    string peerTag = config.ExplicitPeer
                        ? config.Peer
                        : $"{sandboxTag}-{Process.GetCurrentProcess().Id}";
                    if (!HasOption(gameArgs, "UserDataPath"))
                    {
                        string userDataDir = Path.Combine(sandboxRoot, "UserData-" + (config.ExplicitPeer ? ("Peer" + config.Peer) : sandboxTag));
                        gameArgs.Add("-UserDataPath=" + userDataDir);
                    }

                    if (!HasOption(gameArgs, "log"))
                    {
                        gameArgs.Add("-log=DebugLog-" + peerTag + ".txt");
                    }
                }

                // Always keep fluid grid and engine worker updates synchronous on main thread for lockstep determinism
                if (!HasOption(gameArgs, "DisableFluidWorkerThread"))
                {
                    gameArgs.Add("-DisableFluidWorkerThread=True");
                }
                if (!HasOption(gameArgs, "DisableWorkerThreads"))
                {
                    gameArgs.Add("-DisableWorkerThreads=True");
                }

                if (config.ScriptedInput)
                {
                    AddIfMissing(gameArgs, "windowed", "-windowed");
                    AddIfMissing(gameArgs, "x", "-x=800");
                    AddIfMissing(gameArgs, "y", "-y=450");
                    AddIfMissing(gameArgs, "WindowX", config.IsPeerA ? "-WindowX=50" : "-WindowX=880");
                    AddIfMissing(gameArgs, "WindowY", "-WindowY=50");
                    AddIfMissing(gameArgs, "reset", "-reset");
                    AddIfMissing(gameArgs, "DirectLoad", "-DirectLoad=MatchSiteA");
                    AddIfMissing(gameArgs, "LocalMP", "-LocalMP=True");
                    AddIfMissing(gameArgs, "LocalMPReady", "-LocalMPReady=True");
                    AddIfMissing(gameArgs, "LocalMPHumanTeamA", "-LocalMPHumanTeamA=True");
                    AddIfMissing(gameArgs, "LocalMPHumanTeamB", "-LocalMPHumanTeamB=True");
                    AddIfMissing(gameArgs, "LocalMPUseItems", "-LocalMPUseItems=False");
                    AddIfMissing(gameArgs, "LocalMPUseConstellations", "-LocalMPUseConstellations=False");
                    AddIfMissing(gameArgs, "LocalMPIntroPresentation", "-LocalMPIntroPresentation=Skip");
                    AddIfMissing(gameArgs, "LocalMPTeamAIndex", "-LocalMPTeamAIndex=1");
                    AddIfMissing(gameArgs, "LocalMPTeamBIndex", "-LocalMPTeamBIndex=2");
                    AddIfMissing(gameArgs, "LocalMPTeamAPyreHealth", "-LocalMPTeamAPyreHealth=100");
                    AddIfMissing(gameArgs, "LocalMPTeamBPyreHealth", "-LocalMPTeamBPyreHealth=100");
                    AddIfMissing(gameArgs, "PlayerOneAI", "-PlayerOneAI=False");
                    AddIfMissing(gameArgs, "PlayerTwoAI", "-PlayerTwoAI=False");
                }

                PeerLogger.Info($"Launching Pyre.exe from '{pyreExePath}' with args: {string.Join(" ", gameArgs)}");

                MethodInfo entryPoint = pyreAssembly.EntryPoint;
                if (entryPoint == null)
                {
                    string err = "Pyre.exe has no managed entry point.";
                    PeerLogger.Error(err);
                    Console.Error.WriteLine(err);
                    return 3;
                }

                ParameterInfo[] parameters = entryPoint.GetParameters();
                object[] invokeArgs = parameters.Length == 1
                    ? new object[] { gameArgs.ToArray() }
                    : Array.Empty<object>();

                entryPoint.Invoke(null, invokeArgs);
                return 0;
            }
            catch (Exception ex)
            {
                PeerLogger.Error("Launcher fatal error: " + ex);
                Console.Error.WriteLine("Launcher fatal error: " + ex);
                return 1;
            }
        }

        private static ModConfig ParseArguments(string[] args, string sandboxRoot, out List<string> passthrough)
        {
            var config = new ModConfig();
            ApplyDefaultConfigJson(config, AppDomain.CurrentDomain.BaseDirectory);
            passthrough = new List<string>();
            bool localPortSet = config.LocalPort > 0;
            bool remotePortSet = false;
            bool anyCliSessionFlag = false;
            bool peerFlagSet = false;
            bool transportFlagSet = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];

                if (TryConsumeOption(args, ref i, "--peer", out string peerVal))
                {
                    peerFlagSet = true;
                    anyCliSessionFlag = true;
                    string normalized = peerVal.Trim().ToUpperInvariant();
                    if (normalized == "AUTO")
                    {
                        config.Peer = "A";
                        config.ExplicitPeer = false;
                    }
                    else if (normalized == "A" || normalized == "B")
                    {
                        config.Peer = normalized;
                        config.ExplicitPeer = true;
                    }
                    else
                    {
                        throw new ArgumentException($"Invalid --peer value '{peerVal}'. Expected 'A', 'B', or 'auto'.");
                    }
                }
                else if (TryConsumeOption(args, ref i, "--transport", out string transportVal))
                {
                    transportFlagSet = true;
                    anyCliSessionFlag = true;
                    string t = transportVal.Trim().ToLowerInvariant();
                    if (t != "local" && t != "stun-manual" && t != "stun" && t != "direct" && t != "lobby")
                    {
                        throw new ArgumentException($"Invalid --transport value '{transportVal}'. Expected 'lobby', 'local', 'stun-manual', or 'direct'.");
                    }
                    config.TransportMode = t;
                    if (t == "lobby")
                    {
                        anyCliSessionFlag = false;
                    }
                }
                else if (TryConsumeOption(args, ref i, "--direct", out string directVal))
                {
                    config.DirectRemote = directVal.Trim();
                    config.TransportMode = "direct";
                    transportFlagSet = true;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--remote-token", out string remoteTokenVal))
                {
                    config.RemoteToken = remoteTokenVal.Trim();
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--write-token-file", out string writeTokVal))
                {
                    config.WriteTokenFile = Path.GetFullPath(writeTokVal.Trim('"'));
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--read-token-file", out string readTokVal))
                {
                    config.ReadTokenFile = Path.GetFullPath(readTokVal.Trim('"'));
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--stun-server", out string stunSrvVal))
                {
                    config.StunServer = stunSrvVal.Trim();
                }
                else if (string.Equals(arg, "--host", StringComparison.OrdinalIgnoreCase))
                {
                    config.IsHostHint = true;
                }
                else if (string.Equals(arg, "--join", StringComparison.OrdinalIgnoreCase))
                {
                    config.IsHostHint = false;
                }
                else if (TryConsumeOption(args, ref i, "--local-port", out string localPortVal))
                {
                    if (!int.TryParse(localPortVal, out int port) || port < 0 || port > 65535)
                    {
                        throw new ArgumentException($"Invalid --local-port value '{localPortVal}'.");
                    }
                    config.LocalPort = port;
                    localPortSet = true;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--remote-port", out string remotePortVal))
                {
                    if (!int.TryParse(remotePortVal, out int port) || port <= 0 || port > 65535)
                    {
                        throw new ArgumentException($"Invalid --remote-port value '{remotePortVal}'.");
                    }
                    config.RemotePort = port;
                    remotePortSet = true;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--seed", out string seedVal))
                {
                    if (!int.TryParse(seedVal, out int seed))
                    {
                        throw new ArgumentException($"Invalid --seed value '{seedVal}'.");
                    }
                    config.Seed = seed;
                }
                else if (TryConsumeOption(args, ref i, "--delay", out string delayVal))
                {
                    if (!int.TryParse(delayVal, out int delay) || delay < 1 || delay > 30)
                    {
                        throw new ArgumentException($"Invalid --delay value '{delayVal}'.");
                    }
                    config.DelayFrames = delay;
                }
                else if (TryConsumeOption(args, ref i, "--target-ticks", out string targetTicksVal))
                {
                    if (!int.TryParse(targetTicksVal, out int targetTicks) || targetTicks < 0)
                    {
                        throw new ArgumentException($"Invalid --target-ticks value '{targetTicksVal}'.");
                    }
                    config.TargetTicks = targetTicks;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--latency-ms", out string latencyVal))
                {
                    if (!int.TryParse(latencyVal, out int latency) || latency < 0)
                    {
                        throw new ArgumentException($"Invalid --latency-ms value '{latencyVal}'.");
                    }
                    config.LatencyMs = latency;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--loss-pct", out string lossVal))
                {
                    if (!int.TryParse(lossVal, out int loss) || loss < 0 || loss > 100)
                    {
                        throw new ArgumentException($"Invalid --loss-pct value '{lossVal}'.");
                    }
                    config.LossPct = loss;
                    anyCliSessionFlag = true;
                }
                else if (string.Equals(arg, "--scripted-input", StringComparison.OrdinalIgnoreCase))
                {
                    config.ScriptedInput = true;
                    anyCliSessionFlag = true;
                }
                else if (TryConsumeOption(args, ref i, "--hash-csv", out string hashCsvVal))
                {
                    config.HashCsvPath = Path.GetFullPath(hashCsvVal.Trim('"'));
                }
                else if (TryConsumeOption(args, ref i, "--log-file", out string logFileVal))
                {
                    config.LogFilePath = Path.GetFullPath(logFileVal.Trim('"'));
                }
                else
                {
                    passthrough.Add(arg);
                }
            }

            if (anyCliSessionFlag)
            {
                config.AutoStartSession = true;
                if (!transportFlagSet)
                {
                    config.TransportMode = "local";
                }
                bool isStunOrDirect = !string.Equals(config.TransportMode, "local", StringComparison.OrdinalIgnoreCase);

                if (!localPortSet)
                {
                    config.LocalPort = isStunOrDirect ? 0 : (config.Peer == "B" ? 7778 : 7777);
                }
                if (!remotePortSet)
                {
                    config.RemotePort = config.Peer == "B" ? 7777 : 7778;
                }
            }
            else
            {
                // Zero-flag interactive menu/lobby launch: bind no UDP port until Online P2P PvP is opened
                config.AutoStartSession = false;
                config.TransportMode = "lobby";
                if (!peerFlagSet)
                {
                    config.ExplicitPeer = false;
                    config.Peer = "L";
                }
                if (!localPortSet)
                {
                    config.LocalPort = 0;
                }
            }

            if (string.IsNullOrWhiteSpace(config.LogFilePath))
            {
                string logSuffix = config.ExplicitPeer
                    ? ("peer-" + config.Peer)
                    : ("lobby-" + Process.GetCurrentProcess().Id);
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string preferredDir = IsDirectoryWritable(baseDir)
                    ? baseDir
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PyreP2P", "logs");
                config.LogFilePath = Path.Combine(preferredDir, $"pyre-p2p-{logSuffix}.log");
            }

            return config;
        }

        private static void ApplyDefaultConfigJson(ModConfig config, string baseDir)
        {
            try
            {
                string cfgPath = Path.Combine(baseDir, "config.json");
                if (!File.Exists(cfgPath))
                {
                    return;
                }

                string json = File.ReadAllText(cfgPath);
                if (TryReadJsonString(json, "stunServer", out string stun) && !string.IsNullOrWhiteSpace(stun))
                {
                    config.StunServer = stun.Trim();
                }
                if (TryReadJsonInt(json, "localPort", out int port) && port >= 0 && port <= 65535)
                {
                    config.LocalPort = port;
                }
                if (TryReadJsonInt(json, "defaultDelayFrames", out int delay) && delay >= 1 && delay <= 10)
                {
                    config.DelayFrames = delay;
                }
            }
            catch
            {
                // Ignore malformed optional config.json and fall back to built-in defaults
            }
        }

        private static bool TryReadJsonString(string json, string key, out string value)
        {
            value = null;
            var match = System.Text.RegularExpressions.Regex.Match(
                json,
                "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) return false;
            value = match.Groups[1].Value;
            return true;
        }

        private static bool TryReadJsonInt(string json, string key, out int value)
        {
            value = 0;
            var match = System.Text.RegularExpressions.Regex.Match(
                json,
                "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success && int.TryParse(match.Groups[1].Value, out value);
        }

        private static bool IsDirectoryWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".pyrep2p-write-probe-" + Process.GetCurrentProcess().Id);
                using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryConsumeOption(string[] args, ref int index, string optionName, out string value)
        {
            string current = args[index];

            if (string.Equals(current, optionName, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= args.Length)
                {
                    throw new ArgumentException($"Missing value for option '{optionName}'.");
                }
                value = args[++index];
                return true;
            }

            string prefix = optionName + "=";
            if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = current.Substring(prefix.Length);
                return true;
            }

            value = null;
            return false;
        }

        private static void AddIfMissing(List<string> args, string optionName, string fullArg)
        {
            if (!HasOption(args, optionName))
            {
                args.Add(fullArg);
            }
        }

        private static bool HasOption(List<string> args, string optionName)
        {
            foreach (string arg in args)
            {
                string trimmed = arg.TrimStart('-', '/');
                if (trimmed.Equals(optionName, StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith(optionName + ":", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
