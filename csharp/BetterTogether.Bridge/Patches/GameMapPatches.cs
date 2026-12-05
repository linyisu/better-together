using HarmonyLib;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Tracks Silksong's native Quick Map and World Map open/close lifecycle so teammate
    /// map markers render reliably EVEN when neither player has the Compass tool equipped.
    /// </summary>
    [HarmonyPatch(typeof(GameMap), nameof(GameMap.WorldMap))]
    internal static class GameMapWorldMapOpenPatch
    {
        private static void Postfix()
        {
            BridgeRuntime.Instance?.AudioAndMap.SetMapOpen(true);
        }
    }

    [HarmonyPatch(typeof(GameMap), nameof(GameMap.TryOpenQuickMap))]
    internal static class GameMapQuickMapOpenPatch
    {
        private static void Postfix(bool __result)
        {
            if (__result)
                BridgeRuntime.Instance?.AudioAndMap.SetMapOpen(true);
        }
    }

    [HarmonyPatch(typeof(GameMap), nameof(GameMap.CloseQuickMap))]
    internal static class GameMapQuickMapClosePatch
    {
        private static void Postfix()
        {
            BridgeRuntime.Instance?.AudioAndMap.SetMapOpen(false);
        }
    }

    [HarmonyPatch(typeof(GameMap), "DisableAllAreas")]
    internal static class GameMapDisableAllAreasPatch
    {
        private static void Postfix()
        {
            BridgeRuntime.Instance?.AudioAndMap.SetMapOpen(false);
        }
    }
}
