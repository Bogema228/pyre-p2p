using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using GSGE;
using GSGE.Code.Things;
using Microsoft.Xna.Framework;
using NLua;

namespace PyreP2P.Mod.Determinism
{
    public struct StateSnapshot
    {
        public int Tick;
        public uint StateHash;
        public int OrbXBits;
        public int OrbYBits;
        public int OrbVXBits;
        public int OrbVYBits;
        public int LeftPyreHP;
        public int RightPyreHP;
        public string RngState;
        public string ExileSummary;
    }

    /// <summary>
    /// Computes deterministic 32-bit CRC32 state hashes over sorted exiles, orb, pyre HPs, banish timers,
    /// and PRNG state, and logs per-30-tick CSV checkpoints.
    /// </summary>
    public sealed class StateHasher : IDisposable
    {
        private static readonly uint[] CrcTable = BuildCrc32Table();
        private readonly List<PlayerUnit> _sortedExiles = new List<PlayerUnit>(8);
        private readonly StringBuilder _summaryBuilder = new StringBuilder(512);
        private StreamWriter _csvWriter;

        public void InitializeCsv(string csvPath)
        {
            if (string.IsNullOrWhiteSpace(csvPath))
            {
                return;
            }

            string dir = Path.GetDirectoryName(csvPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var fs = new FileStream(csvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _csvWriter = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
            _csvWriter.WriteLine("Tick,StateHash,OrbX,OrbY,OrbVX,OrbVY,LeftPyreHP,RightPyreHP,RngState,ExileSummary");
        }

        public StateSnapshot CaptureAndLog(int tick)
        {
            uint crc = 0xFFFFFFFFu;

            // 1. Gather & sort all PlayerUnits by entity Id
            _sortedExiles.Clear();
            List<PlayerUnit> rawExiles = UnitManager.GetPlayerControlled();
            if (rawExiles != null)
            {
                for (int i = 0; i < rawExiles.Count; i++)
                {
                    if (rawExiles[i] != null)
                    {
                        _sortedExiles.Add(rawExiles[i]);
                    }
                }
            }
            _sortedExiles.Sort((a, b) => a.Id.CompareTo(b.Id));

            _summaryBuilder.Clear();
            HashInt32(ref crc, _sortedExiles.Count);

            for (int i = 0; i < _sortedExiles.Count; i++)
            {
                PlayerUnit u = _sortedExiles[i];
                Vector2 loc = u.Location;
                Vector2 vel = u.Physics != null ? u.Physics.Velocity : Vector2.Zero;
                float z = u.getZLocation();
                int alive = u.isAlive() ? 1 : 0;
                float respawnTimer = ReadRespawnTimer(u);

                int xBits = FloatToBits(loc.X);
                int yBits = FloatToBits(loc.Y);
                int vxBits = FloatToBits(vel.X);
                int vyBits = FloatToBits(vel.Y);
                int zBits = FloatToBits(z);
                int respawnBits = FloatToBits(respawnTimer);

                HashInt32(ref crc, u.Id);
                HashInt32(ref crc, xBits);
                HashInt32(ref crc, yBits);
                HashInt32(ref crc, vxBits);
                HashInt32(ref crc, vyBits);
                HashInt32(ref crc, zBits);
                HashInt32(ref crc, alive);
                HashInt32(ref crc, respawnBits);

                if (i > 0)
                {
                    _summaryBuilder.Append(';');
                }
                _summaryBuilder.Append(u.Id)
                    .Append(':').Append(xBits)
                    .Append(':').Append(yBits)
                    .Append(':').Append(vxBits)
                    .Append(':').Append(vyBits)
                    .Append(':').Append(alive)
                    .Append(':').Append(respawnBits);
            }

            // 2. Orb state
            Thing orb = Ball.Get();
            int orbXBits = 0, orbYBits = 0, orbVXBits = 0, orbVYBits = 0, orbZBits = 0, orbCarrier = -1;
            if (orb != null)
            {
                Vector2 oloc = orb.Location;
                Vector2 ovel = orb.Physics != null ? orb.Physics.Velocity : Vector2.Zero;
                orbXBits = FloatToBits(oloc.X);
                orbYBits = FloatToBits(oloc.Y);
                orbVXBits = FloatToBits(ovel.X);
                orbVYBits = FloatToBits(ovel.Y);
                orbZBits = FloatToBits(orb.getZLocation());
                orbCarrier = orb.AttachedTo != null ? orb.AttachedTo.Id : -1;
            }
            HashInt32(ref crc, orb != null ? orb.Id : -1);
            HashInt32(ref crc, orbXBits);
            HashInt32(ref crc, orbYBits);
            HashInt32(ref crc, orbVXBits);
            HashInt32(ref crc, orbVYBits);
            HashInt32(ref crc, orbZBits);
            HashInt32(ref crc, orbCarrier);

            // 3. Pyre HPs from Lua TeamA / TeamB
            int leftPyreHp = ReadTeamPyreHealth("TeamA");
            int rightPyreHp = ReadTeamPyreHealth("TeamB");
            HashInt32(ref crc, leftPyreHp);
            HashInt32(ref crc, rightPyreHp);

            // 4. Shared PRNG state
            ulong rngState = DeterministicRandom.Shared.State;
            long rngCalls = DeterministicRandom.Shared.CallCount;
            HashUInt64(ref crc, rngState);
            HashUInt64(ref crc, (ulong)rngCalls);

            uint finalHash = crc ^ 0xFFFFFFFFu;
            string rngSummary = string.Format(CultureInfo.InvariantCulture, "{0:X16}_{1}", rngState, rngCalls);
            string exileSummary = _summaryBuilder.ToString();

            var snapshot = new StateSnapshot
            {
                Tick = tick,
                StateHash = finalHash,
                OrbXBits = orbXBits,
                OrbYBits = orbYBits,
                OrbVXBits = orbVXBits,
                OrbVYBits = orbVYBits,
                LeftPyreHP = leftPyreHp,
                RightPyreHP = rightPyreHp,
                RngState = rngSummary,
                ExileSummary = exileSummary
            };

            if (_csvWriter != null)
            {
                _csvWriter.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0},{1:X8},{2},{3},{4},{5},{6},{7},{8},{9}",
                    snapshot.Tick,
                    snapshot.StateHash,
                    snapshot.OrbXBits,
                    snapshot.OrbYBits,
                    snapshot.OrbVXBits,
                    snapshot.OrbVYBits,
                    snapshot.LeftPyreHP,
                    snapshot.RightPyreHP,
                    snapshot.RngState,
                    snapshot.ExileSummary));
            }

