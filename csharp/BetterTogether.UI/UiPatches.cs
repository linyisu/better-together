using HarmonyLib;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    [HarmonyPatch(typeof(MainMenuOptions), nameof(MainMenuOptions.ConfigureNavigation))]
    internal static class MainMenuOptionsConfigureNavPatch
    {
        private static void Postfix()
        {
            NativeCoopMenuManager.Instance?.RepairMainMenuNavigation();
        }
    }

    [HarmonyPatch(typeof(MenuButtonList), nameof(MenuButtonList.SetupActive))]
    internal static class MenuButtonListSetupActivePatch
    {
        private static void Prefix(MenuButtonList __instance)
        {
            NativeCoopMenuManager.Instance?.OnBeforeMenuButtonListSetup(__instance);
        }

        private static void Postfix(MenuButtonList __instance)
        {
            NativeCoopMenuManager.Instance?.OnAfterMenuButtonListSetup(__instance);
        }
    }

    /// <summary>
    /// Keeps our Pause Menu "联机" button as a 100% genuine PauseMenuButton (preserving native cursors,
    /// flashEffect, audio, sizing, and OnCancel unpause) while routing OnSubmit to OpenCoopFromPause.
    /// </summary>
    [HarmonyPatch(typeof(PauseMenuButton), nameof(PauseMenuButton.OnSubmit))]
    internal static class PauseMenuButtonSubmitPatch
    {
        private static bool Prefix(PauseMenuButton __instance)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsPauseCoopButton(__instance))
            {
                mgr.TriggerPauseCoopSubmit(__instance);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Captures value changes on all cloned native MenuOptionHorizontal ("< 左右切换 >") rows.
    /// </summary>
    [HarmonyPatch(typeof(MenuOptionHorizontal), "UpdateSetting")]
    internal static class MenuOptionHorizontalUpdateSettingPatch
    {
        private static void Postfix(MenuOptionHorizontal __instance)
        {
            NativeCoopMenuManager.Instance?.OnHorizontalOptionChanged(__instance);
        }
    }

    /// <summary>
    /// Intercepts UIManager.UIGoBack when our Coop MenuScreen or Coop Settings MenuScreen is open
    /// so Esc / Gamepad B / X backs out natively with cancel audio and vibration.
    /// </summary>
    [HarmonyPatch(typeof(UIManager), nameof(UIManager.UIGoBack))]
    internal static class UIManagerGoBackPatch
    {
        private static bool Prefix(ref bool __result)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.HandleBackNavigation();
                __result = true;
                return false;
            }
            return true;
        }
    }
}
