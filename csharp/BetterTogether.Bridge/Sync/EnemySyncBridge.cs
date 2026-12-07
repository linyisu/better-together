using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    public struct EnemyTakeDamageState
    {
        public bool ForwardToOwner;
        public uint SceneId;
        public uint EntityId;
        public int SavedHp;
        public HealthManager? SendDamageTo;
        public int SavedForwardedHp;
        public HitInstance OriginalHit;
    }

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
        /// <summary>True only while applying an authoritative remote death/FSM state on a non-owner.</summary>
        public bool SuppressLocalBroadcast;
        /// <summary>True on SceneOwner while executing a remote teammate's forwarded hit (does NOT suppress Die broadcast!).</summary>
        public bool ApplyingRemoteDamage;
        public bool Dead;
        public Vector2 LastSentPos;
        public float LastSentScaleX;
        public float LastMotionSentAt = -10f;
    }

    /// <summary>
    /// Authoritative SceneOwner enemy & boss synchronization using deterministic Rust `NetEntityId`
    /// (`scene + hierarchy_path_or_kind + awake_spawn_pos + ordinal`) and Rust Hermite interpolation.
    /// </summary>
    public sealed class EnemySyncBridge
    {
        private sealed class EnemySpawnInfo
        {
            public string KeyKind = string.Empty;
            public Vector3 SpawnPos;
            public bool IsClone;
            public string SceneName = string.Empty;
        }

        private static readonly ConditionalWeakTable<HealthManager, EnemySpawnInfo> SpawnInfoTable =
            new ConditionalWeakTable<HealthManager, EnemySpawnInfo>();

        private static int _applyingRemoteDamageDepth;
        public static bool IsApplyingRemoteDamage => _applyingRemoteDamageDepth > 0;

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<uint, TrackedEnemy> _byId = new Dictionary<uint, TrackedEnemy>(64);
        private readonly Dictionary<HealthManager, TrackedEnemy> _byHm = new Dictionary<HealthManager, TrackedEnemy>(64);
        private readonly Dictionary<GameObject, TrackedEnemy> _byGo = new Dictionary<GameObject, TrackedEnemy>(64);
        private readonly Dictionary<string, BattleScene> _battleScenesByName = new Dictionary<string, BattleScene>(8);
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

        /// <summary>
        /// Records immutable spawn position & hierarchy path at Awake() before AI/physics can move the enemy.
        /// Safe to call even before joining/hosting a room.
        /// </summary>
        public static void CaptureSpawnInfo(HealthManager hm)
        {
            if (hm == null) return;
            if (SpawnInfoTable.TryGetValue(hm, out var existing))
            {
                // Pooled (Clone) enemies reused in a new scene or respawned alive get refreshed spawn coords
                if (existing.IsClone && !hm.isDead && hm.hp > 0)
                {
                    string curScene = hm.gameObject.scene.IsValid() ? hm.gameObject.scene.name : string.Empty;
                    if (!string.IsNullOrEmpty(curScene) && curScene != existing.SceneName)
                    {
                        existing.SceneName = curScene;
                        existing.SpawnPos = hm.transform.position;
                    }
                }
                return;
            }

            bool isClone = hm.gameObject.name.IndexOf("(Clone)", StringComparison.Ordinal) >= 0;
            var info = new EnemySpawnInfo
            {
                IsClone = isClone,
                KeyKind = isClone ? NormalizeEnemyKind(hm.gameObject.name) : BuildHierarchyPath(hm.transform),
                SpawnPos = hm.transform.position,
                SceneName = hm.gameObject.scene.IsValid() ? hm.gameObject.scene.name : string.Empty,
            };
            SpawnInfoTable.Add(hm, info);
        }

        public void Reset()
        {
            _byId.Clear();
            _byHm.Clear();
            _byGo.Clear();
            _battleScenesByName.Clear();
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
            var hm = go.GetComponentInParent<HealthManager>(true);
            if (hm != null && _byHm.TryGetValue(hm, out e))
            {
                _byGo[go] = e;
                return e;
            }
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

                // Safety net: if an enemy's isDead became true outside patched Die paths, broadcast death immediately
                if (e.Hm.isDead)
                {
                    OnLocalEnemyDied(e.Hm);
                    continue;
                }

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

        public bool OnBeforeTakeDamage(HealthManager hm, ref HitInstance hit, out EnemyTakeDamageState state)
        {
            state = default;
            if (!_runtime.Session.IsActive || hm == null) return true;

            var e = FindByHealthManager(hm);
            if (e == null)
            {
                RegisterEnemy(hm);
                e = FindByHealthManager(hm);
            }
            if (e == null) return true;
            if (e.SuppressLocalBroadcast || e.ApplyingRemoteDamage) return true;

            uint sceneId = e.SceneId != 0 ? e.SceneId : _runtime.Session.CurrentSceneId;

            // Non-owner: let Silksong execute full local hit feel (flash, VFX, audio, silk gain, pogo bounce)
            // without killing the local enemy or mutating HP to a magic probe value, then forward exact damage.
            if (!_runtime.Session.IsSceneOwner(sceneId))
            {
                HealthManager? forwarded = GameInterop.HmSendDamageTo != null ? GameInterop.HmSendDamageTo(hm) : null;
                state = new EnemyTakeDamageState
                {
                    ForwardToOwner = true,
                    SceneId = sceneId,
                    EntityId = e.EntityId,
                    SavedHp = hm.hp,
                    SendDamageTo = forwarded,
                    SavedForwardedHp = forwarded != null ? forwarded.hp : 0,
                    OriginalHit = hit,
                };

                hit.NonLethal = true;
                return true;
            }

            // SceneOwner applies cooperative HP scaling divisor while preserving exact Boss phase HP thresholds!
            ApplyDamageScaling(e, ref hit);
            return true;
        }

        public void OnAfterTakeDamage(HealthManager hm, in EnemyTakeDamageState state)
        {
            if (!_runtime.Session.IsActive || hm == null) return;

            if (state.ForwardToOwner)
            {
                int dealt = state.SavedHp - hm.hp;
                hm.hp = state.SavedHp;

                if (state.SendDamageTo != null)
                {
                    int fwdDealt = state.SavedForwardedHp - state.SendDamageTo.hp;
                    state.SendDamageTo.hp = state.SavedForwardedHp;
                    if (dealt <= 0 && fwdDealt > 0)
                        dealt = fwdDealt;
                }

                // If NonLethal clamped HP at 1 while raw damage exceeded remaining HP, preserve full raw damage
                float rawMult = state.OriginalHit.Multiplier <= 0f ? 1f : state.OriginalHit.Multiplier;
                int rawHitDamage = Mathf.RoundToInt(state.OriginalHit.DamageDealt * rawMult);
                if (dealt > 0 && rawHitDamage > dealt && state.SavedHp <= rawHitDamage)
                    dealt = rawHitDamage;

                // If dealt <= 0, the enemy was genuinely immune to this attack locally (e.g. IsImmuneTo returned early)
                if (dealt <= 0) return;

                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalEnemyDamage,
                    Damage = new EnemyDamageInfo
                    {
                        SceneId = state.SceneId,
                        EntityId = state.EntityId,
                        DamageDealt = dealt,
                        Multiplier = 1f,
                        AttackType = (byte)state.OriginalHit.AttackType,
                        Direction = state.OriginalHit.Direction,
                        MagnitudeMultiplier = state.OriginalHit.MagnitudeMultiplier,
                        SpecialType = (byte)state.OriginalHit.SpecialType,
                    },
                });
                return;
            }

            OnOwnerHealthChanged(hm);
        }

        public void OnOwnerHealthChanged(HealthManager hm)
        {
            if (!_runtime.Session.IsActive || !_runtime.Session.IsCurrentSceneOwner() || hm == null) return;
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
            if (!_runtime.Session.IsActive || hm == null) return;
            var e = FindByHealthManager(hm);
            if (e == null)
            {
                RegisterEnemy(hm);
                e = FindByHealthManager(hm);
            }
            if (e == null || e.Dead) return;
            e.Dead = true;
            _deadInScene.Add(e.EntityId);

            // NOTE: ApplyingRemoteDamage is intentionally NOT checked here — when a Guest lands the killing
            // blow forwarded to SceneOwner, SceneOwner MUST broadcast LocalEnemyDie back to all peers!
            if (!e.SuppressLocalBroadcast && _runtime.Session.IsSceneOwner(e.SceneId))
            {
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalEnemyDie,
                    SceneId = e.SceneId,
                    EntityId = e.EntityId,
                });

                // Immediately persist permanent enemy/destructible deaths so SceneData syncs right away
                if (!hm.ignorePersistence)
                {
                    var pbi = hm.GetComponent<PersistentBoolItem>();
                    if (pbi != null)
                    {
                        try { pbi.SaveState(); } catch { }
                    }
                }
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

            // Dampen local Rigidbody2D drift on Non-Owner so enemies don't slide/fall out of sync with SceneOwner
            if (e.Rb != null && e.Rb.bodyType == RigidbodyType2D.Dynamic)
            {
                e.Rb.linearVelocity = Vector2.zero;
            }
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
                    FsmState? targetState = fsm.Fsm.GetState(stateName);
                    if (targetState != null)
                        fsm.Fsm.SwitchState(targetState);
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

        public void HandleRemoteDamage(uint fromPlayerId, in EnemyDamageInfo dmg)
        {
            if (dmg.SceneId != _runtime.Session.CurrentSceneId || !_runtime.Session.IsSceneOwner(dmg.SceneId)) return;
            EnsureSceneScanned();
            if (!_byId.TryGetValue(dmg.EntityId, out var e) || e.Dead || e.Hm == null) return;

            // Use the remote attacker's Avatar as HitInstance.Source so directional shields & knockback
            // evaluate from the attacker's actual side rather than the SceneOwner's position!
            GameObject sourceObj = e.Hm.gameObject;
            if (fromPlayerId != 0 &&
                _runtime.Session.RemotePeers.TryGetValue(fromPlayerId, out var attacker) &&
                attacker.Avatar != null)
            {
                sourceObj = attacker.Avatar.gameObject;
            }

            var hit = new HitInstance
            {
                Source = sourceObj,
                DamageDealt = dmg.DamageDealt,
                Multiplier = dmg.Multiplier <= 0f ? 1f : dmg.Multiplier,
                AttackType = (AttackTypes)dmg.AttackType,
                Direction = dmg.Direction,
                MagnitudeMultiplier = dmg.MagnitudeMultiplier,
                SpecialType = (SpecialTypes)dmg.SpecialType,
                IsFirstHit = true,
                IgnoreInvulnerable = true,
                CanWeakHit = true,
            };
            ApplyDamageScaling(e, ref hit);

            // Clear brief per-hit evasion window so simultaneous Host + Guest attacks never swallow each other
            if (GameInterop.HmEvasionByHitRemaining != null)
                GameInterop.HmEvasionByHitRemaining(e.Hm) = -1f;

            e.ApplyingRemoteDamage = true;
            _applyingRemoteDamageDepth++;
            try
            {
                e.Hm.Hit(hit);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"HandleRemoteDamage({dmg.EntityId}) failed: {ex.Message}");
            }
            finally
            {
                _applyingRemoteDamageDepth--;
                e.ApplyingRemoteDamage = false;
            }

            if (e.Hm == null) return;
            if (e.Hm.isDead || e.Hm.hp <= 0)
            {
                OnLocalEnemyDied(e.Hm);
            }
            else
            {
                OnOwnerHealthChanged(e.Hm);
            }
        }

        public void HandleRemoteHp(uint sceneId, uint entityId, int hp)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;
            e.Hm.hp = hp;
            if (hp <= 0)
            {
                ApplyRemoteDeath(entityId);
            }
        }

        public void HandleRemoteDie(uint sceneId, uint entityId)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            EnsureSceneScanned();
            ApplyRemoteDeath(entityId);
        }

        private BattleScene? FindBattleSceneByName(string battleObjName)
        {
            if (_battleScenesByName.TryGetValue(battleObjName, out var cached) && cached != null)
                return cached;

            var battles = UnityEngine.Object.FindObjectsByType<BattleScene>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < battles.Length; i++)
            {
                var b = battles[i];
                if (b == null) continue;
                _battleScenesByName[b.gameObject.name] = b;
                if (b.gameObject.name == battleObjName)
                    return b;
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
                if (completed && GameInterop.BattleCompleted != null)
                {
                    GameInterop.BattleCompleted(battle) = true;
                    battle.gameObject.SetActive(false);
                }
                else if (GameInterop.BattleStarted != null && !GameInterop.BattleStarted(battle))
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
                if (!e.Hm.isDead)
                {
                    e.Hm.Die(
                        attackDirection: 0f,
                        attackType: AttackTypes.Generic,
                        nailElement: NailElements.None,
                        damageSource: null,
                        ignoreEvasion: true,
                        corpseFlingMultiplier: 1f,
                        overrideSpecialDeath: false,
                        disallowDropFling: false);
                }

                // Fallback: HealthManager.Die() does NOT deactivate GameObjects when EnemyDeathEffects is null
                // (or if non-special-death Die early-returned). Guarantee dead enemies don't stay alive on screen!
                if (e.Hm != null && e.Hm.gameObject != null)
                {
                    if (!e.Hm.isDead && !e.Hm.hasSpecialDeath)
                    {
                        e.Hm.SetDead();
                        e.Hm.gameObject.SetActive(false);
                    }
                    else if (e.Hm.isDead && e.Hm.gameObject.activeSelf && e.Hm.GetComponent<EnemyDeathEffects>() == null)
                    {
                        e.Hm.gameObject.SetActive(false);
                    }
                }
            }
            catch
            {
                if (e.Hm != null && e.Hm.gameObject != null)
                    e.Hm.gameObject.SetActive(false);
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
                ? Mathf.Max(0f, _runtime.EffectiveBossHpMultiplier)
                : Mathf.Max(0f, _runtime.EffectiveEnemyHpMultiplier);
            float divisor = 1f + multPerExtra * (players - 1);
            if (divisor <= 1.01f) return;

            float raw = hit.DamageDealt * (hit.Multiplier <= 0f ? 1f : hit.Multiplier);
            float scaled = raw / divisor + e.FractionalDamageCarry;
            int finalInt = Mathf.FloorToInt(scaled);
            if (finalInt < 1 && raw > 0f)
            {
                // Guarantee hit-confirm (at least 1 damage) while keeping exact long-run damage via signed carry
                finalInt = 1;
            }
            e.FractionalDamageCarry = scaled - finalInt;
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
        /// O(1) event-driven registration called from `HealthManager.OnEnable` / `Start`.
        /// Verifies the enemy belongs to the active scene to avoid additive scene-load races.
        /// </summary>
        public void RegisterEnemy(HealthManager hm)
        {
            if (hm == null || !_runtime.Session.IsActive) return;
            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId == 0) return;

            string hmSceneName = hm.gameObject.scene.IsValid() ? hm.gameObject.scene.name : SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(hmSceneName)) return;
            uint hmSceneId = NativeEngine.ComputeSceneId(hmSceneName);
            if (hmSceneId != curSceneId) return;

            if (_scannedSceneId != curSceneId)
            {
                Reset();
                _scannedSceneId = curSceneId;
                ScanCurrentSceneEnemies();
                if (_byHm.ContainsKey(hm)) return;
            }

            if (_byHm.TryGetValue(hm, out var existing))
            {
                if (existing.Dead && !hm.isDead && hm.hp > 0 && !_deadInScene.Contains(existing.EntityId))
                    existing.Dead = false;
                return;
            }

            CaptureSpawnInfo(hm);
            RegisterEnemyInternal(hm, hmSceneName, curSceneId, BossSceneController.IsBossScene, Mathf.Max(1, _runtime.EffectiveBossHpThreshold));
        }

        private void ScanCurrentSceneEnemies()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;
            uint sceneId = _runtime.Session.CurrentSceneId;

            var hms = UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var candidates = new List<(HealthManager hm, EnemySpawnInfo info)>(hms.Length);

            for (int i = 0; i < hms.Length; i++)
            {
                var hm = hms[i];
                if (hm == null || _byHm.ContainsKey(hm)) continue;
                if (!hm.gameObject.scene.IsValid() || !string.Equals(hm.gameObject.scene.name, sceneName, StringComparison.Ordinal))
                    continue;
                CaptureSpawnInfo(hm);
                if (SpawnInfoTable.TryGetValue(hm, out var info))
                    candidates.Add((hm, info));
            }

            // Deterministic ordering so duplicate-bucket ordinals NEVER differ between Host & Guest!
            candidates.Sort((a, b) =>
            {
                int cmp = string.CompareOrdinal(a.info.KeyKind, b.info.KeyKind);
                if (cmp != 0) return cmp;
                cmp = Mathf.RoundToInt(a.info.SpawnPos.x * 4f).CompareTo(Mathf.RoundToInt(b.info.SpawnPos.x * 4f));
                if (cmp != 0) return cmp;
                cmp = Mathf.RoundToInt(a.info.SpawnPos.y * 4f).CompareTo(Mathf.RoundToInt(b.info.SpawnPos.y * 4f));
                if (cmp != 0) return cmp;
                return Mathf.RoundToInt(a.info.SpawnPos.z * 4f).CompareTo(Mathf.RoundToInt(b.info.SpawnPos.z * 4f));
            });

            bool isBossScene = BossSceneController.IsBossScene;
            int bossHpThreshold = Mathf.Max(1, _runtime.EffectiveBossHpThreshold);

            for (int i = 0; i < candidates.Count; i++)
            {
                RegisterEnemyInternal(candidates[i].hm, sceneName, sceneId, isBossScene, bossHpThreshold);
            }
        }

        private void RegisterEnemyInternal(HealthManager hm, string sceneName, uint sceneId, bool isBossScene, int bossHpThreshold)
        {
            CaptureSpawnInfo(hm);
            string keyKind;
            Vector3 spawnPos;
            if (SpawnInfoTable.TryGetValue(hm, out var info))
            {
                keyKind = info.KeyKind;
                spawnPos = info.SpawnPos;
            }
            else
            {
                keyKind = BuildHierarchyPath(hm.transform);
                spawnPos = hm.transform.position;
            }

            // Quantize at 0.25 units (* 4f) to match Rust NetEntityId::from_spawn exactly.
            string bucketKey = $"{keyKind}_{Mathf.RoundToInt(spawnPos.x * 4f)}_{Mathf.RoundToInt(spawnPos.y * 4f)}";
            _ordinalCounts.TryGetValue(bucketKey, out ushort ord);
            _ordinalCounts[bucketKey] = (ushort)(ord + 1);

            uint entityId = NativeEngine.ComputeEntityId(sceneName, keyKind, spawnPos.x, spawnPos.y, ord);
            while (_byId.ContainsKey(entityId))
            {
                ord++;
                entityId = NativeEngine.ComputeEntityId(sceneName, keyKind, spawnPos.x, spawnPos.y, ord);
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

        public static string BuildHierarchyPath(Transform tr)
        {
            if (tr == null) return "Enemy";
            var stack = new List<string>(8);
            Transform? cur = tr;
            while (cur != null)
            {
                stack.Add(NormalizeEnemyKind(cur.name));
                cur = cur.parent;
            }
            var sb = new StringBuilder(64);
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(stack[i]);
            }
            return sb.ToString();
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
