using System;
using System.Collections.Generic;
using System.Text;
using BetterTogether.Native;
using GlobalEnums;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Handles Host Save Sync (FullHostSave / HostWorldOnly, zstd-compressed in Rust),
    /// Guest Disk Save Guard (zero local save writes while playing on Host's save),
    /// real-time world flag replication (filtered centrally in Rust), and one-click teammate teleport.
    /// </summary>
    public sealed class WorldSaveSyncBridge
    {
        private readonly BridgeRuntime _runtime;
        private bool _suppressFlagEmit;
        private bool _hasPendingWarpPos;
        private Vector2 _pendingWarpPos;
        private string _pendingWarpScene = string.Empty;
        private float _pendingWarpExpire;

        public bool DiskSaveGuardActive { get; private set; }

        public WorldSaveSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void ResetSessionOnly()
        {
            _hasPendingWarpPos = false;
            _pendingWarpScene = string.Empty;
        }

        public void ClearDiskSaveGuard()
        {
            if (DiskSaveGuardActive)
            {
                DiskSaveGuardActive = false;
                _runtime.Log.LogInfo("Guest disk save guard released (returned to menu).");
            }
        }

        public void Tick()
        {
            // Release guest save guard automatically when returning to title/menu scene
            if (DiskSaveGuardActive && GameManager.instance != null && GameManager.instance.IsMenuScene())
            {
                ClearDiskSaveGuard();
            }

            // Apply exact arrival position after cross-scene teleport transition finishes
            if (_hasPendingWarpPos)
            {
                if (Time.unscaledTime > _pendingWarpExpire)
                {
                    _hasPendingWarpPos = false;
                    return;
                }
                string cur = SceneManager.GetActiveScene().name;
                var hero = _runtime.PlayerSync.LocalHero;
                if (cur == _pendingWarpScene && hero != null)
                {
                    hero.transform.position = new Vector3(_pendingWarpPos.x, _pendingWarpPos.y, hero.transform.position.z);
                    _hasPendingWarpPos = false;
                }
            }
        }

        public void RequestHostSave(HostSaveSyncMode mode)
        {
            if (!_runtime.Session.IsActive || _runtime.Session.IsHost) return;
            _runtime.SetNotice("正在向房主请求存档数据...");
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.RequestHostSave,
                SaveMode = mode,
            });
        }

        public void RequestTeleportTo(uint targetPlayerId)
        {
            if (!_runtime.Session.IsActive || targetPlayerId == 0) return;

            // Same scene -> instant warp without transition
            if (_runtime.Session.RemotePeers.TryGetValue(targetPlayerId, out var peer) &&
                peer.SceneId == _runtime.Session.CurrentSceneId &&
                peer.Avatar != null && peer.Avatar.IsVisible &&
                _runtime.PlayerSync.LocalHero != null)
            {
                Vector3 pos = peer.Avatar.transform.position;
                _runtime.PlayerSync.LocalHero.transform.position = new Vector3(pos.x, pos.y, _runtime.PlayerSync.LocalHero.transform.position.z);
                _runtime.SetNotice($"已传送到 {peer.Name} 身边");
                return;
            }

            _runtime.SetNotice("正在请求队友坐标进行传送...");
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.RequestTeleport,
                PlayerId = targetPlayerId,
            });
        }

        public void EmitPersistentBool(string sceneName, string id, bool val)
        {
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.Config.SyncWorldProgress.Value) return;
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
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.Config.SyncWorldProgress.Value) return;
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
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.Config.SyncWorldProgress.Value) return;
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
            if (_suppressFlagEmit || !_runtime.Session.IsActive || !_runtime.Config.SyncWorldProgress.Value) return;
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

        public void HandleRemoteWorldFlag(in WorldFlagValue flag)
        {
            if (!_runtime.Config.SyncWorldProgress.Value) return;
            _suppressFlagEmit = true;
            try
            {
                switch (flag.Kind)
                {
                    case WorldFlagKind.PersistentBool:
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
                        if (PlayerData.instance != null && !string.IsNullOrEmpty(flag.Key))
                            PlayerData.instance.SetBool(flag.Key, flag.BoolValue);
                        break;
                    case WorldFlagKind.PlayerDataInt:
                        if (PlayerData.instance != null && !string.IsNullOrEmpty(flag.Key))
                            PlayerData.instance.SetInt(flag.Key, flag.IntValue);
                        break;
                }
            }
            catch { }
            finally
            {
                _suppressFlagEmit = false;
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
                if (gm == null || pd == null || sd == null)
                {
                    _runtime.Log.LogWarning("Cannot serve host save: not in an active save.");
                    return;
                }

                var saveData = new SaveGameData(pd, sd);
                string json = SaveDataUtility.SerializeSaveData(saveData);
                byte[] utf8 = Encoding.UTF8.GetBytes(json);

                Vector3 pos = _runtime.PlayerSync.LocalHero != null
                    ? _runtime.PlayerSync.LocalHero.transform.position
                    : Vector3.zero;
                string scene = SceneManager.GetActiveScene().name;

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
                _runtime.Log.LogInfo($"Sent host save snapshot ({utf8.Length}B raw, compressed by Rust zstd) to #{requesterId}");
            }
            catch (Exception ex)
            {
                _runtime.Log.LogError($"ServeHostSaveRequest failed: {ex}");
            }
        }

        public void HandleApplyHostSave(HostSaveSyncMode mode, string sceneName, float x, float y, byte[]? rawJson)
        {
            if (rawJson == null || rawJson.Length == 0) return;
            try
            {
                string json = Encoding.UTF8.GetString(rawJson);
                SaveGameData? hostSave = SaveDataUtility.DeserializeSaveData<SaveGameData>(json);
                if (hostSave == null || hostSave.playerData == null || hostSave.sceneData == null)
                {
                    _runtime.SetNotice("房主存档解析失败");
                    return;
                }

                // Activate Guest Disk Save Guard BEFORE loading host save in memory!
                DiskSaveGuardActive = true;

                _suppressFlagEmit = true;
                try
                {
                    if (mode == HostSaveSyncMode.FullHostSave)
                    {
                        PlayerData.instance = hostSave.playerData;
                        SceneData.instance = hostSave.sceneData;
                    }
                    else
                    {
                        // HostWorldOnly: keep guest's personal character, replace SceneData world state
                        SceneData.instance = hostSave.sceneData;
                    }
                }
                finally
                {
                    _suppressFlagEmit = false;
                }

                _runtime.SetNotice("已载入房主存档（本地存档已开启写保护）");
                HandleExecuteTeleport(sceneName, x, y);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogError($"ApplyHostSave failed: {ex}");
                _runtime.SetNotice($"载入房主存档失败: {ex.Message}");
            }
        }

        public void HandleServeTeleportRequest(uint requesterId)
        {
            string scene = SceneManager.GetActiveScene().name;
            Vector3 pos = _runtime.PlayerSync.LocalHero != null
                ? _runtime.PlayerSync.LocalHero.transform.position
                : Vector3.zero;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.ProvideTeleport,
                PlayerId = requesterId,
                TextA = scene,
                FloatA = pos.x,
                FloatB = pos.y,
            });
        }

        public void HandleExecuteTeleport(string sceneName, float x, float y)
        {
            if (string.IsNullOrEmpty(sceneName)) return;

            string curScene = SceneManager.GetActiveScene().name;
            if (curScene == sceneName && _runtime.PlayerSync.LocalHero != null)
            {
                _runtime.PlayerSync.LocalHero.transform.position =
                    new Vector3(x, y, _runtime.PlayerSync.LocalHero.transform.position.z);
                return;
            }

            _pendingWarpScene = sceneName;
            _pendingWarpPos = new Vector2(x, y);
            _pendingWarpExpire = Time.unscaledTime + 15f;
            _hasPendingWarpPos = true;

            try
            {
                var gm = GameManager.instance;
                if (gm != null)
                {
                    gm.BeginSceneTransition(new GameManager.SceneLoadInfo
                    {
                        SceneName = sceneName,
                        EntryGateName = "left1",
                        HeroLeaveDirection = GatePosition.unknown,
                        EntryDelay = 0f,
                        WaitForSceneTransitionCameraFade = false,
                        PreventCameraFadeOut = false,
                        Visualization = GameManager.SceneLoadVisualizations.Default,
                    });
                }
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"Teleport transition failed: {ex.Message}");
            }
        }
    }
}
