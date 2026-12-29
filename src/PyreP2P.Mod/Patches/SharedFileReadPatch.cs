using System;
using System.IO;
using System.Reflection;
using GSGE.Code.Platform;
using HarmonyLib;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Fixes multi-instance file-lock collisions on shared Content\ packages.
    /// Game.Windows.WindowsFile.Internal_CreateStream opens FileType.Package streams with FileShare.None
    /// (verified in ref/PyreExeDecompiled/Game.Windows/WindowsFile.cs:30), causing a second local peer
    /// sharing a Content junction to fail with IOException when loading .pkg archives concurrently.
    /// </summary>
    [HarmonyPatch]
    internal static class SharedFileReadPatch
    {
        private static MethodBase TargetMethod()
        {
            Type windowsFileType = AccessTools.TypeByName("Game.Windows.WindowsFile");
            if (windowsFileType == null)
            {
                throw new InvalidOperationException("Could not resolve type 'Game.Windows.WindowsFile'. Ensure Pyre.exe is loaded before Harmony.PatchAll().");
            }

            MethodInfo method = AccessTools.Method(
                windowsFileType,
                "Internal_CreateStream",
                new[] { typeof(string), typeof(PlatformFile.FileType) });

            if (method == null)
            {
                throw new InvalidOperationException("Could not resolve Game.Windows.WindowsFile.Internal_CreateStream(string, FileType).");
            }

            return method;
        }

        private static bool Prefix(string filename, PlatformFile.FileType fileType, ref Stream __result)
        {
            string path = PlatformFile.CleanPath(filename);
            __result = fileType != PlatformFile.FileType.Normal
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true)
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
    }
}
