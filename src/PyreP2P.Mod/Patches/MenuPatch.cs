using System;
using System.Collections.Generic;
using GSGE;
using GSGE.Code.GUI;
using GSGE.Code.GUI.Input;
using GSGE.Code.Players;
using HarmonyLib;
using Microsoft.Xna.Framework;
using PyreP2P.Mod.Lockstep;
using PyreP2P.Mod.UI;

namespace PyreP2P.Mod.Patches
{
    /// <summary>
    /// Injects the "Online P2P PvP" button into Pyre's Main Menu (PauseScreen with MainMenuScreen.xml),
    /// suppresses underlying menu inputs while the P2P Lobby or Disconnect modal is open,
    /// drives overlay updates/drawing, and enables 2-human online LocalMPScreen without physical gamepads.
    /// </summary>
    [HarmonyPatch(typeof(PauseScreen), MethodType.Constructor, new[] { typeof(ScreenManager), typeof(ControllerIndex), typeof(string) })]
    internal static class PauseScreenMainMenuButtonPatch
    {
        private static readonly AccessTools.FieldRef<MenuScreen, List<GUIComponent>> ComponentsRef =
            AccessTools.FieldRefAccess<MenuScreen, List<GUIComponent>>("m_components");

        private static void Postfix(PauseScreen __instance, ScreenManager screenManager, string styleXML)
        {
            if (!string.Equals(styleXML, "MainMenuScreen", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                GUIComponentButton localMp = __instance.LocalMPButton;
                if (localMp == null || localMp.Data == null)
                {
                    PeerLogger.Error("[MENU_PATCH] MainMenuScreen missing LocalMPButton or Data; cannot inject Online P2P PvP button.");
                    return;
                }

                // Clone LocalMPButton's ComponentData cleanly via Pyre's built-in ComponentData.Copy
                var clonedData = new ComponentData();
                clonedData.Copy(localMp.Data);
                clonedData.Name = "OnlineP2PButton";
                clonedData.AttachTo = null;
                clonedData.HelpTextId = null;
                clonedData.DisplayNameId = null;
                clonedData.AlternateHelpTextId = null;
                clonedData.AlternateDisplayNameId = null;
                clonedData.MouseAlternateHelpTextId = null;
                clonedData.X = 960f;
                clonedData.Y = 580f;
                clonedData.OffsetX = 0f;
                clonedData.OffsetY = 0f;

                var onlineBtn = new GUIComponentButton(__instance)
                {
                    Name = "OnlineP2PButton"
                };
                onlineBtn.SetParent(__instance);

                ComponentData.setupComponent(onlineBtn, clonedData);
                onlineBtn.setText("Online P2P PvP");
                onlineBtn.OnActivated = () =>
                {
                    PeerLogger.Info("[MENU_PATCH] 'Online P2P PvP' button activated!");
                    LobbyOverlay.Instance.Open(screenManager);
                };

                // Re-space the 6 visible Main Menu buttons cleanly so nothing overlaps MoveHintText (Y=975)
                SetButtonY(__instance.CampaignButton, 420f);
                SetButtonY(__instance.LocalMPButton, 500f);
                SetButtonY(onlineBtn, 580f);
                SetButtonY(__instance.SettingsButton, 660f);
                SetButtonY(__instance.AboutUsButton, 740f);
                SetButtonY(__instance.ExitButton, 820f);

                // Keep info icons aligned with their respective buttons
                if (__instance.CampaignInfo != null)
                {
                    __instance.CampaignInfo.setLocation(new Vector2(790f, 420f));
                }
                if (__instance.LocalMPInfo != null)
                {
                    __instance.LocalMPInfo.setLocation(new Vector2(810f, 500f));
                }

                // Insert directly after LocalMPButton so keyboard/gamepad vertical cycling order is natural
                List<GUIComponent> components = ComponentsRef(__instance);
                if (components != null)
                {
                    int idx = components.IndexOf(localMp);
                    if (idx >= 0)
                    {
                        components.Insert(idx + 1, onlineBtn);
                    }
                    else
                    {
                        components.Add(onlineBtn);
                    }
                }

                PeerLogger.Info("[MENU_PATCH] Injected 'Online P2P PvP' button into MainMenuScreen at (960, 580).");
            }
            catch (Exception ex)
            {
                PeerLogger.Error("[MENU_PATCH] Failed injecting Online P2P PvP button: " + ex);
            }
        }

        private static void SetButtonY(GUIComponentButton btn, float y)
        {
            if (btn == null)
            {
                return;
            }
            if (btn.Data != null)
            {
                btn.Data.AttachTo = null;
                btn.Data.X = 960f;
                btn.Data.Y = y;
                btn.Data.OffsetX = 0f;
                btn.Data.OffsetY = 0f;
            }
            btn.setLocation(new Vector2(960f, y));
            btn.OriginalLocation = new Vector2(960f, y);
        }
    }

    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.HandleScreenInput), new[] { typeof(GameScreen) })]
    internal static class SuppressScreenInputForOverlayPatch
    {
        private static bool Prefix()
        {
            if (LobbyOverlay.Instance.IsOpen || MatchHudOverlay.Instance.IsModalOpen)
            {
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(MenuScreen), nameof(MenuScreen.HandleInput), new[] { typeof(InputHandler) })]
    internal static class SuppressMenuScreenInputForOverlayPatch
    {
        private static bool Prefix()
        {
            if (LobbyOverlay.Instance.IsOpen || MatchHudOverlay.Instance.IsModalOpen)
            {
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(InputHandler), nameof(InputHandler.GetNumConnectedGamepads))]
    internal static class OnlineVersusGamepadCountPatch
    {
        private static void Postfix(ref int __result)
        {
            LockstepSession session = LockstepSession.Instance;
            if (session != null && session.IsOnlineLobbySession && __result < 1)
            {
                // Allow 2 human players on LocalMPScreen without requiring a physical controller
                __result = 1;
            }
        }
    }

    [HarmonyPatch(typeof(CursorManager), nameof(CursorManager.IsCursorUseable))]
    internal static class OnlineVersusCursorUseablePatch
    {
        private static void Postfix(ref bool __result)
        {
            LockstepSession session = LockstepSession.Instance;
            if (session != null && session.IsOnlineLobbySession)
            {
                ScreenManager sm = App.GetScreenManager();
                if (sm != null && sm.HasNonGameplayScreen())
                {
                    __result = true;
                }
            }
        }
    }

    [HarmonyPatch(typeof(ScreenManager), "updateInternal", new[] { typeof(float) })]
    internal static class ScreenManagerOverlayUpdatePatch
    {
        private static void Postfix()
        {
            LobbyOverlay.Instance.Update();
            MatchHudOverlay.Instance.Update();
        }
    }

    [HarmonyPatch(typeof(ScreenManager), nameof(ScreenManager.Draw), new[] { typeof(float) })]
    internal static class ScreenManagerOverlayDrawPatch
    {
        private static void Postfix(ScreenManager __instance)
        {
            if (__instance == null || __instance.SpriteBatch == null)
            {
                return;
            }

            MatchHudOverlay.Instance.Draw(__instance.SpriteBatch);
            LobbyOverlay.Instance.Draw(__instance.SpriteBatch);
        }
    }
}
