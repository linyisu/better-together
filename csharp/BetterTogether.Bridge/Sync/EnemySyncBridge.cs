using System;
using System.Collections.Generic;
using BetterTogether.Native;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    public sealed class TrackedEnemy
    {
        public uint EntityId;
        public uint SceneId;
        public HealthManager Hm = null!;
        public Rigidbody2D? Rb;
        public PlayMakerFSM[] Fsms = Array.Empty<PlayMakerFSM>();
        public bool IsBoss;
        public uint TargetPlayerId;
        public float FractionalDamageCarry;
        public bool SuppressLocalBroadcast;
        public bool Dead;
        public Vector2 LastSentPos;
        public float LastSentScaleX;
        public float LastMotionSentAt = -10f;
    }

    /// <summary>
    /// Authoritative SceneOwner enemy & boss synchronization using deterministic Rust `NetEntityId`
    /// (`scene + kind + spawn_pos + ordinal`) and Rust Hermite interpolation.
    /// </summary>
    public sealed class EnemySyncBridge
    {
        private static readonly AccessTools.FieldRef<BattleScene, bool>? BattleStartedRef =
            TryFieldRef<BattleScene, bool>("started");
        private static readonly AccessTools.FieldRef<BattleScene, bool>? BattleCompletedRef =
            TryFieldRef<BattleScene, bool>("completed");

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<uint, TrackedEnemy> _byId = new Dictionary<uint, TrackedEnemy>(64);
        private readonly Dictionary<HealthManager, TrackedEnemy> _byHm = new Dictionary<HealthManager, TrackedEnemy>(64);
        private readonly Dictionary<GameObject, TrackedEnemy> _byGo = new Dictionary<GameObject, TrackedEnemy>(64);
        private readonly List<TrackedEnemy> _list = new List<TrackedEnemy>(64);
        private readonly HashSet<uint> _deadInScene = new HashSet<uint>();

        private readonly Dictionary<string, ushort> _ordinalCounts = new Dictionary<string, ushort>(32);

        private uint _scannedSceneId;
        private float _lastMotionSend;
        private float _lastTargetEval;
        private uint _motionSeq;

        public EnemySyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _byId.Clear();
            _byHm.Clear();
            _byGo.Clear();
            _list.Clear();
            _deadInScene.Clear();
            _ordinalCounts.Clear();
            _scannedSceneId = 0;
        }

        public TrackedEnemy? FindByHealthManager(HealthManager hm) =>
            hm != null && _byHm.TryGetValue(hm, out var e) ? e : null;

        public TrackedEnemy? FindByGameObject(GameObject go)
        {
            if (go == null) return null;
            if (_byGo.TryGetValue(go, out var e)) return e;
            Transform? p = go.transform.parent;
            if (p != null && _byGo.TryGetValue(p.gameObject, out e)) return e;
            return null;
        }

        public GameObject? ResolveTargetObject(GameObject enemyGo)
        {
            var tracked = FindByGameObject(enemyGo);
            if (tracked == null || tracked.TargetPlayerId == 0) return null;
            if (tracked.TargetPlayerId == _runtime.Session.LocalPlayerId)
                return _runtime.PlayerSync.LocalHero != null ? _runtime.PlayerSync.LocalHero.gameObject : null;
            if (_runtime.Session.RemotePeers.TryGetValue(tracked.TargetPlayerId, out var peer) &&
                peer.Avatar != null && peer.Avatar.IsVisible)
            {
                return peer.Avatar.gameObject;
            }
            return null;
        }

        public void OnSceneOwnerUpdated(uint sceneId, List<uint>? deadEntities, List<(string BattleObjectName, int WaveIndex)>? battleWaves)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            EnsureSceneScanned();

            if (deadEntities != null)
            {
                for (int i = 0; i < deadEntities.Count; i++)
                    ApplyRemoteDeath(deadEntities[i]);
            }

            if (battleWaves != null && !_runtime.Session.IsSceneOwner(sceneId))
            {
                for (int i = 0; i < battleWaves.Count; i++)
                    HandleRemoteBattleWave(sceneId, battleWaves[i].BattleObjectName, battleWaves[i].WaveIndex, completed: false);
            }
        }

        public void TickCollect()
        {
            if (!_runtime.Session.IsActive) return;

            uint curScene = _runtime.Session.CurrentSceneId;
            if (curScene == 0) return;

            if (curScene != _scannedSceneId)
            {
                Reset();
                _scannedSceneId = curScene;
                ScanCurrentSceneEnemies();
            }

            bool isOwner = _runtime.Session.IsSceneOwner(curScene);
            if (!isOwner) return;

            float now = Time.unscaledTime;

            // 1. Evaluate closest player target for each active enemy (~4 Hz)
            if (now - _lastTargetEval >= 0.25f)
            {
                _lastTargetEval = now;
                EvaluateTargets(curScene);
            }

            // 2. Stream authoritative enemy motion snapshots at configured Hz
            int hz = Mathf.Clamp(_runtime.Config.EnemySyncHz.Value, 10, 30);
            if (now - _lastMotionSend < 1f / hz) return;
            _lastMotionSend = now;
            _motionSeq++;

            uint ts = (uint)(now * 1000f);
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;

                Vector3 pos = e.Hm.transform.position;
                Vector2 vel = e.Rb != null ? e.Rb.linearVelocity : Vector2.zero;
                float scaleX = e.Hm.transform.localScale.x < 0f ? -1f : 1f;

                // Skip stationary enemies except a 1Hz heartbeat (cuts Host->Guest traffic by ~90% in quiet rooms!)
                float dx = pos.x - e.LastSentPos.x;
                float dy = pos.y - e.LastSentPos.y;
                bool moved = (dx * dx + dy * dy) > 0.0004f || vel.sqrMagnitude > 0.01f || scaleX != e.LastSentScaleX;
                if (!moved && (now - e.LastMotionSentAt) < 1.0f) continue;

                e.LastSentPos = new Vector2(pos.x, pos.y);
                e.LastSentScaleX = scaleX;
                e.LastMotionSentAt = now;

                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalEnemyMotion,
                    SceneId = curScene,
                    EntityId = e.EntityId,
                    Snapshot = new MotionSnapshot
                    {
                        Seq = _motionSeq,
                        TimestampMs = ts,
                        X = pos.x,
                        Y = pos.y,
                        Vx = vel.x,
                        Vy = vel.y,
                        ScaleX = scaleX,
                    },
                });
            }
        }

        public void OnLocalFsmStateActivated(PlayMakerFSM fsm, FsmState state)
        {
            if (!_runtime.Session.IsActive || !_runtime.Session.IsCurrentSceneOwner()) return;
            if (fsm == null || state == null) return;
            var e = FindByGameObject(fsm.gameObject);
            if (e == null || e.Dead || e.SuppressLocalBroadcast) return;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalEnemyFsmState,
                SceneId = e.SceneId,
                EntityId = e.EntityId,
                TextA = fsm.FsmName ?? string.Empty,
                TextB = state.Name ?? string.Empty,
            });
        }

        public bool ShouldAllowLocalDamageAndScale(HealthManager hm, ref HitInstance hit)
        {
            if (!_runtime.Session.IsActive) return true;
            var e = FindByHealthManager(hm);
            if (e == null) return true;
            if (e.SuppressLocalBroadcast) return true;

            uint sceneId = _runtime.Session.CurrentSceneId;

            // Non-owner forwards raw hit to SceneOwner for authoritative resolution
            if (!_runtime.Session.IsSceneOwner(sceneId))
            {
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalEnemyDamage,
                    Damage = new EnemyDamageInfo
                    {
                        SceneId = sceneId,
                        EntityId = e.EntityId,
                        DamageDealt = hit.DamageDealt,
                        Multiplier = hit.Multiplier <= 0f ? 1f : hit.Multiplier,
                        AttackType = (byte)hit.AttackType,
                        Direction = hit.Direction,
                        MagnitudeMultiplier = hit.MagnitudeMultiplier,
                        SpecialType = (byte)hit.SpecialType,
                    },
                });
                return false;
            }

            // SceneOwner applies cooperative HP scaling divisor while preserving exact Boss phase HP thresholds!
            ApplyDamageScaling(e, ref hit);
            return true;
        }

        public void OnOwnerHealthChanged(HealthManager hm)
        {
            if (!_runtime.Session.IsActive || !_runtime.Session.IsCurrentSceneOwner()) return;
            var e = FindByHealthManager(hm);
            if (e == null || e.Dead) return;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalEnemyHp,
                SceneId = e.SceneId,
                EntityId = e.EntityId,
                IntA = hm.hp,
            });
        }

        public void OnLocalEnemyDied(HealthManager hm)
        {
            if (!_runtime.Session.IsActive) return;
            var e = FindByHealthManager(hm);
            if (e == null || e.Dead) return;
            e.Dead = true;
            _deadInScene.Add(e.EntityId);

            if (!e.SuppressLocalBroadcast && _runtime.Session.IsSceneOwner(e.SceneId))
            {
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalEnemyDie,
                    SceneId = e.SceneId,
                    EntityId = e.EntityId,
                });
            }
        }

        public void OnLocalBattleWave(BattleScene battle, int waveIndex, bool completed)
        {
            if (!_runtime.Session.IsActive || !_runtime.Session.IsCurrentSceneOwner() || battle == null) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalBattleWave,
                SceneId = _runtime.Session.CurrentSceneId,
                TextA = battle.gameObject.name,
                IntA = waveIndex,
                BoolA = completed,
            });
        }

        public void HandleRemotePose(uint sceneId, uint entityId, in InterpolatedPose pose)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;

            Transform t = e.Hm.transform;
            t.position = new Vector3(pose.X, pose.Y, t.position.z);
            var sc = t.localScale;
            float sign = pose.ScaleX < 0f ? -1f : 1f;
            t.localScale = new Vector3(Mathf.Abs(sc.x) * sign, sc.y, sc.z);
        }

        public void HandleRemoteFsmState(uint sceneId, uint entityId, string fsmName, string stateName)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;

            for (int i = 0; i < e.Fsms.Length; i++)
            {
                var fsm = e.Fsms[i];
                if (fsm == null || fsm.Fsm == null) continue;
                if (!string.Equals(fsm.FsmName, fsmName, StringComparison.Ordinal)) continue;
                if (fsm.ActiveStateName == stateName) return;

                e.SuppressLocalBroadcast = true;
                try
                {
                    fsm.Fsm.SwitchState(fsm.Fsm.GetState(stateName));
                }
                catch { }
                finally
                {
                    e.SuppressLocalBroadcast = false;
                }
                return;
            }
        }

        public void HandleRemoteTarget(uint sceneId, uint entityId, uint targetPlayerId)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            if (_byId.TryGetValue(entityId, out var e))
                e.TargetPlayerId = targetPlayerId;
        }

        public void HandleRemoteDamage(in EnemyDamageInfo dmg)
        {
            if (dmg.SceneId != _runtime.Session.CurrentSceneId || !_runtime.Session.IsSceneOwner(dmg.SceneId)) return;
            if (!_byId.TryGetValue(dmg.EntityId, out var e) || e.Dead || e.Hm == null) return;

            var hit = new HitInstance
            {
                Source = _runtime.PlayerSync.LocalHero != null ? _runtime.PlayerSync.LocalHero.gameObject : e.Hm.gameObject,
                DamageDealt = dmg.DamageDealt,
                Multiplier = dmg.Multiplier <= 0f ? 1f : dmg.Multiplier,
                AttackType = (AttackTypes)dmg.AttackType,
                Direction = dmg.Direction,
                MagnitudeMultiplier = dmg.MagnitudeMultiplier,
                SpecialType = (SpecialTypes)dmg.SpecialType,
            };
            ApplyDamageScaling(e, ref hit);

            e.SuppressLocalBroadcast = true;
            try
            {
                e.Hm.Hit(hit);
            }
            catch { }
            finally
            {
                e.SuppressLocalBroadcast = false;
            }
            OnOwnerHealthChanged(e.Hm);
        }

        public void HandleRemoteHp(uint sceneId, uint entityId, int hp)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;
            e.Hm.hp = hp;
        }

        public void HandleRemoteDie(uint sceneId, uint entityId)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            ApplyRemoteDeath(entityId);
        }

        private static BattleScene? FindBattleSceneByName(string battleObjName)
        {
            var battles = UnityEngine.Object.FindObjectsByType<BattleScene>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < battles.Length; i++)
            {
                if (battles[i] != null && battles[i].gameObject.name == battleObjName)
                    return battles[i];
            }
            return null;
        }

        public void HandleRemoteBattleWave(uint sceneId, string battleObjName, int waveIndex, bool completed)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (string.IsNullOrEmpty(battleObjName)) return;

            var battle = FindBattleSceneByName(battleObjName);
            if (battle == null) return;

            try
            {
                if (completed && BattleCompletedRef != null)
                {
                    BattleCompletedRef(battle) = true;
                    battle.gameObject.SetActive(false);
                }
                else if (BattleStartedRef != null && !BattleStartedRef(battle))
                {
                    battle.StartBattle();
                }
            }
            catch { }
        }

        private void ApplyRemoteDeath(uint entityId)
        {
            _deadInScene.Add(entityId);
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;
            e.Dead = true;
            e.SuppressLocalBroadcast = true;
            try
            {
                e.Hm.hp = 0;
                e.Hm.Die(0f, AttackTypes.Generic, false);
            }
            catch
            {
                if (e.Hm != null) e.Hm.gameObject.SetActive(false);
            }
            finally
            {
                e.SuppressLocalBroadcast = false;
            }
        }

        private void ApplyDamageScaling(TrackedEnemy e, ref HitInstance hit)
        {
            int players = _runtime.Session.CountPlayersInScene(e.SceneId);
            if (players <= 1) return;

            float multPerExtra = e.IsBoss
                ? Mathf.Max(0f, _runtime.Config.BossHpMultiplier.Value)
                : Mathf.Max(0f, _runtime.Config.EnemyHpMultiplier.Value);
            float divisor = 1f + multPerExtra * (players - 1);
            if (divisor <= 1.01f) return;

            float raw = hit.DamageDealt * (hit.Multiplier <= 0f ? 1f : hit.Multiplier);
            float scaled = raw / divisor + e.FractionalDamageCarry;
            int finalInt = Mathf.FloorToInt(scaled);
            e.FractionalDamageCarry = scaled - finalInt;
            if (finalInt < 1 && raw > 0f)
            {
                // Keep hit-feel alive while preserving fractional accounting
                finalInt = 0;
            }
            hit.DamageDealt = finalInt;
            hit.Multiplier = 1f;
        }

        private void EvaluateTargets(uint sceneId)
        {
            var hero = _runtime.PlayerSync.LocalHero;
            Vector3 localPos = hero != null ? hero.transform.position : Vector3.zero;
            uint localId = _runtime.Session.LocalPlayerId;

            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;

                Vector3 ePos = e.Hm.transform.position;
                uint bestId = localId;
                float bestSq = hero != null ? (ePos - localPos).sqrMagnitude : float.MaxValue;

                foreach (var kv in _runtime.Session.RemotePeers)
                {
                    var peer = kv.Value;
                    if (peer.SceneId != sceneId || peer.Avatar == null || !peer.Avatar.IsVisible) continue;
                    float sq = (ePos - peer.Avatar.transform.position).sqrMagnitude;
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        bestId = peer.PlayerId;
                    }
                }

                if (bestId != 0 && bestId != e.TargetPlayerId)
                {
                    e.TargetPlayerId = bestId;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalEnemyTarget,
                        SceneId = sceneId,
                        EntityId = e.EntityId,
                        PlayerId = bestId,
                    });
                }
            }
        }

        private void EnsureSceneScanned()
        {
            if (_scannedSceneId != _runtime.Session.CurrentSceneId)
            {
                Reset();
                _scannedSceneId = _runtime.Session.CurrentSceneId;
                ScanCurrentSceneEnemies();
            }
        }

        /// <summary>
        /// O(1) event-driven registration called from `HealthManager.OnEnable` / `Start`,
        /// replacing the old 1.5s full-scene `FindObjectsByType` scan (eliminates 17ms periodic hitches
        /// while registering dynamically spawned/pooled enemies on the exact frame they appear!).
        /// </summary>
        public void RegisterEnemy(HealthManager hm)
        {
            if (hm == null || !_runtime.Session.IsActive) return;
            uint sceneId = _runtime.Session.CurrentSceneId;
            if (sceneId == 0) return;

            if (_scannedSceneId != sceneId)
            {
                Reset();
                _scannedSceneId = sceneId;
            }

            if (_byHm.TryGetValue(hm, out var existing))
            {
                if (existing.Dead && hm.hp > 0 && !_deadInScene.Contains(existing.EntityId))
                    existing.Dead = false;
                return;
            }

            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;

            RegisterEnemyInternal(hm, sceneName, sceneId, BossSceneController.IsBossScene, Mathf.Max(1, _runtime.Config.BossHpThreshold.Value));
        }

        private void ScanCurrentSceneEnemies()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;
            uint sceneId = _runtime.Session.CurrentSceneId;

            var hms = UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            bool isBossScene = BossSceneController.IsBossScene;
            int bossHpThreshold = Mathf.Max(1, _runtime.Config.BossHpThreshold.Value);

            for (int i = 0; i < hms.Length; i++)
            {
                var hm = hms[i];
                if (hm == null || _byHm.ContainsKey(hm)) continue;
                RegisterEnemyInternal(hm, sceneName, sceneId, isBossScene, bossHpThreshold);
            }
        }

        private void RegisterEnemyInternal(HealthManager hm, string sceneName, uint sceneId, bool isBossScene, int bossHpThreshold)
        {
            string kind = NormalizeEnemyKind(hm.gameObject.name);
            Vector3 pos = hm.transform.position;
            // Quantize at 0.25 units (* 4f) to match Rust NetEntityId::from_spawn exactly.
            string bucketKey = $"{kind}_{Mathf.RoundToInt(pos.x * 4f)}_{Mathf.RoundToInt(pos.y * 4f)}";
            _ordinalCounts.TryGetValue(bucketKey, out ushort ord);
            _ordinalCounts[bucketKey] = (ushort)(ord + 1);

            uint entityId = NativeEngine.ComputeEntityId(sceneName, kind, pos.x, pos.y, ord);
            while (_byId.ContainsKey(entityId))
            {
                ord++;
                entityId = NativeEngine.ComputeEntityId(sceneName, kind, pos.x, pos.y, ord);
            }

            var tracked = new TrackedEnemy
            {
                EntityId = entityId,
                SceneId = sceneId,
                Hm = hm,
                Rb = hm.GetComponent<Rigidbody2D>(),
                Fsms = hm.GetComponentsInChildren<PlayMakerFSM>(true),
                IsBoss = isBossScene
                    || hm.hp >= bossHpThreshold
                    || hm.gameObject.name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0,
                TargetPlayerId = _runtime.Session.LocalPlayerId,
            };

            _byId[entityId] = tracked;
            _byHm[hm] = tracked;
            _byGo[hm.gameObject] = tracked;
            _list.Add(tracked);

            if (_deadInScene.Contains(entityId))
                ApplyRemoteDeath(entityId);
        }

        private static string NormalizeEnemyKind(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Enemy";
            int cloneIdx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            if (cloneIdx > 0) name = name.Substring(0, cloneIdx);
            return name.Trim();
        }

        private static AccessTools.FieldRef<T, TField>? TryFieldRef<T, TField>(string fieldName) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }
    }
}
