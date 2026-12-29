using System;
using System.Collections.Generic;
using System.Reflection;
using GSGE;
using GSGE.Code.GUI;
using GSGE.Code.Things;
using GSGE.Rendering;
using HarmonyLib;
using Microsoft.Xna.Framework;
using PyreP2P.Mod.Determinism;
using PyreP2P.Mod.Lockstep;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Routes all C# gameplay RNG (GSGE.Deterministic) and Lua math.random through DeterministicRandom.Shared,
    /// isolates purely cosmetic VFX/animation/camera RNG onto DeterministicRandom.Visual,
    /// and wraps Lua's global pairs() in deterministic sorted-key iteration order.
    /// Verified in ref/EngineDecompiled/GSGE/Deterministic.cs, RandomMath.cs, and ScriptManager.cs:544-645.
    /// </summary>
    [HarmonyPatch(typeof(Deterministic), "random", MethodType.Getter)]
    internal static class DeterministicGetRandomPatch
    {
        private static bool Prefix(ref Random __result)
        {
            __result = CosmeticRngScope.IsActive
                ? DeterministicRandom.Visual
                : DeterministicRandom.Shared;
            return false;
        }
    }

    [HarmonyPatch]
    internal static class CosmeticRngScopePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>
            {
                AccessTools.Method(typeof(AnimationManager), nameof(AnimationManager.Update), new[] { typeof(float) }),
                AccessTools.Method(typeof(AnimationManager), nameof(AnimationManager.CreateCustom),
                    new[] { typeof(AnimationData), typeof(Vector2), typeof(float), typeof(AnimationManager), typeof(bool), typeof(bool) }),
                AccessTools.Method(typeof(AnimationManager), nameof(AnimationManager.CreateCustom),
                    new[] { typeof(AnimationData), typeof(Thing), typeof(float), typeof(AnimationManager), typeof(bool), typeof(bool) }),
                AccessTools.Method(typeof(Animation), "Init", Type.EmptyTypes),
                AccessTools.Method(typeof(Animation), "SetupDuration", Type.EmptyTypes),
                AccessTools.Method(typeof(Animation), nameof(Animation.InitColor), new[] { typeof(Color) }),
                AccessTools.Method(typeof(Animation), "UpdateVfx", new[] { typeof(float) }),
                AccessTools.Method(typeof(Animation), "Loop", Type.EmptyTypes),
                AccessTools.Method(typeof(Animation), nameof(Animation.SetRandomAttachOffset), Type.EmptyTypes),
                AccessTools.Method(typeof(BookAnimation), "setFrames", Type.EmptyTypes),
                AccessTools.Method(typeof(BookAnimation), "chooseRandomFrame", Type.EmptyTypes),
                AccessTools.Method(typeof(SlideAnimation), "slideStart", Type.EmptyTypes),
                AccessTools.Method(typeof(SkeletonAnimation), "InitSkeleton", Type.EmptyTypes),
                AccessTools.Method(typeof(VisualFxManager), nameof(VisualFxManager.Update), new[] { typeof(float) }),
                AccessTools.Method(typeof(FlyerComponent), nameof(FlyerComponent.Update), new[] { typeof(float) }),
                AccessTools.Method(typeof(RainComponent), nameof(RainComponent.Update), new[] { typeof(float) }),
                AccessTools.Method(typeof(Particle), nameof(Particle.Update), new[] { typeof(float), typeof(float), typeof(float), typeof(float) }),
                AccessTools.Method(typeof(Particle), "randomIsometricAngle", Type.EmptyTypes),
                AccessTools.Method(typeof(Camera), nameof(Camera.update), new[] { typeof(float) }),
                AccessTools.Method(typeof(Camera), nameof(Camera.shake), new[] { typeof(float), typeof(float) }),
                AccessTools.Method(typeof(Camera), nameof(Camera.shake), new[] { typeof(float), typeof(float), typeof(float) }),
                AccessTools.Method(typeof(Camera), nameof(Camera.updateShake), new[] { typeof(float) }),
                AccessTools.Method(typeof(Unit), nameof(Unit.SetNextFidgetTime), Type.EmptyTypes),
                AccessTools.Method(typeof(OffsetHelper), nameof(OffsetHelper.init), new[] { typeof(float), typeof(float) }),
                AccessTools.Method(typeof(OffsetHelper), "pickAngle", Type.EmptyTypes),
                AccessTools.Method(typeof(SpeechComponent), nameof(SpeechComponent.PlayWithChance), new[] { typeof(SoundCue), typeof(float) }),
                AccessTools.Method(typeof(GUIComponent), nameof(GUIComponent.randomizeWobbleShift), new[] { typeof(int) }),
                AccessTools.Method(typeof(MenuScreen), nameof(MenuScreen.GetRandomUseableComponent), Type.EmptyTypes),
                AccessTools.Constructor(typeof(Dissolver), new[] { typeof(float), typeof(bool) }),
            };

            foreach (MethodBase m in targets)
            {
                if (m != null)
                {
                    yield return m;
                }
            }
        }

        private static void Prefix()
        {
            CosmeticRngScope.Enter();
        }

        private static Exception Finalizer(Exception __exception)
        {
            CosmeticRngScope.Exit();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(Deterministic), nameof(Deterministic.RandomSeed), new[] { typeof(int) })]
    internal static class DeterministicRandomSeedPatch
    {
        private static bool Prefix(int seed)
        {
            // Once lockstep has locked the agreed handshake seed, ignore non-deterministic
            // engine reseeds (e.g. Environment.TickCount).
            if (LockstepSession.Instance != null && LockstepSession.Instance.IsSeedLocked)
            {
                return false;
            }

            DeterministicRandom.Shared.Reset(seed);
            return false;
        }
    }

    [HarmonyPatch(typeof(RandomMath), "random", MethodType.Getter)]
    internal static class RandomMathGetRandomPatch
    {
        private static bool Prefix(ref Random __result)
        {
            __result = DeterministicRandom.Visual;
            return false;
        }
    }

    [HarmonyPatch(typeof(ScriptManager), "InitLua")]
    internal static class ScriptManagerInitLuaPatch
    {
        private const string DeterministicPairsLua = @"
do
    local _raw_next = next
    local _raw_pairs = pairs
    local _raw_ipairs = ipairs
    local _raw_type = type
    local _raw_getmetatable = getmetatable
    local _raw_rawget = rawget
    local _table_sort = table.sort

    local _typeOrder = {
        number = 1,
        string = 2,
        boolean = 3,
        table = 4,
        ['function'] = 5,
        thread = 6,
        userdata = 7
    }

    local _objIdCounter = 0
    local _objIds = setmetatable({}, { __mode = 'k' })
    local function _getObjId(k)
        local id = _objIds[k]
        if id == nil then
            _objIdCounter = _objIdCounter + 1
            id = _objIdCounter
            _objIds[k] = id
        end
        return id
    end

    local function _compareKeys(a, b)
        local ta = _raw_type(a)
        local tb = _raw_type(b)
        if ta ~= tb then
            return (_typeOrder[ta] or 99) < (_typeOrder[tb] or 99)
        end
        if ta == 'number' or ta == 'string' then
            return a < b
        elseif ta == 'boolean' then
            return (not a) and b
        else
            return _getObjId(a) < _getObjId(b)
        end
    end

    pairs = function(t)
        local mt = _raw_getmetatable(t)
        if mt ~= nil and mt.__pairs ~= nil then
            return mt.__pairs(t)
        end

        -- Fast path for pure contiguous sequences (e.g. _threads, TeamAObjectIds, AssignedCharacters)
        local n = #t
        local count = 0
        for _ in _raw_next, t, nil do
            count = count + 1
        end
        if count == 0 then
            return _raw_next, t, nil
        end
        if count == n then
            return _raw_ipairs(t)
        end

        local keys = {}
        local idx = 0
        for k in _raw_next, t, nil do
            idx = idx + 1
            keys[idx] = k
        end
        _table_sort(keys, _compareKeys)

        local i = 0
        return function(tbl)
            while i < idx do
                i = i + 1
                local k = keys[i]
                local v = _raw_rawget(tbl, k)
                if v ~= nil then
                    return k, v
                end
            end
            return nil
        end, t, nil
    end

    -- Prevent any Lua script from reseeding with non-deterministic wall-clock values
    math.randomseed = function(seed) end
end
";

        private static void Postfix()
        {
            if (ScriptManager.LuaInterface == null)
            {
                return;
            }

            try
            {
                ScriptManager.LuaInterface.DoString(DeterministicPairsLua);

                if (ModEntry.Config != null && ModEntry.Config.ScriptedInput)
                {
                    ScriptManager.LuaInterface.DoString(
                        "DebugDraftTeamALastDraftPicks = { 1, 2, 3 }; DebugDraftTeamBLastDraftPicks = { 1, 2, 3 };");
                }

                PeerLogger.Info("Installed deterministic Lua pairs() wrapper and RNG guards.");
            }
            catch (Exception ex)
            {
                PeerLogger.Error("Failed to install deterministic Lua wrappers: " + ex);
            }
        }
    }
}
