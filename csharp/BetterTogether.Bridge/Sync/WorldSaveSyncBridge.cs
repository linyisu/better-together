using System;
using System.Reflection;
using System.Text;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using GlobalEnums;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Handles Host Save Sync (FullHostSave / HostWorldOnly, zstd-compressed in Rust),
    /// Guest Disk Save Guard (zero local save writes while playing on Host's save),
    /// real-time world flag replication (filtered centrally in Rust), native Main-Menu
    /// ContinueGame bootstrap (`GameManager.LoadGameFromUI`), and zero-softlock
    /// teammate teleport via Silksong's native HazardRespawn pipeline.
    /// </summary>
    public sealed class WorldSaveSyncBridge
    {
        private static readonly FieldInfo? HazardRespawningHeroField =
            typeof(GameManager).GetField("hazardRespawningHero", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private const string ItemToolPrefix = "@item:tool:";
        private const string ItemCrestPrefix = "@item:crest:";
        private const string ItemCollectablePrefix = "@item:col:";
        private static int _shopPurchaseDepth;

        public static void EnterShopPurchase() => _shopPurchaseDepth++;
        public static void ExitShopPurchase()
        {
            if (_shopPurchaseDepth > 0) _shopPurchaseDepth--;
        }
        public static bool IsInShopPurchase => _shopPurchaseDepth > 0;

        private readonly BridgeRuntime _runtime;
        private bool _suppressFlagEmit;
        private bool _awaitingLeaveMenuForHostSave;

        // Pending request timeout tracking (so UI stays open & never deadlocks if host cannot reply)
        private bool _awaitingHostSave;
        private float _awaitingHostSaveExpire;
        private bool _awaitingTeleport;
        private float _awaitingTeleportExpire;

        // Post-menu-boot warp: after `gm.LoadGameFromUI(slot, hostSave)` spawns HeroPrefab & GlobalPool
        // and enters the save's respawn scene, smoothly warp to Host's exact live (scene, x, y).
        private bool _hasPostMenuWarp;
        private string _postMenuWarpScene = string.Empty;
        private Vector2 _postMenuWarpPos;
        private float _postMenuWarpExpire;
        private float _postMenuReadySince = -1f;

        // Deferred in-game teleport queue: waits until PauseGameToggle finishes unpausing (Time.timeScale > 0)
        // and no scene transition is already in flight before triggering Silksong's native HazardRespawn.
        private bool _hasQueuedTeleport;
        private string _queuedTeleportScene = string.Empty;
        private Vector2 _queuedTeleportPos;
        private float _queuedTeleportExpire;

        // MC-style per-player profile upload state (Guest -> Host sidecar persistence)
        private const float ProfilePeriodicIntervalSec = 30f;
        private const float ProfileUploadDebounceSec = 1.5f;
        private float _lastProfileUploadTime = -100f;
        private float _nextPeriodicProfileCheckTime;
        private string _lastUploadedProfileJson = string.Empty;

        public bool DiskSaveGuardActive { get; private set; }
        public bool IsAwaitingRemoteResponse => _awaitingHostSave || _awaitingTeleport;

        public WorldSaveSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void ResetSessionOnly()
        {
            _awaitingHostSave = false;
            _awaitingTeleport = false;
            _hasPostMenuWarp = false;
            _postMenuWarpScene = string.Empty;
            _postMenuReadySince = -1f;
            _hasQueuedTeleport = false;
            _queuedTeleportScene = string.Empty;
            _lastProfileUploadTime = -100f;
            _nextPeriodicProfileCheckTime = 0f;
            _lastUploadedProfileJson = string.Empty;
        }

        public string GetLocalPlayerKey()
        {
            if (_runtime.SteamAdapter != null && _runtime.SteamAdapter.IsSteamAvailable && _runtime.SteamAdapter.LocalSteamId != 0)
                return $"steam_{_runtime.SteamAdapter.LocalSteamId}";
            return $"lan_{_runtime.Config.PersistentPlayerUuid.Value}";
        }

        public void SendLocalIdentity()
        {
            if (!_runtime.Session.IsActive || _runtime.Session.IsHost) return;
            string key = GetLocalPlayerKey();
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.SetLocalIdentity,
                TextA = key,
                TextB = Plugin.PluginVersion,
            });
            _runtime.Log.LogInfo($"Sent local co-op identity '{key}' (mod v{Plugin.PluginVersion}) to Host.");
        }

        public void HandlePeerIdentityUpdated(uint playerId, string playerKey, string modVersion)
        {
            if (!_runtime.Session.IsHost) return;
            string sanitized = PlayerProfileStore.SanitizePlayerKey(playerKey);
            if (_runtime.Session.RemotePeers.TryGetValue(playerId, out var peer))
            {
                peer.PlayerKey = sanitized;
                peer.ModVersion = modVersion ?? string.Empty;
            }
            _runtime.Log.LogInfo($"Registered peer #{playerId} identity='{sanitized}' mod=v{modVersion}");

            if (!string.IsNullOrEmpty(modVersion) &&
                !string.Equals(modVersion, Plugin.PluginVersion, StringComparison.OrdinalIgnoreCase))
            {
                string warnMsg = $"版本提示: 房主 v{Plugin.PluginVersion}，客机 v{modVersion}，建议更新至同一版本";
                _runtime.Log.LogWarning($"Mod version mismatch with peer #{playerId}: host=v{Plugin.PluginVersion}, guest=v{modVersion}");
                SendPeerNotice(playerId, warnMsg);
            }
        }

        public void HandleSaveGuestProfile(uint playerId, string playerKey, byte[]? rawJson)
        {
            if (!_runtime.Session.IsHost || !_runtime.Config.EnablePersistentPlayerProfiles.Value) return;
            if (rawJson == null || rawJson.Length == 0) return;

            var gm = GameManager.instance;
            if (gm == null || gm.IsMenuScene() || gm.profileID <= 0) return;

            string effectiveKey = PlayerProfileStore.SanitizePlayerKey(playerKey);
            if (string.IsNullOrEmpty(effectiveKey) &&
                _runtime.Session.RemotePeers.TryGetValue(playerId, out var peer) &&
                !string.IsNullOrEmpty(peer.PlayerKey))
            {
                effectiveKey = peer.PlayerKey;
            }
            if (string.IsNullOrEmpty(effectiveKey)) return;

            if (PlayerProfileStore.SaveProfileJsonAtomic(gm.profileID, effectiveKey, rawJson, _runtime.Log))
            {
                _runtime.Log.LogInfo($"Saved guest profile '{effectiveKey}' ({rawJson.Length}B) to slot_{gm.profileID}");
            }
        }

        /// <summary>
        /// Extracts Guest's personal loadout/currency/upgrades/bench state and uploads it to Host's
        /// MC-style sidecar store (`better_together/slot_<N>/players/<key>.json`).
        /// </summary>
        public bool TriggerGuestProfileUpload(string reason, bool force = false)
        {
            if (!_runtime.Session.IsActive || _runtime.Session.IsHost) return false;
            if (!DiskSaveGuardActive || !_runtime.Config.EnablePersistentPlayerProfiles.Value) return false;

            var gm = GameManager.instance;
            var pd = PlayerData.instance;
            if (gm == null || pd == null || gm.IsMenuScene() || gm.IsNonGameplayScene()) return false;

            float now = Time.unscaledTime;
            if (!force && (now - _lastProfileUploadTime) < ProfileUploadDebounceSec)
                return false;

            try
            {
                string playerKey = GetLocalPlayerKey();
                string playerName = _runtime.Config.PlayerName.Value;
                var profile = PersonalPlayerProfile.ExtractFrom(pd, playerKey, playerName);
                profile.CloakHueShift = _runtime.Config.CloakHueShift.Value;

                // Ignore SavedUnixMs when checking whether anything meaningful actually changed
                profile.SavedUnixMs = 0;
                string compareJson = SaveDataUtility.SerializeSaveData(profile);
                if (string.IsNullOrEmpty(compareJson)) return false;
                if (!force && compareJson == _lastUploadedProfileJson)
                    return false;

                profile.SavedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string finalJson = SaveDataUtility.SerializeSaveData(profile);
                byte[] utf8 = Encoding.UTF8.GetBytes(finalJson);

                _lastProfileUploadTime = now;
                _lastUploadedProfileJson = compareJson;
                _nextPeriodicProfileCheckTime = now + ProfilePeriodicIntervalSec;

                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.UploadPlayerProfile,
                    TextA = playerKey,
                    Bytes = utf8,
                });
                _runtime.Log.LogInfo($"Uploaded guest personal profile ({utf8.Length}B, reason='{reason}', crest='{profile.CurrentCrestID}', geo={profile.Geo})");
                return true;
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"TriggerGuestProfileUpload({reason}) failed: {ex.Message}");
                return false;
            }
        }

        public void OnRemoteErrorNotice(string notice)
        {
            // Host/peer rejected a save or teleport request (e.g. host still in main menu) -> release wait state immediately
            _awaitingHostSave = false;
            _awaitingTeleport = false;
        }

        public void ClearDiskSaveGuard()
        {
            if (DiskSaveGuardActive)
            {
                DiskSaveGuardActive = false;
                _awaitingLeaveMenuForHostSave = false;
                _runtime.Log.LogInfo("Guest disk save guard released (returned to menu).");
            }
        }

        public void Tick()
        {
            var gm = GameManager.instance;
            float now = Time.unscaledTime;

            // 0. Request timeouts (keeps menu open and shows actionable notice instead of hanging)
            if (_awaitingHostSave && now > _awaitingHostSaveExpire)
            {
                _awaitingHostSave = false;
                _runtime.SetNotice("请求房主存档超时，请确认房主已进入游戏后重试");
            }
            if (_awaitingTeleport && now > _awaitingTeleportExpire)
            {
                _awaitingTeleport = false;
                _runtime.SetNotice("请求队友坐标超时，请稍后重试");
            }

            // 1. Release guest save guard ONLY after returning to menu from gameplay
            // (never during the initial Menu -> Gameplay transition after applying Host Save!).
            if (DiskSaveGuardActive && gm != null)
            {
                if (!gm.IsMenuScene())
                {
                    _awaitingLeaveMenuForHostSave = false;
                    // Periodic 30s dirty-checked personal profile backup to Host sidecar store
                    if (_runtime.Session.IsActive && !_runtime.Session.IsHost &&
                        !gm.IsNonGameplayScene() && gm.GameState == GameState.PLAYING)
                    {
                        if (_nextPeriodicProfileCheckTime <= 0f)
                            _nextPeriodicProfileCheckTime = now + ProfilePeriodicIntervalSec;
                        else if (now >= _nextPeriodicProfileCheckTime)
                        {
                            _nextPeriodicProfileCheckTime = now + ProfilePeriodicIntervalSec;
                            TriggerGuestProfileUpload("periodic");
                        }
                    }
                }
                else if (!_awaitingLeaveMenuForHostSave)
                {
                    ClearDiskSaveGuard();
                }
            }

            // 2. Post-Menu-Boot warp: once LoadGameFromUI has spawned HeroController & entered PLAYING,
            //    warp to Host's exact scene/position (or live-query Host if Host moved rooms while we loaded).
            if (_hasPostMenuWarp && gm != null)
            {
                if (now > _postMenuWarpExpire)
                {
                    _hasPostMenuWarp = false;
                    _postMenuReadySince = -1f;
                    _runtime.Log.LogWarning("Post-menu host warp timed out waiting for gameplay ready.");
                    return;
                }

                var hero = HeroController.SilentInstance ?? _runtime.PlayerSync.LocalHero;
                bool gameplayReady =
                    !gm.IsMenuScene() &&
                    !gm.IsNonGameplayScene() &&
                    !gm.IsInSceneTransition &&
                    !gm.IsLoadingSceneTransition &&
                    !gm.isPaused &&
                    Time.timeScale > 0.01f &&
                    gm.GameState == GameState.PLAYING &&
                    hero != null;

                if (!gameplayReady)
                {
                    _postMenuReadySince = -1f;
                    return;
                }

                if (_postMenuReadySince < 0f)
                {
                    _postMenuReadySince = now;
                    return;
                }

                // Brief settle so EnterHero / camera fade-in finishes cleanly before warping
                if (now - _postMenuReadySince < 0.35f)
                    return;

                string targetScene = _postMenuWarpScene;
                Vector2 targetPos = _postMenuWarpPos;
                _hasPostMenuWarp = false;
                _postMenuReadySince = -1f;

                // If Host moved to a different gameplay scene while we were booting, request fresh coords!
                if (_runtime.Session.IsActive &&
                    _runtime.Session.RemotePeers.TryGetValue(_runtime.Session.HostPlayerId, out var hostPeer) &&
                    !string.IsNullOrEmpty(hostPeer.SceneName) &&
                    !IsMenuSceneName(hostPeer.SceneName) &&
                    !string.Equals(hostPeer.SceneName, targetScene, StringComparison.Ordinal))
                {
                    _runtime.Log.LogInfo($"Host moved from '{targetScene}' to '{hostPeer.SceneName}' during boot; requesting live warp.");
                    RequestTeleportTo(_runtime.Session.HostPlayerId);
                    return;
                }

                string curScene = SceneManager.GetActiveScene().name;
                if (string.Equals(curScene, targetScene, StringComparison.Ordinal))
                {
                    float distSq = ((Vector2)hero!.transform.position - targetPos).sqrMagnitude;
                    if (distSq <= 9f)
                    {
                        _runtime.SetNotice("已载入房主存档并汇合（本地存档写保护已开启）");
                        return;
                    }
                }

                ExecuteNativeRespawnTeleport(gm, targetScene, targetPos.x, targetPos.y);
                return;
            }

            // 3. Execute queued in-game teleport once game is cleanly unpaused and not mid-transition
            if (_hasQueuedTeleport && gm != null)
            {
                if (now > _queuedTeleportExpire)
                {
                    _hasQueuedTeleport = false;
                    _runtime.SetNotice("传送超时，请先回到游戏画面再重试");
                    return;
                }

                // Wait for PauseGameToggle(false) to finish restoring Time.timeScale and GameState
                if (gm.isPaused || Time.timeScale <= 0.01f)
                    return;

                if (gm.IsInSceneTransition || gm.IsLoadingSceneTransition)
                    return;

                if (gm.IsMenuScene())
                {
                    _hasQueuedTeleport = false;
                    _runtime.SetNotice("请先进入存档后再传送至队友（或使用「载入房主存档并汇合」）");
                    return;
                }

                string targetScene = _queuedTeleportScene;
                Vector2 targetPos = _queuedTeleportPos;
                _hasQueuedTeleport = false;

                ExecuteNativeRespawnTeleport(gm, targetScene, targetPos.x, targetPos.y);
            }
        }

        public bool RequestHostSave(HostSaveSyncMode mode)
        {
            if (!_runtime.Session.IsActive || _runtime.Session.IsHost) return false;

            var gm = GameManager.instance;
            if (mode == HostSaveSyncMode.HostWorldOnly && gm != null && gm.IsMenuScene())
            {
                _runtime.SetNotice("主菜单下无法仅同步世界进度，请点「载入房主存档并汇合」或先进入自己的存档");
                return false;
            }

            // Ensure Host always knows our stable player_key before serving our merged co-op save!
            SendLocalIdentity();

            _awaitingHostSave = true;
            _awaitingHostSaveExpire = Time.unscaledTime + 10f;
            _runtime.SetNotice("正在向房主请求存档数据...");
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.RequestHostSave,
                SaveMode = mode,
            });
            _runtime.Log.LogInfo($"Requested host save (mode={mode})");
            return true;
        }

        public bool RequestTeleportTo(uint targetPlayerId)
        {
            if (!_runtime.Session.IsActive || targetPlayerId == 0) return false;

            var gm = GameManager.instance;
            if (gm != null && gm.IsMenuScene())
            {
                _runtime.SetNotice("请先进入存档后再传送至队友（或点「载入房主存档并汇合」）");
                return false;
            }

            // Same scene with visible avatar -> close menu/unpause and queue native respawn directly
            if (_runtime.Session.RemotePeers.TryGetValue(targetPlayerId, out var peer) &&
                peer.SceneId == _runtime.Session.CurrentSceneId &&
                peer.Avatar != null && peer.Avatar.IsVisible &&
                _runtime.PlayerSync.LocalHero != null)
            {
                Vector3 pos = peer.Avatar.transform.position;
                _runtime.NotifyGameplayEntryStarting(unpauseIfNeeded: true);
                QueueTeleport(SceneManager.GetActiveScene().name, pos.x, pos.y);
                _runtime.SetNotice($"正在传送到 {peer.Name} 身边...");
                return true;
            }

            _awaitingTeleport = true;
            _awaitingTeleportExpire = Time.unscaledTime + 8f;
            _runtime.SetNotice("正在请求队友坐标进行传送...");
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.RequestTeleport,
                PlayerId = targetPlayerId,
            });
            _runtime.Log.LogInfo($"Requested teleport coordinates from peer #{targetPlayerId}");
            return true;
        }

        public void EmitPersistentBool(string sceneName, string id, bool val)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress) return;
            // Never broadcast personal pickups (Mask Shards, Spool Pieces, Tools, Crests, Rosary chests)
            // or semi-persistent bench-resetting spawns — teammates must still be able to collect their own!
            if (_runtime.Contraptions.IsPersonalOrExcludedPersistentBool(sceneName, id))
                return;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalWorldFlag,
                WorldFlag = new WorldFlagValue
                {
                    Kind = WorldFlagKind.PersistentBool,
                    SceneName = sceneName ?? string.Empty,
                    Key = id ?? string.Empty,
                    BoolValue = val,
                },
            });
        }

        public void EmitPersistentInt(string sceneName, string id, int val)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalWorldFlag,
                WorldFlag = new WorldFlagValue
                {
                    Kind = WorldFlagKind.PersistentInt,
                    SceneName = sceneName ?? string.Empty,
                    Key = id ?? string.Empty,
                    IntValue = val,
                },
            });
        }

        public void EmitPlayerDataBool(string fieldName, bool val)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalWorldFlag,
                WorldFlag = new WorldFlagValue
                {
                    Kind = WorldFlagKind.PlayerDataBool,
                    Key = fieldName ?? string.Empty,
                    BoolValue = val,
                },
            });
        }

        public void EmitPlayerDataInt(string fieldName, int val)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalWorldFlag,
                WorldFlag = new WorldFlagValue
                {
                    Kind = WorldFlagKind.PlayerDataInt,
                    Key = fieldName ?? string.Empty,
                    IntValue = val,
                },
            });
        }

        public void OnLocalToolUnlocked(ToolItem tool)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress || tool == null)
                return;
            // Share all Silk Skills (Type == Skill) and all world/boss/chapel tools; vendor tools stay per-player.
            if (IsInShopPurchase && tool.Type != ToolItemType.Skill)
                return;

            string name = tool.name;
            if (string.IsNullOrEmpty(name)) return;
            EmitPlayerDataBool(ItemToolPrefix + name, true);
        }

        public void OnLocalCrestUnlocked(ToolCrest crest)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress || crest == null)
                return;
            if (crest.IsHidden || string.Equals(crest.name, "Cursed", StringComparison.Ordinal) ||
                string.Equals(crest.name, "Cloakless", StringComparison.Ordinal))
            {
                return;
            }
            if (string.IsNullOrEmpty(crest.name)) return;
            EmitPlayerDataBool(ItemCrestPrefix + crest.name, true);
        }

        public void OnLocalCollectableChanged(CollectableItem item, int delta)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.EffectiveSyncWorldProgress || item == null || delta == 0)
                return;
            if (IsInShopPurchase || !IsSharedProgressionCollectable(item))
                return;

            string name = item.name;
            if (string.IsNullOrEmpty(name)) return;
            EmitPlayerDataInt(ItemCollectablePrefix + name, delta);
        }

        public static bool IsSharedProgressionCollectable(CollectableItem? item)
        {
            if (item == null) return false;
            if (item.IsConsumable()) return false;
            if (item is DeliveryQuestItem || item is CollectableItemMemento)
                return false;
            if (GameInterop.CollectableItemUseQuestForCap != null && GameInterop.CollectableItemUseQuestForCap(item) != null)
                return false;
            // Memory Lockets (`Crest Socket Unlocker`) remain personal per-player upgrades
            if (string.Equals(item.name, "Crest Socket Unlocker", StringComparison.Ordinal))
                return false;
            return true;
        }

        public void HandleRemoteWorldFlag(in WorldFlagValue flag)
        {
            if (!_runtime.EffectiveSyncWorldProgress) return;
            _suppressFlagEmit = true;
            try
            {
                switch (flag.Kind)
                {
                    case WorldFlagKind.PersistentBool:
                        if (_runtime.Contraptions.IsPersonalOrExcludedPersistentBool(flag.SceneName, flag.Key))
                            return;
                        if (SceneData.instance != null)
                        {
                            SceneData.instance.PersistentBools.SetValue(new PersistentItemData<bool>
                            {
                                SceneName = flag.SceneName,
                                ID = flag.Key,
                                Value = flag.BoolValue,
                            });
                        }
                        break;
                    case WorldFlagKind.PersistentInt:
                        if (SceneData.instance != null)
                        {
                            SceneData.instance.PersistentInts.SetValue(new PersistentItemData<int>
                            {
                                SceneName = flag.SceneName,
                                ID = flag.Key,
                                Value = flag.IntValue,
                            });
                        }
                        break;
                    case WorldFlagKind.PlayerDataBool:
                        if (!string.IsNullOrEmpty(flag.Key) && flag.Key.StartsWith("@item:", StringComparison.Ordinal))
                        {
                            ApplyRemoteSharedItemBool(flag.Key, flag.BoolValue);
                            return;
                        }
                        if (PlayerData.instance != null && !string.IsNullOrEmpty(flag.Key))
                            PlayerData.instance.SetBool(flag.Key, flag.BoolValue);
                        break;
                    case WorldFlagKind.PlayerDataInt:
                        if (!string.IsNullOrEmpty(flag.Key) && flag.Key.StartsWith("@item:", StringComparison.Ordinal))
                        {
                            ApplyRemoteSharedItemInt(flag.Key, flag.IntValue);
                            return;
                        }
                        if (PlayerData.instance != null && !string.IsNullOrEmpty(flag.Key))
                            PlayerData.instance.SetInt(flag.Key, flag.IntValue);
                        break;
                }

                // Immediately refresh live doors/vines/levers/gates already loaded in the current scene!
                _runtime.Contraptions.ApplyRemoteWorldFlag(flag);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogDebug($"HandleRemoteWorldFlag({flag.Kind}:{flag.Key}) failed: {ex.Message}");
            }
            finally
            {
                _suppressFlagEmit = false;
            }
        }

        private static void ApplyRemoteSharedItemBool(string key, bool val)
        {
            if (!val) return;
            if (key.StartsWith(ItemToolPrefix, StringComparison.Ordinal))
            {
                string toolName = key.Substring(ItemToolPrefix.Length);
                ToolItem? tool = ToolItemManager.GetToolByName(toolName);
                if (tool != null && !tool.IsUnlocked)
                {
                    // Use non-blocking ItemGet toast so teammate input is never frozen mid-jump!
                    tool.Unlock(null, ToolItem.PopupFlags.ItemGet);
                }
            }
            else if (key.StartsWith(ItemCrestPrefix, StringComparison.Ordinal))
            {
                string crestName = key.Substring(ItemCrestPrefix.Length);
                ToolCrest? crest = ToolItemManager.GetCrestByName(crestName);
                if (crest != null && !crest.IsUnlocked)
                    crest.Unlock();
            }
        }

        private static void ApplyRemoteSharedItemInt(string key, int delta)
        {
            if (delta == 0 || !key.StartsWith(ItemCollectablePrefix, StringComparison.Ordinal))
                return;
            string itemName = key.Substring(ItemCollectablePrefix.Length);
            CollectableItem? item = CollectableItemManager.GetItemByName(itemName);
            if (item == null || !IsSharedProgressionCollectable(item))
                return;

            if (delta > 0)
            {
                if (item.CollectedAmount == 0)
                    item.Collect(delta, showPopup: true);
            }
            else
            {
                int takeAmt = Math.Min(item.CollectedAmount, -delta);
                if (takeAmt > 0)
                    item.Take(takeAmt, showCounter: false);
            }
        }

        public void HandleServeHostSaveRequest(uint requesterId, HostSaveSyncMode mode)
        {
            if (!_runtime.Session.IsHost) return;
            try
            {
                var gm = GameManager.instance;
                var pd = PlayerData.instance;
                var sd = SceneData.instance;
                var hero = _runtime.PlayerSync.LocalHero ?? HeroController.SilentInstance;
                string scene = SceneManager.GetActiveScene().name;

                if (gm == null || pd == null || sd == null || gm.IsMenuScene() || gm.IsNonGameplayScene() || IsMenuSceneName(scene) || hero == null)
                {
                    _runtime.Log.LogWarning($"Cannot serve host save to #{requesterId}: host is not in an active gameplay scene (scene='{scene}').");
                    SendPeerNotice(requesterId, "房主尚未进入游戏存档，请等房主进入游戏后再点汇合");
                    return;
                }

                var saveData = new SaveGameData(pd, sd);
                string json = SaveDataUtility.SerializeSaveData(saveData);
                if (string.IsNullOrEmpty(json))
                {
                    _runtime.Log.LogError("SaveDataUtility.SerializeSaveData returned empty JSON.");
                    SendPeerNotice(requesterId, "房主存档打包为空，请稍后重试");
                    return;
                }

                // MC-style per-player persistence (Scheme A):
                // Overlay the returning Guest's persisted personal profile (crests, tool equips, currency,
                // personal upgrades, bench, death cocoon) onto a FRESH CLONE of Host's world save so Host's
                // live PlayerData is NEVER mutated and shared world progress stays 100% up-to-date.
                bool mergedProfile = false;
                if (mode == HostSaveSyncMode.FullHostSave &&
                    _runtime.Config.EnablePersistentPlayerProfiles.Value &&
                    gm.profileID > 0)
                {
                    string peerKey = string.Empty;
                    string peerName = $"Player#{requesterId}";
                    if (_runtime.Session.RemotePeers.TryGetValue(requesterId, out var peer))
                    {
                        peerKey = peer.PlayerKey;
                        if (!string.IsNullOrEmpty(peer.Name)) peerName = peer.Name;
                    }
                    if (string.IsNullOrEmpty(peerKey))
                        peerKey = PlayerProfileStore.SanitizePlayerKey("name_" + peerName);

                    if (!string.IsNullOrEmpty(peerKey))
                    {
                        var existing = PlayerProfileStore.TryLoadProfile(gm.profileID, peerKey, _runtime.Log);
                        if (existing != null)
                        {
                            SaveGameData? cloned = SaveDataUtility.DeserializeSaveData<SaveGameData>(json);
                            if (cloned != null && cloned.playerData != null)
                            {
                                existing.ApplyTo(cloned.playerData);
                                string mergedJson = SaveDataUtility.SerializeSaveData(cloned);
                                if (!string.IsNullOrEmpty(mergedJson))
                                {
                                    json = mergedJson;
                                    mergedProfile = true;
                                    _runtime.Log.LogInfo(
                                        $"Merged persisted profile '{peerKey}' (crest='{existing.CurrentCrestID}', geo={existing.Geo}, shards={existing.ShellShards}) into host save slot_{gm.profileID}");
                                }
                            }
                        }
                        else
                        {
                            var initial = PersonalPlayerProfile.ExtractFrom(pd, peerKey, peerName);
                            if (PlayerProfileStore.SaveProfile(gm.profileID, initial, _runtime.Log))
                            {
                                _runtime.Log.LogInfo($"Created initial co-op profile for '{peerKey}' in host save slot_{gm.profileID}");
                            }
                        }
                    }
                }

                byte[] utf8 = Encoding.UTF8.GetBytes(json);
                Vector3 pos = hero.transform.position;

                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.ProvideHostSave,
                    PlayerId = requesterId,
                    SaveMode = mode,
                    TextA = scene,
                    FloatA = pos.x,
                    FloatB = pos.y,
                    Bytes = utf8,
                });
                _runtime.Log.LogInfo($"Sent host save snapshot ({utf8.Length}B raw, scene='{scene}', mergedProfile={mergedProfile}) to #{requesterId}");
            }
            catch (Exception ex)
            {
                _runtime.Log.LogError($"ServeHostSaveRequest failed: {ex}");
                SendPeerNotice(requesterId, $"房主存档打包失败: {ex.Message}");
            }
        }

        public void HandleApplyHostSave(HostSaveSyncMode mode, string sceneName, float x, float y, byte[]? rawJson)
        {
            _awaitingHostSave = false;
            if (rawJson == null || rawJson.Length == 0)
            {
                _runtime.SetNotice("收到的房主存档数据为空");
                return;
            }

            try
            {
                string json = Encoding.UTF8.GetString(rawJson);
                SaveGameData? hostSave = SaveDataUtility.DeserializeSaveData<SaveGameData>(json);
                if (hostSave == null || hostSave.playerData == null || hostSave.sceneData == null)
                {
                    _runtime.SetNotice("房主存档解析失败");
                    return;
                }

                var gm = GameManager.instance;
                if (gm == null)
                {
                    _runtime.SetNotice("游戏管理器未就绪，请重试");
                    return;
                }

                bool fromMenu = gm.IsMenuScene();

                if (fromMenu && mode == HostSaveSyncMode.HostWorldOnly)
                {
                    _runtime.SetNotice("主菜单下请使用「载入房主存档并汇合」");
                    return;
                }

                // Activate Guest Disk Save Guard BEFORE loading host save in memory!
                DiskSaveGuardActive = true;
                _awaitingLeaveMenuForHostSave = fromMenu;

                if (fromMenu)
                {
                    // Native Silksong Main-Menu bootstrap:
                    // `LoadGameFromUI(slot, hostSave)` runs UIManager.ContinueGame() -> SetLoadedGameData()
                    // -> RunContinueGame(fromMenu: true), which loads GlobalPoolPrefab & HeroPrefab (Hornet),
                    // initializes HUD/cameras/input, and enters gameplay cleanly (zero disk write via DiskSaveGuard!).
                    _runtime.Log.LogInfo($"Booting host save from Main Menu via LoadGameFromUI -> post-warp to '{sceneName}' ({x:F2}, {y:F2})");
                    _runtime.SetNotice("已收到房主存档，正在进入游戏...");
                    _runtime.NotifyGameplayEntryStarting(unpauseIfNeeded: false);

                    if (!string.IsNullOrEmpty(sceneName) && !IsMenuSceneName(sceneName))
                    {
                        _postMenuWarpScene = sceneName;
                        _postMenuWarpPos = new Vector2(x, y);
                        _postMenuWarpExpire = Time.unscaledTime + 30f;
                        _postMenuReadySince = -1f;
                        _hasPostMenuWarp = true;
                    }

                    int safeSlot = gm.profileID > 0 ? gm.profileID : 1;
                    _suppressFlagEmit = true;
                    try
                    {
                        gm.LoadGameFromUI(safeSlot, hostSave);
                    }
                    finally
                    {
                        _suppressFlagEmit = false;
                    }
                    return;
                }

                // Already in gameplay: apply save in memory and teleport via native HazardRespawn
                _suppressFlagEmit = true;
                try
                {
                    if (mode == HostSaveSyncMode.FullHostSave)
                    {
                        hostSave.playerData.ResetNonSerializableFields();
                        PlayerData.instance = hostSave.playerData;
                        SceneData.instance = hostSave.sceneData;
                        gm.playerData = hostSave.playerData;
                        gm.sceneData = hostSave.sceneData;
                        hostSave.playerData.SetupExistingPlayerData();
                        gm.inputHandler?.RefreshPlayerData();
                        if (_runtime.PlayerSync.LocalHero != null)
                            _runtime.PlayerSync.LocalHero.playerData = hostSave.playerData;
                    }
                    else
                    {
                        // HostWorldOnly: adopt Host's world SceneData AND story/boss/bellway PlayerData flags
                        // while preserving 100% of Guest's personal profile (crests, tools, upgrades, currency, bench, cocoon)!
                        var liveGuestPd = PlayerData.instance;
                        PersonalPlayerProfile? guestPersonal = liveGuestPd != null
                            ? PersonalPlayerProfile.ExtractFrom(liveGuestPd, GetLocalPlayerKey(), _runtime.Config.PlayerName.Value)
                            : null;

                        hostSave.playerData.ResetNonSerializableFields();
                        guestPersonal?.ApplyTo(hostSave.playerData);
                        PlayerData.instance = hostSave.playerData;
                        SceneData.instance = hostSave.sceneData;
                        gm.playerData = hostSave.playerData;
                        gm.sceneData = hostSave.sceneData;
                        hostSave.playerData.SetupExistingPlayerData();
                        gm.inputHandler?.RefreshPlayerData();
                        if (_runtime.PlayerSync.LocalHero != null)
                            _runtime.PlayerSync.LocalHero.playerData = hostSave.playerData;
                    }
                }
                finally
                {
                    _suppressFlagEmit = false;
                }

                _runtime.SetNotice("已载入房主存档（本地存档已开启写保护）");
                _runtime.NotifyGameplayEntryStarting(unpauseIfNeeded: true);
                QueueTeleport(sceneName, x, y);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogError($"ApplyHostSave failed: {ex}");
                _runtime.SetNotice($"载入房主存档失败: {ex.Message}");
            }
        }

        public void HandleServeTeleportRequest(uint requesterId)
        {
            var gm = GameManager.instance;
            var hero = _runtime.PlayerSync.LocalHero ?? HeroController.SilentInstance ?? HeroController.instance;
            string scene = SceneManager.GetActiveScene().name;
            if (hero == null || string.IsNullOrEmpty(scene) || (gm != null && (gm.IsMenuScene() || gm.IsNonGameplayScene())) || IsMenuSceneName(scene))
            {
                _runtime.Log.LogInfo($"Rejecting teleport request from #{requesterId}: local player is in menu/not spawned (scene='{scene}').");
                SendPeerNotice(requesterId, "队友当前不在游戏场景中，无法传送");
                return;
            }

            Vector3 pos = hero.transform.position;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.ProvideTeleport,
                PlayerId = requesterId,
                TextA = scene,
                FloatA = pos.x,
                FloatB = pos.y,
            });
            _runtime.Log.LogInfo($"Sent teleport coordinates '{scene}' ({pos.x:F2}, {pos.y:F2}) to #{requesterId}");
        }

        public void HandleExecuteTeleport(string sceneName, float x, float y)
        {
            _awaitingTeleport = false;
            if (string.IsNullOrEmpty(sceneName) || IsMenuSceneName(sceneName))
            {
                _runtime.SetNotice("队友当前不在游戏场景中，无法传送");
                return;
            }

            var gm = GameManager.instance;
            if (gm != null && gm.IsMenuScene())
            {
                _runtime.SetNotice("请先进入存档后再传送至队友（或点「载入房主存档并汇合」）");
                return;
            }

            _runtime.NotifyGameplayEntryStarting(unpauseIfNeeded: true);
            QueueTeleport(sceneName, x, y);
        }

        private void SendPeerNotice(uint targetPlayerId, string message)
        {
            if (!_runtime.Session.IsActive || targetPlayerId == 0 || string.IsNullOrEmpty(message)) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.SendPeerNotice,
                PlayerId = targetPlayerId,
                TextA = message,
            });
        }

        private void QueueTeleport(string sceneName, float x, float y)
        {
            if (string.IsNullOrEmpty(sceneName) || IsMenuSceneName(sceneName))
            {
                _runtime.SetNotice("目标场景无效，无法传送");
                return;
            }

            _queuedTeleportScene = sceneName;
            _queuedTeleportPos = new Vector2(x, y);
            _queuedTeleportExpire = Time.unscaledTime + 8f;
            _hasQueuedTeleport = true;
        }

        /// <summary>
        /// Uses Silksong's native `HazardRespawn` pipeline (zero HP cost!) once gameplay is active:
        /// - Positions camera directly at `(x, y)` via `GameManager.FindEntryPoint`
        /// - Auto-snaps to nearest safe ground via `HeroController.TryFindGroundPoint` (never stuck in walls/void)
        /// - Plays native respawn animation + grants brief i-frames + resets velocity/bench/input state
        /// - Works in EVERY scene in Silksong without requiring any hardcoded TransitionPoint like `"left1"`.
        /// </summary>
        private void ExecuteNativeRespawnTeleport(GameManager gm, string sceneName, float x, float y)
        {
            try
            {
                var pd = PlayerData.instance ?? gm.playerData;
                var hero = _runtime.PlayerSync.LocalHero ?? HeroController.SilentInstance;
                float heroZ = hero != null
                    ? hero.transform.position.z
                    : (pd != null ? pd.hazardRespawnLocation.z : 0f);
                Vector3 respawnLoc = new Vector3(x, y, heroZ);

                if (pd != null)
                {
                    pd.hazardRespawnLocation = respawnLoc;
                }

                string curScene = SceneManager.GetActiveScene().name;
                if (curScene == sceneName && hero != null && !gm.IsMenuScene())
                {
                    _runtime.Log.LogInfo($"Same-scene HazardRespawn teleport to ({x:F2}, {y:F2}) in '{sceneName}'");
                    gm.HazardRespawn();
                    _runtime.SetNotice("已传送到队友身边");
                    return;
                }

                _runtime.Log.LogInfo($"Cross-scene HazardRespawn teleport '{curScene}' -> '{sceneName}' at ({x:F2}, {y:F2})");
                if (HazardRespawningHeroField != null)
                {
                    HazardRespawningHeroField.SetValue(gm, true);
                }
                else
                {
                    _runtime.Log.LogWarning("Could not reflect GameManager.hazardRespawningHero; falling back to dreamGate entry.");
                }

                gm.BeginSceneTransition(new GameManager.SceneLoadInfo
                {
                    SceneName = sceneName,
                    EntryGateName = HazardRespawningHeroField != null ? string.Empty : "dreamGate",
                    HeroLeaveDirection = GatePosition.unknown,
                    EntryDelay = 0f,
                    EntrySkip = true,
                    IsFirstLevelForPlayer = false,
                    WaitForSceneTransitionCameraFade = false,
                    PreventCameraFadeOut = false,
                    Visualization = GameManager.SceneLoadVisualizations.Default,
                });
            }
            catch (Exception ex)
            {
                if (HazardRespawningHeroField != null)
                {
                    try { HazardRespawningHeroField.SetValue(gm, false); } catch { }
                }
                _runtime.Log.LogError($"ExecuteNativeRespawnTeleport failed: {ex}");
                _runtime.SetNotice($"传送失败: {ex.Message}");
            }
        }

        public static bool IsMenuSceneName(string? sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return true;
            return sceneName.StartsWith("Menu_", StringComparison.OrdinalIgnoreCase)
                || sceneName.StartsWith("Quit_To_Menu", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sceneName, "Opening_Sequence", StringComparison.OrdinalIgnoreCase);
        }
    }
}
