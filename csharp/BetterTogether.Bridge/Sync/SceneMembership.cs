using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Structural scene-membership and persistent-item ownership rules derived from Silksong's
    /// actual runtime architecture:
    /// 1. Additive boss sub-scenes (`<ActiveScene>_boss`, `<ActiveScene>_boss_defeated`) belong to
    ///    the active room's `SceneId`, whereas preloaded adjacent rooms (`GameManager.nextSceneName`
    ///    or `<ActiveScene>b` without `_`) are distinct rooms and must NOT be scanned early.
    /// 2. `PersistentBoolItem`s representing personal player loot (Mask Shards, Silk Spool Pieces,
    ///    Memory Lockets, Personal/Shop Tools, Relics, Rosary caches, or semi-persistent bench-reset
    ///    spawns) are detected structurally by component/FSM actions — zero hardcoded item ID lists —
    ///    and remembered across scene unloads so cross-scene `PersistentBool` broadcasts never wipe
    ///    uncollected personal loot in another player's world.
    /// </summary>
    internal static class SceneMembership
    {
        private sealed class BoolBox
        {
            public readonly bool Value;
            public BoolBox(bool v) => Value = v;
        }

        private static readonly ConditionalWeakTable<PersistentBoolItem, BoolBox> PersonalItemCache =
            new ConditionalWeakTable<PersistentBoolItem, BoolBox>();
        private static readonly HashSet<string> RecordedPersonalKeys = new HashSet<string>(128, StringComparer.Ordinal);
        private static readonly FieldInfo? PickupItemField =
            typeof(CollectableItemPickup).GetField("item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly string[] PersonalRewardActionPrefixes =
        {
            "SavedItemGet",
            "CollectableItemCollect",
            "CollectableItemGet",
            "AddCurrency",
            "SpawnPowerUpGetMsg",
            "SpawnSkillGetMsg",
            "SetShopItemPurchased",
            "OpenSimpleShopMenu",
            "SilkRationMachineGetRation",
        };

        /// <summary>
        /// Returns true if `objScene` is either the active room scene itself OR an additive sub-scene
        /// of the active room (e.g. `Room_01_boss` / `Room_01_boss_defeated`), excluding any preloaded
        /// next room (`GameManager.nextSceneName`).
        /// </summary>
        public static bool BelongsToActiveRoom(Scene objScene, string activeSceneName)
        {
            if (!objScene.IsValid() || string.IsNullOrEmpty(activeSceneName))
                return false;

            string name = objScene.name;
            if (string.Equals(name, activeSceneName, StringComparison.Ordinal))
                return true;

            // Additive boss / boss_defeated sub-scenes always start with `<activeSceneName>_`
            if (name.Length > activeSceneName.Length + 1 &&
                name.StartsWith(activeSceneName, StringComparison.OrdinalIgnoreCase) &&
                name[activeSceneName.Length] == '_')
            {
                var gm = GameManager.instance;
                if (gm != null && !string.IsNullOrEmpty(gm.nextSceneName) &&
                    string.Equals(name, gm.nextSceneName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return true;
            }

            return false;
        }

        public static bool IsAdditiveSubSceneOfActiveRoom(Scene loadedScene, out string activeSceneName)
        {
            activeSceneName = SceneManager.GetActiveScene().name;
            if (!loadedScene.IsValid() || string.IsNullOrEmpty(activeSceneName))
                return false;
            if (string.Equals(loadedScene.name, activeSceneName, StringComparison.Ordinal))
                return false;
            return BelongsToActiveRoom(loadedScene, activeSceneName);
        }

        /// <summary>
        /// Structurally classifies whether a `PersistentBoolItem` represents per-player personal loot,
        /// a bidirectional dial bridge, or a semi-persistent bench-resetting spawn (none of which
        /// should be remotely wiped in a teammate's world when one player triggers/collects them).
        /// </summary>
        public static bool IsPersonalOrExcludedItem(PersistentBoolItem? item)
        {
            if (item == null) return false;
            if (PersonalItemCache.TryGetValue(item, out BoolBox? cached))
                return cached.Value;

            bool excluded = ComputeIsPersonalOrExcluded(item);
            PersonalItemCache.Add(item, new BoolBox(excluded));
            if (excluded)
                RecordPersonalKey(item);
            return excluded;
        }

        public static bool IsRecordedPersonalKey(string? sceneName, string? objectId)
        {
            if (string.IsNullOrEmpty(sceneName) || string.IsNullOrEmpty(objectId))
                return false;
            return RecordedPersonalKeys.Contains(sceneName + "\n" + objectId);
        }

        private static void RecordPersonalKey(PersistentBoolItem item)
        {
            try
            {
                var data = item.ItemData;
                if (data != null && !string.IsNullOrEmpty(data.SceneName) && !string.IsNullOrEmpty(data.ID))
                    RecordedPersonalKeys.Add(data.SceneName + "\n" + data.ID);
            }
            catch { }
        }

        private static bool ComputeIsPersonalOrExcluded(PersistentBoolItem item)
        {
            try
            {
                if (item.GetIsSemiPersistent())
                    return true;
            }
            catch { }

            GameObject go = item.gameObject;
            return IsPersonalOrExcludedObject(go);
        }

        public static bool IsPersonalOrExcludedObject(GameObject? go)
        {
            if (go == null) return false;

            if (go.GetComponent<DialDoorBridge>() != null)
                return true;

            CollectableItemPickup? pickup = go.GetComponentInChildren<CollectableItemPickup>(true)
                ?? go.GetComponentInParent<CollectableItemPickup>(true);
            if (pickup != null)
            {
                // Shared unique progression pickups (ToolCrest, ToolItem, unique Keys/Plot items) are
                // synchronized to all teammates via `@item:` so their world pickup state MAY sync;
                // personal pickups (Rosaries, Shards, Mask/Spool pieces, Memory Lockets, Relics, Maps)
                // MUST remain un-synced so every player can collect their own!
                SavedItem? saved = PickupItemField?.GetValue(pickup) as SavedItem;
                if (saved is ToolItem || saved is ToolCrest)
                    return false;
                if (saved is CollectableItem col && WorldSaveSyncBridge.IsSharedProgressionCollectable(col))
                    return false;
                return true;
            }

            // Structural PlayMaker FSM check: ONLY inspect FSMs that have already started (`Fsm.Started`),
            // because reading `FsmState.Actions` on an unstarted FSM triggers premature `LoadActions()`!
            var fsms = go.GetComponentsInChildren<PlayMakerFSM>(true);
            for (int f = 0; f < fsms.Length; f++)
            {
                var fsm = fsms[f]?.Fsm;
                if (fsm == null || !fsm.Started) continue;
                var states = fsm.States;
                if (states == null) continue;
                for (int s = 0; s < states.Length; s++)
                {
                    var actions = states[s]?.Actions;
                    if (actions == null) continue;
                    for (int a = 0; a < actions.Length; a++)
                    {
                        var act = actions[a];
                        if (act == null) continue;
                        Type t = act.GetType();
                        if (string.Equals(t.Namespace, "QuestPlaymakerActions", StringComparison.Ordinal))
                            return true;

                        string tn = t.Name;
                        for (int p = 0; p < PersonalRewardActionPrefixes.Length; p++)
                        {
                            if (tn.StartsWith(PersonalRewardActionPrefixes[p], StringComparison.Ordinal))
                                return true;
                        }
                    }
                }
            }

            return false;
        }
    }
}
