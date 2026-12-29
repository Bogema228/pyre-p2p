using System;
using System.Collections.Generic;
using System.Globalization;
using GSGE;
using GSGE.Code.Things;
using HarmonyLib;
using Microsoft.Xna.Framework;
using PyreP2P.Mod.Lockstep;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Logs [Tick, ExileCount, OrbX, OrbY] every 60 ticks during non-lockstep / boot ticks.
    /// Once LockstepSession is active, LockstepSession handles per-30-tick hash CSV and periodic log summaries.
    /// </summary>
    [HarmonyPatch(typeof(ScreenManager), "updateInternal", new[] { typeof(float) })]
    internal static class SimulationLoggerPatch
    {
        private static int _lastLoggedTick = -1;

        private static void Postfix()
        {
            if (LockstepSession.Instance != null && LockstepSession.Instance.IsSimulationActive)
            {
                return;
            }

            int tick = ScreenManager.Frame;
            if (tick <= 0 || tick == _lastLoggedTick || (tick % 60) != 0)
            {
                return;
            }

            _lastLoggedTick = tick;

            try
            {
                List<PlayerUnit> exiles = UnitManager.GetPlayerControlled();
                int exileCount = exiles != null ? exiles.Count : 0;

                Thing orb = Ball.Get();
                float orbX = 0f;
                float orbY = 0f;
                if (orb != null)
                {
                    Vector2 loc = orb.Location;
                    orbX = loc.X;
                    orbY = loc.Y;
                }

                string line = string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0}, {1}, {2:F2}, {3:F2}] (WorldFrame={4}, WorldRunning={5}, HasOrb={6})",
                    tick,
                    exileCount,
                    orbX,
                    orbY,
                    World.getFrame(),
                    World.isRunning(),
                    orb != null);

                PeerLogger.Info(line);
            }
            catch (Exception ex)
            {
                PeerLogger.Error("SimulationLoggerPatch exception: " + ex);
            }
        }
    }
}
