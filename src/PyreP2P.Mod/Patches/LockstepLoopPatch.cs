using System;
using System.Diagnostics;
using System.Threading;
using GSGE;
using GSGE.Code.GUI;
using GSGE.Code.Rendering;
using HarmonyLib;
using PyreP2P.Mod.Lockstep;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Enforces lockstep synchronization barrier, fixed timestep (1/60s), and per-tick input gating.
    /// Eliminates Pyre's variable short-step branch in App.UpdateAndDraw (ref/EngineDecompiled/GSGE/App.cs:308-314).
    /// Also pauses lockstep cleanly while LoadScreen streams a Rite map, and avoids hanging on peer disconnect.
    /// </summary>
    [HarmonyPatch(typeof(World), nameof(World.begin))]
    internal static class WorldBeginMapLoadPatch
    {
        private static void Prefix()
        {
            LockstepSession session = LockstepSession.Instance;
            if (session != null && !session.IsPeerDisconnected)
            {
                session.IsLoadingMap = true;
                session.ResetDisconnectTimer();
                PeerLogger.Info("World.begin() entered — pausing lockstep & disconnect timer during map load.");
            }
        }

        private static void Postfix()
        {
            LockstepSession session = LockstepSession.Instance;
            if (session != null && !session.IsPeerDisconnected)
            {
                session.ResetDisconnectTimer();
                session.PumpNetworkAndKeepalive();
            }
        }
    }

    [HarmonyPatch(typeof(World), nameof(World.BeginWorld))]
    internal static class WorldBeginWorldBarrierPatch
    {
        private static readonly Action<double> SetScreenElapsedTime =
            AccessTools.MethodDelegate<Action<double>>(AccessTools.PropertySetter(typeof(ScreenManager), nameof(ScreenManager.ElapsedTime)));

        private static readonly Action<int> SetScreenFrame =
            AccessTools.MethodDelegate<Action<int>>(AccessTools.PropertySetter(typeof(ScreenManager), nameof(ScreenManager.Frame)));

        private static readonly Action<float> SetWorldElapsedTime =
            AccessTools.MethodDelegate<Action<float>>(AccessTools.PropertySetter(typeof(World), nameof(World.ElapsedTime)));

        private static void Prefix()
        {
            LockstepSession session = LockstepSession.Instance;
            if (session == null || session.IsPeerDisconnected)
            {
                return;
            }

            // Force deterministic input & synchronous fluid simulation before match scripts run
            bool scripted = session.Config != null && session.Config.ScriptedInput;
            ConfigOptions.UseMouse = !scripted;
            ConfigOptions.DirectControl = true;
            ConfigOptions.AllowControlHotSwap = false;
            ConfigOptions.PlayerOneAI = false;
            ConfigOptions.PlayerTwoAI = false;
            ConfigOptions.DisableFluidWorkerThread = true;

            // Block until both peers finish loading and agree on (MatchSeed, DelayFrames, BarrierId)
            if (!session.WaitForMatchBarrier())
            {
                return;
            }

            // Zero all simulation clocks on both peers right before OnAnyLoad / StartLocalMP fires
            SetScreenElapsedTime?.Invoke(0.0);
            SetScreenFrame?.Invoke(0);
            SetWorldElapsedTime?.Invoke(0f);

            if (ScriptManager.LuaInterface != null)
            {
                try
                {
                    ScriptManager.LuaInterface.DoString("_worldTime = 0; _screenTime = 0;");
                    if (scripted)
                    {
                        ScriptManager.LuaInterface.DoString(
                            "DebugDraftTeamALastDraftPicks = { 1, 2, 3 }; DebugDraftTeamBLastDraftPicks = { 1, 2, 3 };");
                    }
                }
                catch (Exception ex)
                {
                    PeerLogger.Error("Error syncing Lua clocks at BeginWorld: " + ex);
                }
            }
        }
    }

    [HarmonyPatch(typeof(World), nameof(World.start))]
    internal static class WorldStartActivateLockstepPatch
    {
        private static void Postfix()
        {
            LockstepSession session = LockstepSession.Instance;
            if (session == null || session.IsPeerDisconnected)
            {
                return;
            }

            string mapName = World.getMap()?.getName() ?? "<unknown>";
            session.IsSimulationActive = true;

            // Enable live hash verification on actual Rite maps (not Campaign boot backdrop)
            bool isRiteMap = !string.Equals(mapName, "Campaign", StringComparison.OrdinalIgnoreCase);
            if (isRiteMap || (session.Config != null && session.Config.ScriptedInput))
            {
                session.IsMatchActive = true;
            }

            PeerLogger.Info($"Lockstep simulation activated at World.start() (Map={mapName}, IsMatchActive={session.IsMatchActive})");
        }
    }

    [HarmonyPatch(typeof(App), nameof(App.UpdateAndDraw), new[] { typeof(float) })]
    internal static class AppUpdateAndDrawLockstepPatch
    {
        private const float MaxAccumSeconds = LockstepSession.FixedDt * 4f;
        private const int MaxStepsPerFrame = 4;

        private static readonly AccessTools.FieldRef<App, float> AccumRef =
            AccessTools.FieldRefAccess<App, float>("_accum");

        private static readonly AccessTools.FieldRef<App, float> TimeScaleRef =
            AccessTools.FieldRefAccess<App, float>("_TimeScale");

        private static readonly AccessTools.FieldRef<App, bool> CanWriteRef =
            AccessTools.FieldRefAccess<App, bool>("canWrite");

        private static readonly AccessTools.FieldRef<App, int> LoadingSkipRenderFramesRef =
            AccessTools.FieldRefAccess<App, int>("_loadingSkipRenderFrames");

        private static readonly AccessTools.FieldRef<App, int> SkippedFramesRef =
            AccessTools.FieldRefAccess<App, int>("_skippedFrames");

        private static readonly Action<App, bool> SetIsLastUpdate =
            AccessTools.MethodDelegate<Action<App, bool>>(AccessTools.PropertySetter(typeof(App), nameof(App.IsLastUpdate)));

        private static readonly Action<App, float> CallUpdate =
            AccessTools.MethodDelegate<Action<App, float>>(AccessTools.Method(typeof(App), "Update", new[] { typeof(float) }));

        private static readonly Action<App, float> CallDraw =
            AccessTools.MethodDelegate<Action<App, float>>(AccessTools.Method(typeof(App), "Draw", new[] { typeof(float) }));

        private static long _lastStallDrawTimestamp;

        private static bool Prefix(App __instance, float elapsedSeconds)
        {
            LockstepSession session = LockstepSession.Instance;
            if (session == null || !session.IsSimulationActive)
            {
                session?.PumpNetwork();
                return true;
            }

            // Never hang the game loop once peer disconnect is detected; let the UI/banner remain responsive
            if (session.IsPeerDisconnected)
            {
                return true;
            }

            // Pause lockstep stepping while LoadScreen streams an arena from disk, keeping UDP alive
            ScreenManager sm = App.GetScreenManager();
            if (session.IsLoadingMap || (sm != null && sm.HasScreen(typeof(LoadScreen))) || World.IsBeginRequested)
            {
                session.ResetDisconnectTimer();
                session.PumpNetworkAndKeepalive();
                return true;
            }

            __instance.UpdateCursor();

            float dt = LockstepSession.FixedDt;
            float scaled = elapsedSeconds * TimeScaleRef(__instance);
            if (scaled < 0f || float.IsNaN(scaled) || float.IsInfinity(scaled))
            {
                scaled = 0f;
            }

            ref float accum = ref AccumRef(__instance);
            accum += scaled;
            if (accum > MaxAccumSeconds)
            {
                accum = MaxAccumSeconds;
            }

            int stepsExecuted = 0;
            bool tickedAny = false;
            bool ranLastUpdate = false;
            bool stalled = false;

            while (accum >= dt && stepsExecuted < MaxStepsPerFrame)
            {
                if (!session.TryBeginTick())
                {
                    if (accum > dt * 2f)
                    {
                        accum = dt * 2f;
                    }
                    stalled = true;
                    break;
                }

                if (!tickedAny)
                {
                    PerfDash.Tick();
                    tickedAny = true;
                }

                bool isLast = (accum - dt) < dt || (stepsExecuted + 1) >= MaxStepsPerFrame;
                SetIsLastUpdate(__instance, isLast);
                ranLastUpdate = isLast;

                CallUpdate(__instance, dt);
                session.EndTick();

                accum -= dt;
                stepsExecuted++;
            }

            if (accum < 0f)
            {
                accum = 0f;
            }

            if (!tickedAny)
            {
                session.PumpNetwork();
                if (stalled)
                {
                    // If disconnect triggered during stall, let normal loop render the banner next frame
                    if (session.CheckDisconnectTimeout())
                    {
                        return true;
                    }

                    // Keep rendering at ~20fps while stalled so HUD stays responsive
                    long now = Stopwatch.GetTimestamp();
                    if ((now - _lastStallDrawTimestamp) * 1000.0 / Stopwatch.Frequency >= 50.0 && CanWriteRef(__instance))
                    {
                        _lastStallDrawTimestamp = now;
                        if (World.isInProgress())
                        {
                            World.StartPreDraw();
                        }
                        CallDraw(__instance, 0f);
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }
                return false;
            }

            __instance.UpdateCursor();

            int loadingSkip = LoadingSkipRenderFramesRef(__instance);
            if (loadingSkip > 0)
            {
                ref int skipped = ref SkippedFramesRef(__instance);
                if (++skipped < loadingSkip)
                {
                    return false;
                }
                skipped = 0;
            }

            if (CanWriteRef(__instance))
            {
                if (!ranLastUpdate)
                {
                    World.StartPreDraw();
                }
                CallDraw(__instance, dt);
            }

            return false;
        }
    }
}
