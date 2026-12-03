using System.Collections;
using HarmonyLib;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    [HarmonyPatch(typeof(UIManager), "Start")]
    internal static class UIManagerStartPatch
    {
        private static void Postfix(UIManager __instance)
        {
            NativeCoopMenuManager.Instance?.OnUIManagerReady(__instance);
        }
    }

    [HarmonyPatch(typeof(UIManager), nameof(UIManager.SceneInit))]
    internal static class UIManagerSceneInitPatch
    {
        private static void Postfix(UIManager __instance)
        {
            NativeCoopMenuManager.Instance?.OnUIManagerReady(__instance);
        }
    }

    [HarmonyPatch(typeof(MainMenuOptions), nameof(MainMenuOptions.ConfigureNavigation))]
    internal static class MainMenuOptionsConfigureNavPatch
    {
        private static void Postfix(MainMenuOptions __instance)
        {
            NativeCoopMenuManager.Instance?.OnMainMenuConfigured(__instance);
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
    /// flashEffect, audio, sizing, and OnCancel unpause) while routing OnSubmit into our Coop screen stack.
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

    // =========================================================================
    // Unified, Debounced Step-By-Step Back / ESC / Gamepad-B Stack Interception
    // Only intercepts while a Better-Together screen is open; native menus are
    // 100% untouched when IsAnyCoopScreenOpen == false.
    // =========================================================================

    [HarmonyPatch(typeof(MenuSelectable), nameof(MenuSelectable.OnCancel))]
    internal static class MenuSelectableOnCancelPatch
    {
        private static bool Prefix(MenuSelectable __instance)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: __instance);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(MenuPreventDeselect), nameof(MenuPreventDeselect.OnCancel))]
    internal static class MenuPreventDeselectOnCancelPatch
    {
        private static bool Prefix()
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: null);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(UIManager), nameof(UIManager.UIGoBack))]
    internal static class UIManagerGoBackPatch
    {
        private static bool Prefix(ref bool __result)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: null);
                __result = true;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(UIManager), nameof(UIManager.UILeaveOptionsMenu))]
    internal static class UIManagerLeaveOptionsPatch
    {
        private static bool Prefix()
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: null);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// In-game, pressing ESC fires `InputHandler.inputActions.Pause.WasPressed` -> `GameManager.PauseGameToggle`.
    /// Intercepting it while our Coop Lobby or Coop Settings screen is open makes ESC step back one screen at a
    /// time (`联机设置 -> 联机 -> 暂停菜单`) instead of unpausing gameplay underneath the menu!
    /// </summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.PauseGameToggle))]
    internal static class GameManagerPauseTogglePatch
    {
        private static bool Prefix(ref IEnumerator __result)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: null);
                __result = EmptyRoutine();
                return false;
            }
            return true;
        }

        private static IEnumerator EmptyRoutine()
        {
            yield break;
        }
    }

    [HarmonyPatch(typeof(GameManager), nameof(GameManager.PauseGameToggleByMenu))]
    internal static class GameManagerPauseToggleByMenuPatch
    {
        private static bool Prefix(ref IEnumerator __result)
        {
            var mgr = NativeCoopMenuManager.Instance;
            if (mgr != null && mgr.IsAnyCoopScreenOpen)
            {
                mgr.PopScreenStack(fromCancelKey: true, sourceSelectable: null);
                __result = EmptyRoutine();
                return false;
            }
            return true;
        }

        private static IEnumerator EmptyRoutine()
        {
            yield break;
        }
    }
}
