using HarmonyLib;

namespace BetterTogether.UI
{
    /// <summary>
    /// Ensures Silksong's MainMenuOptions.ConfigureNavigation NEVER overwrites explicit keyboard/gamepad
    /// focus navigation past our injected Main Menu "联机" button (especially on Steam where
    /// HasNativeAchievementsDialog hides AchievementsButton and rewires OptionsButton -> Extras/Quit).
    /// </summary>
    [HarmonyPatch(typeof(MainMenuOptions), nameof(MainMenuOptions.ConfigureNavigation))]
    internal static class MainMenuOptionsConfigureNavPatch
    {
        private static void Postfix(MainMenuOptions __instance)
        {
            NativeCoopMenuController.Instance?.OnMainMenuConfigureNavigation(__instance);
        }
    }

    /// <summary>
    /// Ensures MenuButtonList.SetupActive on Main Menu or Pause Menu keeps our injected "联机"
    /// button in the active keyboard/gamepad navigation loop whenever Silksong rebuilds menu lists.
    /// </summary>
    [HarmonyPatch(typeof(MenuButtonList), nameof(MenuButtonList.SetupActive))]
    internal static class MenuButtonListSetupActivePatch
    {
        private static void Prefix(MenuButtonList __instance)
        {
            NativeCoopMenuController.Instance?.EnsureRegisteredInMenuButtonList(__instance);
        }

        private static void Postfix(MenuButtonList __instance)
        {
            NativeCoopMenuController.Instance?.OnMenuButtonListSetupComplete(__instance);
        }
    }

    /// <summary>
    /// Intercepts UIManager.UIGoBack when our cloned Coop MenuScreen is open so pressing Esc / Gamepad B
    /// on ANY MenuSelectable (or when nothing is selected) cleanly closes Coop MenuScreen with native audio.
    /// </summary>
    [HarmonyPatch(typeof(UIManager), nameof(UIManager.UIGoBack))]
    internal static class UIManagerGoBackPatch
    {
        private static bool Prefix(ref bool __result)
        {
            var ctrl = NativeCoopMenuController.Instance;
            if (ctrl != null && ctrl.IsOpen)
            {
                ctrl.OnBackPressed();
                __result = true;
                return false;
            }
            return true;
        }
    }
}
