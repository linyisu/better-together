using System;
using System.Reflection;
using BetterTogether.Bridge.Interop;
using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Guarantees local save files have identical SHA-256 while playing as Guest on Host's save.
    /// Verified against decompiled GameManager.cs (v1.0.30000): intercepts all 4 disk-write paths
    /// (`SaveGame`, `SaveGameData`, `CreateRestorePoint`, and `DoSaveRestorePoint`).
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
                // Guest sat at a bench or reached a checkpoint: block local disk write AND
                // upload Guest's personal profile delta to Host's sidecar store!
                rt.WorldSaveSync.TriggerGuestProfileUpload("bench/checkpoint");
                ogCallback?.Invoke(true);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameManager), nameof(GameManager.SaveGameData),
        new[] { typeof(int), typeof(SaveGameData), typeof(bool), typeof(Action<bool>) })]
    internal static class GuestDiskSaveGameDataGuardPatch
    {
        private static bool Prefix(Action<bool>? ogCallback)
        {
            var rt = BridgeRuntime.Instance;
            if (rt != null && rt.WorldSaveSync.DiskSaveGuardActive)
            {
                // Guest sat at a bench or reached a checkpoint: block local disk write AND
                // upload Guest's personal profile delta to Host's sidecar store!
                rt.WorldSaveSync.TriggerGuestProfileUpload("bench/checkpoint");
                ogCallback?.Invoke(true);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameManager), nameof(GameManager.CreateRestorePoint),
        new[] { typeof(int), typeof(AutoSaveName), typeof(Action<bool>) })]
    internal static class GuestDiskCreateRestorePointGuardPatch
    {
        private static bool Prefix(Action<bool>? callback)
        {
            var rt = BridgeRuntime.Instance;
            if (rt != null && rt.WorldSaveSync.DiskSaveGuardActive)
            {
                callback?.Invoke(true);
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameManager), "DoSaveRestorePoint",
        new[] { typeof(int), typeof(AutoSaveName), typeof(SaveGameData), typeof(Action<bool>) })]
    internal static class GuestDiskDoSaveRestorePointGuardPatch
    {
        private static bool Prefix(Action<bool>? callback)
        {
            var rt = BridgeRuntime.Instance;
            if (rt != null && rt.WorldSaveSync.DiskSaveGuardActive)
            {
                callback?.Invoke(true);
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
            return typeof(SceneData.PersistentItemDataCollection<bool, SceneData.SerializableBoolData>)
                .GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static void Postfix(object __instance, PersistentItemData<bool> itemData)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || itemData == null) return;
            if (SceneData.instance == null || !ReferenceEquals(__instance, SceneData.instance.PersistentBools)) return;
            rt.WorldSaveSync.EmitPersistentBool(itemData.SceneName, itemData.ID, itemData.Value);
        }
    }

    [HarmonyPatch]
    internal static class SceneDataPersistentIntPatch
    {
        private static MethodBase? TargetMethod()
        {
            return typeof(SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData>)
                .GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static void Postfix(object __instance, PersistentItemData<int> itemData)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || itemData == null) return;
            // SceneData.geoRocks shares the same PersistentItemDataCollection<int, SerializableIntData> type;
            // only replicate actual PersistentInts world flags.
            if (SceneData.instance == null || !ReferenceEquals(__instance, SceneData.instance.PersistentInts)) return;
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

    /// <summary>
    /// Catches Silksong contraptions (e.g. `Lever.Hit`, `PersistentPressurePlate.Activate`) that
    /// mutate `PlayerData` via `VariableExtensionsGeneric.SetVariable(fieldName, value)` instead of
    /// `PlayerData.SetBool` / `PlayerData.SetInt`.
    /// </summary>
    [HarmonyPatch(typeof(GenericVariableExtension.VariableExtensionsGeneric),
        nameof(GenericVariableExtension.VariableExtensionsGeneric.SetVariable),
        new[] { typeof(object), typeof(string), typeof(object), typeof(Type) })]
    internal static class PlayerDataSetVariablePatch
    {
        private static void Postfix(object obj, string fieldName, object value)
        {
            if (obj == null || string.IsNullOrEmpty(fieldName)) return;
            var pd = PlayerData.instance;
            if (pd == null || !ReferenceEquals(obj, pd)) return;

            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            if (value is bool b)
                rt.WorldSaveSync.EmitPlayerDataBool(fieldName, b);
            else if (value is int n)
                rt.WorldSaveSync.EmitPlayerDataInt(fieldName, n);
        }
    }

    /// <summary>
    /// Bench / Death Semi-Persistent Reset Guard:
    /// When a teammate is currently fighting inside the same active room, skip live
    /// `ResetSemiPersistentObjects` so killed enemies do not suddenly respawn on top of the teammate,
    /// while still clearing `SceneData.ResetSemiPersistentItems()` and marking active semi-persistent
    /// items `dontSave = true` so the reset takes effect cleanly on next room load.
    /// </summary>
    [HarmonyPatch(typeof(GameManager), "ResetSemiPersistentItems")]
    internal static class BenchResetSemiPersistentGuardPatch
    {
        private static bool Prefix(GameManager __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null)
                return true;

            uint curScene = rt.Session.CurrentSceneId;
            if (curScene == 0 || rt.Session.CountPlayersInScene(curScene) <= 1)
                return true;

            var sd = SceneData.instance;
            if (sd == null || GameInterop.SceneDataResetSemiPersistent == null)
                return true;

            GameInterop.SceneDataResetSemiPersistent(sd);

            var items = UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (item == null) continue;
                try
                {
                    bool started = GameInterop.PersistentBoolStarted?.Invoke(item) ?? true;
                    bool dontSave = GameInterop.PersistentBoolDontSave?.Invoke(item) ?? false;
                    if (started && !dontSave && item.GetIsSemiPersistent() && item.GetCurrentValue() &&
                        GameInterop.PersistentBoolDontSave != null)
                    {
                        GameInterop.PersistentBoolDontSave(item) = true;
                    }
                }
                catch { }
            }
            return false;
        }
    }
}
