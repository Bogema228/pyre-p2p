using GSGE;
using HarmonyLib;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Keeps Pyre's simulation and screen manager updating at full rate when the game window is unfocused.
    /// Targets verified in ref/EngineDecompiled/GSGE/App.cs, ScreenManager.cs, and ConfigOptions.cs.
    /// </summary>
    [HarmonyPatch(typeof(App), nameof(App.IsActive), MethodType.Setter)]
    internal static class AppSetIsActivePatch
    {
        private static void Prefix(ref bool value)
        {
            value = true;
        }
    }

    [HarmonyPatch(typeof(App), nameof(App.IsActive), MethodType.Getter)]
    internal static class AppGetIsActivePatch
    {
        private static bool Prefix(ref bool __result)
        {
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(ConfigOptions), nameof(ConfigOptions.RequireFocusToUpdate), MethodType.Getter)]
    internal static class ConfigOptionsRequireFocusPatch
    {
        private static bool Prefix(ref bool __result)
        {
            __result = false;
            return false;
        }
    }
}
