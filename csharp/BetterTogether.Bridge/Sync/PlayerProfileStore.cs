using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using GlobalEnums;
using UnityEngine;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Serializable per-player persistent profile stored on the Host under
    /// `<SilksongSaveDir>/better_together/slot_<profileID>/players/<player_key>.json`
    /// (Minecraft `world/playerdata/<uuid>` sidecar model — zero changes to vanilla `user*.dat`!).
    ///
    /// Implements Scheme A:
    /// - Shared with Host world: `SceneData`, bosses/gates/story/map flags, core movement abilities.
    /// - Persisted per player: equipped crest, tool loadouts, extra tool slots, owned tools/ammo,
    ///   geo/rosaries, shell shards, personal health/silk/nail upgrades, respawn bench, death cocoon,
    ///   and co-op cosmetic cloak hue preference.
    /// </summary>
    [Serializable]
    public sealed class PersonalPlayerProfile
    {
        public int SchemaVersion = 1;
        public string PlayerKey = string.Empty;
        public string PlayerName = string.Empty;
        public long SavedUnixMs;

        // Crests & Tool Loadout
        public string CurrentCrestID = string.Empty;
        public string PreviousCrestID = string.Empty;
        public ToolCrestsData? ToolEquips;
        public FloatingCrestSlotsData? ExtraToolEquips;
        public ToolItemsData? Tools;

        // Currency & Live Vitals
        public int Geo;
        public int ShellShards;
        public int Health;
        public int HealthBlue;
        public int Silk;

        // Personal Progression (initialized from Host baseline on first join, then independent)
        public int MaxHealth;
        public int MaxHealthBase;
        public int HeartPieces;
        public int SilkMax;
        public int SilkRegenMax;
        public int SilkParts;
        public int SilkSpoolParts;
        public int NailUpgrades;
        public int SilkSpecialLevel;

        // Personal Respawn & Death Cocoon
        public string RespawnScene = string.Empty;
        public string RespawnMarkerName = string.Empty;
        public int RespawnType;
        public string HeroCorpseScene = string.Empty;
        public byte[]? HeroCorpseMarkerGuid;
        public HeroDeathCocoonTypes HeroCorpseType;
        public int HeroCorpseMoneyPool;
        public Vector3 HeroDeathScenePos;
        public Vector2 HeroDeathSceneSize;
        public bool IsSilkSpoolBroken;

        // Future-ready co-op cosmetic preference (procedural HSV cloak hue shift)
        public float CloakHueShift;

        // Additional personal progression / inventory fields (pouch/kit upgrades, collectables, relics, quill)
        public int ToolPouchUpgrades;
        public int ToolKitUpgrades;
        public int QuillState;
        public CollectableItemsData? Collectables;
        public CollectableRelicsData? Relics;

        private static readonly FieldInfo? PdToolPouchUpgradesField =
            typeof(PlayerData).GetField("ToolPouchUpgrades", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? PdToolKitUpgradesField =
            typeof(PlayerData).GetField("ToolKitUpgrades", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? PdQuillStateField =
            typeof(PlayerData).GetField("QuillState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? PdCollectablesField =
            typeof(PlayerData).GetField("Collectables", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo? PdRelicsField =
            typeof(PlayerData).GetField("Relics", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static PersonalPlayerProfile ExtractFrom(PlayerData pd, string playerKey, string playerName)
        {
            var prof = new PersonalPlayerProfile
            {
                SchemaVersion = 2,
                PlayerKey = playerKey ?? string.Empty,
                PlayerName = playerName ?? string.Empty,
                SavedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),

                CurrentCrestID = pd.CurrentCrestID ?? string.Empty,
                PreviousCrestID = pd.PreviousCrestID ?? string.Empty,
                ToolEquips = pd.ToolEquips,
                ExtraToolEquips = pd.ExtraToolEquips,
                Tools = pd.Tools,

                Geo = pd.geo,
                ShellShards = pd.ShellShards,
                Health = pd.health,
                HealthBlue = pd.healthBlue,
                Silk = pd.silk,

                MaxHealth = pd.maxHealth,
                MaxHealthBase = pd.maxHealthBase,
                HeartPieces = pd.heartPieces,
                SilkMax = pd.silkMax,
                SilkRegenMax = pd.silkRegenMax,
                SilkParts = pd.silkParts,
                SilkSpoolParts = pd.silkSpoolParts,
                NailUpgrades = pd.nailUpgrades,
                SilkSpecialLevel = pd.silkSpecialLevel,

                RespawnScene = pd.respawnScene ?? string.Empty,
                RespawnMarkerName = pd.respawnMarkerName ?? string.Empty,
                RespawnType = pd.respawnType,
                HeroCorpseScene = pd.HeroCorpseScene ?? string.Empty,
                HeroCorpseMarkerGuid = pd.HeroCorpseMarkerGuid,
                HeroCorpseType = pd.HeroCorpseType,
                HeroCorpseMoneyPool = pd.HeroCorpseMoneyPool,
                HeroDeathScenePos = pd.HeroDeathScenePos,
                HeroDeathSceneSize = pd.HeroDeathSceneSize,
                IsSilkSpoolBroken = pd.IsSilkSpoolBroken,
            };

            try
            {
                if (PdToolPouchUpgradesField?.GetValue(pd) is int pouch) prof.ToolPouchUpgrades = pouch;
                if (PdToolKitUpgradesField?.GetValue(pd) is int kit) prof.ToolKitUpgrades = kit;
                if (PdQuillStateField?.GetValue(pd) is int quill) prof.QuillState = quill;
                if (PdCollectablesField?.GetValue(pd) is CollectableItemsData col) prof.Collectables = col;
                if (PdRelicsField?.GetValue(pd) is CollectableRelicsData rel) prof.Relics = rel;
            }
            catch { }

            return prof;
        }

        /// <summary>
        /// Overlays this persisted personal profile onto a cloned Host `PlayerData` snapshot,
        /// preserving Host's latest world progress, movement abilities, Silk Skills, shared world
        /// tools, and unlocked Crests via monotonic union (so returning Guests are never locked out
        /// of unique progression Host collected while Guest was offline), while restoring this
        /// player's own equipped loadout, currency, personal upgrades, bench, and death cocoon.
        /// </summary>
        public void ApplyTo(PlayerData targetPd)
        {
            if (targetPd == null) return;

            ToolCrestsData? hostCrests = targetPd.ToolEquips;
            FloatingCrestSlotsData? hostExtraSlots = targetPd.ExtraToolEquips;
            ToolItemsData? hostTools = targetPd.Tools;
            CollectableItemsData? hostCollectables = PdCollectablesField?.GetValue(targetPd) as CollectableItemsData;

            if (!string.IsNullOrEmpty(CurrentCrestID))
                targetPd.CurrentCrestID = CurrentCrestID;
            if (!string.IsNullOrEmpty(PreviousCrestID))
                targetPd.PreviousCrestID = PreviousCrestID;

            if (ToolEquips != null)
            {
                MergeUnlockedCrestsFromHost(ToolEquips, hostCrests);
                targetPd.ToolEquips = ToolEquips;
            }
            if (ExtraToolEquips != null)
            {
                MergeExtraCrestSlotsFromHost(ExtraToolEquips, hostExtraSlots);
                targetPd.ExtraToolEquips = ExtraToolEquips;
            }
            if (Tools != null)
            {
                MergeUnlockedToolsFromHost(Tools, hostTools);
                targetPd.Tools = Tools;
            }

            targetPd.geo = Math.Max(0, Geo);
            targetPd.ShellShards = Math.Max(0, ShellShards);

            // Monotonic union for Mask Shards (base 5 + 4 shards/mask) and Spool Pieces (base 9 + 2 pieces/spool)
            int hostShards = Math.Max(0, targetPd.maxHealthBase - 5) * 4 + Math.Max(0, targetPd.heartPieces);
            int guestShards = Math.Max(0, MaxHealthBase - 5) * 4 + Math.Max(0, HeartPieces);
            int finalShards = Math.Max(hostShards, guestShards);
            if (MaxHealthBase > 0 || targetPd.maxHealthBase > 0)
            {
                targetPd.maxHealthBase = 5 + finalShards / 4;
                targetPd.maxHealth = Math.Max(targetPd.maxHealthBase, Math.Max(MaxHealth, targetPd.maxHealth));
                targetPd.heartPieces = finalShards % 4;
            }
            targetPd.health = Mathf.Clamp(Health > 0 ? Health : targetPd.maxHealth, 1, Math.Max(1, targetPd.maxHealth));
            targetPd.healthBlue = Math.Max(0, HealthBlue);

            int hostSpools = Math.Max(0, targetPd.silkMax - 9) * 2 + Math.Max(0, targetPd.silkSpoolParts);
            int guestSpools = Math.Max(0, SilkMax - 9) * 2 + Math.Max(0, SilkSpoolParts);
            int finalSpools = Math.Max(hostSpools, guestSpools);
            if (SilkMax > 0 || targetPd.silkMax > 0)
            {
                targetPd.silkMax = 9 + finalSpools / 2;
                targetPd.silkSpoolParts = finalSpools % 2;
            }
            targetPd.silkRegenMax = Math.Max(Math.Max(0, SilkRegenMax), Math.Max(0, targetPd.silkRegenMax));
            targetPd.silk = Mathf.Clamp(Silk, 0, Math.Max(0, targetPd.silkMax));
            targetPd.silkParts = Math.Max(0, SilkParts);
            targetPd.nailUpgrades = Math.Max(0, NailUpgrades);
            targetPd.silkSpecialLevel = Math.Max(0, SilkSpecialLevel);

            if (!string.IsNullOrEmpty(RespawnScene))
            {
                targetPd.respawnScene = RespawnScene;
                targetPd.respawnMarkerName = RespawnMarkerName ?? string.Empty;
                targetPd.respawnType = RespawnType;
            }

            targetPd.HeroCorpseScene = HeroCorpseScene ?? string.Empty;
            targetPd.HeroCorpseMarkerGuid = HeroCorpseMarkerGuid;
            targetPd.HeroCorpseType = HeroCorpseType;
            targetPd.HeroCorpseMoneyPool = Math.Max(0, HeroCorpseMoneyPool);
            targetPd.HeroDeathScenePos = HeroDeathScenePos;
            targetPd.HeroDeathSceneSize = HeroDeathSceneSize;
            targetPd.IsSilkSpoolBroken = IsSilkSpoolBroken;

            try
            {
                if (SchemaVersion >= 2)
                {
                    int hostPouch = PdToolPouchUpgradesField?.GetValue(targetPd) is int hp ? hp : 0;
                    int hostKit = PdToolKitUpgradesField?.GetValue(targetPd) is int hk ? hk : 0;
                    int hostQuill = PdQuillStateField?.GetValue(targetPd) is int hq ? hq : 0;
                    PdToolPouchUpgradesField?.SetValue(targetPd, Math.Max(Math.Max(0, ToolPouchUpgrades), hostPouch));
                    PdToolKitUpgradesField?.SetValue(targetPd, Math.Max(Math.Max(0, ToolKitUpgrades), hostKit));
                    PdQuillStateField?.SetValue(targetPd, Math.Max(QuillState, hostQuill));
                    if (Collectables != null)
                    {
                        MergeSharedCollectablesFromHost(Collectables, hostCollectables);
                        PdCollectablesField?.SetValue(targetPd, Collectables);
                    }
                    if (Relics != null) PdRelicsField?.SetValue(targetPd, Relics);
                }
            }
            catch { }
        }

        private static void MergeUnlockedCrestsFromHost(ToolCrestsData guest, ToolCrestsData? host)
        {
            if (host == null) return;
            try
            {
                foreach (string crestName in host.GetValidNames())
                {
                    if (string.IsNullOrEmpty(crestName) ||
                        string.Equals(crestName, "Cursed", StringComparison.Ordinal) ||
                        string.Equals(crestName, "Cloakless", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var hostData = host.GetData(crestName);
                    if (!hostData.IsUnlocked) continue;
                    var guestData = guest.GetData(crestName);
                    if (!guestData.IsUnlocked)
                    {
                        guestData.IsUnlocked = true;
                        if (guestData.Slots == null && hostData.Slots != null)
                        {
                            guestData.Slots = new List<ToolCrestsData.SlotData>(hostData.Slots.Count);
                            for (int i = 0; i < hostData.Slots.Count; i++)
                                guestData.Slots.Add(new ToolCrestsData.SlotData { IsUnlocked = hostData.Slots[i].IsUnlocked });
                        }
                        guest.SetData(crestName, guestData);
                    }
                }
            }
            catch { }
        }

        private static void MergeExtraCrestSlotsFromHost(FloatingCrestSlotsData guest, FloatingCrestSlotsData? host)
        {
            if (host == null) return;
            try
            {
                foreach (string slotName in host.GetValidNames())
                {
                    if (string.IsNullOrEmpty(slotName)) continue;
                    var hostSlot = host.GetData(slotName);
                    if (!hostSlot.IsUnlocked) continue;
                    var guestSlot = guest.GetData(slotName);
                    if (!guestSlot.IsUnlocked)
                    {
                        guestSlot.IsUnlocked = true;
                        guest.SetData(slotName, guestSlot);
                    }
                }
            }
            catch { }
        }

        private static void MergeUnlockedToolsFromHost(ToolItemsData guest, ToolItemsData? host)
        {
            if (host == null) return;
            try
            {
                foreach (string toolName in host.GetValidNames())
                {
                    if (string.IsNullOrEmpty(toolName)) continue;
                    var hostData = host.GetData(toolName);
                    if (!hostData.IsUnlocked) continue;
                    var guestData = guest.GetData(toolName);
                    if (!guestData.IsUnlocked)
                    {
                        guestData.IsUnlocked = true;
                        guestData.IsHidden = false;
                        if (guestData.AmountLeft <= 0 && hostData.AmountLeft > 0)
                            guestData.AmountLeft = hostData.AmountLeft;
                        guest.SetData(toolName, guestData);
                    }
                }
            }
            catch { }
        }

        private static void MergeSharedCollectablesFromHost(CollectableItemsData guest, CollectableItemsData? host)
        {
            if (host == null) return;
            try
            {
                foreach (string itemName in host.GetValidNames())
                {
                    if (string.IsNullOrEmpty(itemName)) continue;
                    CollectableItem? item = CollectableItemManager.GetItemByName(itemName);
                    if (item == null || !WorldSaveSyncBridge.IsSharedProgressionCollectable(item))
                        continue;

                    var hostData = host.GetData(itemName);
                    var guestData = guest.GetData(itemName);
                    if (hostData.Amount > guestData.Amount)
                    {
                        guestData.Amount = hostData.Amount;
                        guest.SetData(itemName, guestData);
                    }
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Host-side atomic file store for MC-style per-player persistent profiles under
    /// `<Application.persistentDataPath>/better_together/slot_<slot>/players/<sanitized_key>.json`.
    /// Never touches Silksong's vanilla `user*.dat` save files.
    /// </summary>
    public static class PlayerProfileStore
    {
        private const int MaxProfileBytes = 2 * 1024 * 1024;

        public static string SanitizePlayerKey(string rawKey)
        {
            if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
            var sb = new StringBuilder(Math.Min(rawKey.Length, 80));
            for (int i = 0; i < rawKey.Length && sb.Length < 80; i++)
            {
                char c = rawKey[i];
                if ((c >= 'a' && c <= 'z') ||
                    (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') ||
                    c == '_' || c == '-')
                {
                    sb.Append(c);
                }
                else if (c == ':' || c == '.')
                {
                    sb.Append('_');
                }
            }
            return sb.ToString();
        }

        public static string GetSlotRootDir(int saveSlot)
        {
            int safeSlot = saveSlot > 0 ? saveSlot : 1;
            return Path.Combine(Application.persistentDataPath, "better_together", $"slot_{safeSlot}");
        }

        public static string GetPlayerFilePath(int saveSlot, string playerKey)
        {
            string safeKey = SanitizePlayerKey(playerKey);
            if (string.IsNullOrEmpty(safeKey)) return string.Empty;
            return Path.Combine(GetSlotRootDir(saveSlot), "players", safeKey + ".json");
        }

        public static PersonalPlayerProfile? TryLoadProfile(int saveSlot, string playerKey, ManualLogSource? log)
        {
            string path = GetPlayerFilePath(saveSlot, playerKey);
            if (string.IsNullOrEmpty(path)) return null;

            PersonalPlayerProfile? loaded = TryLoadFile(path, log);
            if (loaded != null) return loaded;

            string bakPath = path + ".bak";
            if (File.Exists(bakPath))
            {
                log?.LogWarning($"Primary player profile '{path}' unreadable; falling back to backup '{bakPath}'.");
                return TryLoadFile(bakPath, log);
            }
            return null;
        }

        public static bool SaveProfile(int saveSlot, PersonalPlayerProfile profile, ManualLogSource? log)
        {
            if (profile == null || string.IsNullOrEmpty(profile.PlayerKey)) return false;
            try
            {
                string json = SaveDataUtility.SerializeSaveData(profile);
                if (string.IsNullOrEmpty(json)) return false;
                return SaveProfileJsonAtomic(saveSlot, profile.PlayerKey, Encoding.UTF8.GetBytes(json), log);
            }
            catch (Exception ex)
            {
                log?.LogWarning($"SaveProfile serialize failed for '{profile.PlayerKey}': {ex.Message}");
                return false;
            }
        }

        public static bool SaveProfileJsonAtomic(int saveSlot, string playerKey, byte[] utf8Json, ManualLogSource? log)
        {
            if (utf8Json == null || utf8Json.Length == 0 || utf8Json.Length > MaxProfileBytes)
                return false;

            string path = GetPlayerFilePath(saveSlot, playerKey);
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                // Validate that the payload is genuinely a parseable PersonalPlayerProfile before touching disk.
                string jsonStr = Encoding.UTF8.GetString(utf8Json);
                PersonalPlayerProfile? parsed = SaveDataUtility.DeserializeSaveData<PersonalPlayerProfile>(jsonStr);
                if (parsed == null)
                {
                    log?.LogWarning($"Rejected malformed player profile JSON for '{playerKey}'.");
                    return false;
                }

                string dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);

                string tmpPath = path + ".tmp";
                string bakPath = path + ".bak";

                File.WriteAllBytes(tmpPath, utf8Json);
                if (File.Exists(path))
                {
                    try { File.Copy(path, bakPath, overwrite: true); } catch { }
                    File.Delete(path);
                }
                File.Move(tmpPath, path);

                WriteWorldMeta(saveSlot);
                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning($"SaveProfileJsonAtomic failed for '{playerKey}' in slot {saveSlot}: {ex.Message}");
                return false;
            }
        }

        private static PersonalPlayerProfile? TryLoadFile(string path, ManualLogSource? log)
        {
            if (!File.Exists(path)) return null;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return SaveDataUtility.DeserializeSaveData<PersonalPlayerProfile>(json);
            }
            catch (Exception ex)
            {
                log?.LogWarning($"Failed to parse player profile '{path}': {ex.Message}");
                return null;
            }
        }

        private static void WriteWorldMeta(int saveSlot)
        {
            try
            {
                string root = GetSlotRootDir(saveSlot);
                Directory.CreateDirectory(root);
                string metaPath = Path.Combine(root, "world_meta.json");
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string json = $"{{\"schemaVersion\":1,\"saveSlot\":{(saveSlot > 0 ? saveSlot : 1)},\"modVersion\":\"{Plugin.PluginVersion}\",\"updatedUnixMs\":{nowMs}}}\n";
                File.WriteAllText(metaPath, json, Encoding.UTF8);
            }
            catch { }
        }
    }
}