            return snapshot;
        }

        private static float ReadRespawnTimer(PlayerUnit unit)
        {
            try
            {
                LuaTable lua = unit.AttachedLua;
                if (lua == null)
                {
                    return -1f;
                }
                object val = lua["RespawnTimer"];
                if (val == null)
                {
                    return -1f;
                }
                return Convert.ToSingle(val, CultureInfo.InvariantCulture);
            }
            catch
            {
                return -1f;
            }
        }

        private static int ReadTeamPyreHealth(string teamGlobalName)
        {
            try
            {
                Lua lua = ScriptManager.LuaInterface;
                if (lua == null)
                {
                    return -1;
                }
                LuaTable team = lua.GetTable(teamGlobalName);
                if (team == null)
                {
                    return -1;
                }
                object val = team["PyreHealth"];
                if (val == null)
                {
                    return -1;
                }
                return Convert.ToInt32(Math.Round(Convert.ToDouble(val, CultureInfo.InvariantCulture)));
            }
            catch
            {
                return -1;
            }
        }

        public static int FloatToBits(float value)
        {
            // Normalize -0.0f to +0.0f only if desired; preserve exact IEEE bits for strict determinism.
            byte[] bytes = BitConverter.GetBytes(value);
            return BitConverter.ToInt32(bytes, 0);
        }

        private static void HashInt32(ref uint crc, int v)
        {
            uint u = (uint)v;
            crc = (crc >> 8) ^ CrcTable[(crc ^ (u & 0xFF)) & 0xFF];
            crc = (crc >> 8) ^ CrcTable[(crc ^ ((u >> 8) & 0xFF)) & 0xFF];
            crc = (crc >> 8) ^ CrcTable[(crc ^ ((u >> 16) & 0xFF)) & 0xFF];
            crc = (crc >> 8) ^ CrcTable[(crc ^ ((u >> 24) & 0xFF)) & 0xFF];
        }

        private static void HashUInt64(ref uint crc, ulong u)
        {
            HashInt32(ref crc, (int)(u & 0xFFFFFFFFUL));
            HashInt32(ref crc, (int)(u >> 32));
        }

        private static uint[] BuildCrc32Table()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        public void Dispose()
        {
            if (_csvWriter != null)
            {
                try { _csvWriter.Dispose(); } catch { }
                _csvWriter = null;
            }
        }
    }
}
