using System;
using System.Reflection;
using HarmonyLib;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Guarantees local save files have identical SHA-256 while playing as Guest on Host's save.
    /// </summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveGame),
        new[] { typeof(int), typeof(Action<bool>), typeof(bool), typeof(AutoSaveName) })]
    internal static class GuestDiskSaveGuardPatch
    {
        private static bool Prefix(Action<bool>? ogCallback)
        {
            var rt = BridgeRuntime.Instance;
            if (rt != null && rt.WorldSaveSync.DiskSaveGuardActive)
            {
                ogCallback?.Invoke(true);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch]
    internal static class SceneDataPersistentBoolPatch
    {
        private static MethodBase? TargetMethod()
        {
            Type? nested = typeof(SceneData).GetNestedType("PersistentBoolCollection", BindingFlags.NonPublic | BindingFlags.Public);
            return nested?.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static void Postfix(PersistentItemData<bool> itemData)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || itemData == null) return;
            rt.WorldSaveSync.EmitPersistentBool(itemData.SceneName, itemData.ID, itemData.Value);
        }
    }

    [HarmonyPatch]
    internal static class SceneDataPersistentIntPatch
    {
        private static MethodBase? TargetMethod()
        {
            Type? nested = typeof(SceneData).GetNestedType("PersistentIntCollection", BindingFlags.NonPublic | BindingFlags.Public);
            return nested?.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static void Postfix(PersistentItemData<int> itemData)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || itemData == null) return;
            rt.WorldSaveSync.EmitPersistentInt(itemData.SceneName, itemData.ID, itemData.Value);
        }
    }

    [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetBool))]
    internal static class PlayerDataSetBoolPatch
    {
        private static void Postfix(string boolName, bool value)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.WorldSaveSync.EmitPlayerDataBool(boolName, value);
        }
    }

    [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetInt))]
    internal static class PlayerDataSetIntPatch
    {
        private static void Postfix(string intName, int value)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.WorldSaveSync.EmitPlayerDataInt(intName, value);
        }
    }
}
