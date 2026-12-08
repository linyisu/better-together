using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using GlobalEnums;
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
        public SpriteFlash? Flash;
        public PlayMakerFSM[] Fsms = Array.Empty<PlayMakerFSM>();
        public readonly Dictionary<string, PlayMakerFSM> FsmsByKey = new Dictionary<string, PlayMakerFSM>(8, StringComparer.Ordinal);
        public readonly Dictionary<string, uint> LastAppliedFsmSeq = new Dictionary<string, uint>(8, StringComparer.Ordinal);
        public uint NextFsmStepSeq;
        public int InitHp;
        public bool IsBoss;
        public uint TargetPlayerId;
        public float TargetHoldUntil;
        public float FractionalDamageCarry;
        /// <summary>True only while applying an authoritative remote death/FSM state on a non-owner.</summary>
        public bool SuppressLocalBroadcast;
        /// <summary>True on SceneOwner while executing a remote teammate's forwarded hit (does NOT suppress Die broadcast!).</summary>
        public bool ApplyingRemoteDamage;
        public bool Dead;
        public Vector2 LastSentPos;
        public float LastSentScaleX;
        public float LastMotionSentAt = -10f;
        public float? SavedGravityScale;
        public List<Behaviour>? DisabledAiBehaviours;
    }

    /// <summary>
    /// Authoritative SceneOwner enemy, multi-part boss, and BattleScene arena synchronization:
    /// - Supports additive boss sub-scenes (`<Room>_boss` / `<Room>_boss_defeated`).
    /// - Preserves detached multi-part boss hand/weapon FSM bindings (`FsmOwnerTable`) with
    ///   relative hierarchy keys (`"HandL::Control"` vs `"HandR::Control"`).
    /// - Monotonically orders FSM transitions so late packets never rewind boss attacks.
    /// - Protects Non-Owner teammates across the room from remote grab/catch hero-stunning events.
    /// - Scales enemy HP, DoT (`ApplyExtraDamage`), and Boss Stance/Stun (`ApplyStunDamage`) without
    ///   mutating `HealthManager.hp` phase thresholds, while exempting full-HP 1-shot fodder kills.
    /// - Synchronizes `BattleScene` waves, completion, gate unlocking, and asymmetric co-op entry gates.
    /// </summary>
    public sealed class EnemySyncBridge
    {
        private const float TargetEvalIntervalSec = 0.25f;
        private const float TargetHoldDurationSec = 3.0f;
        private const float TargetSwitchDistanceAdvantage = 0.72f;
        /// <summary>
        /// Temporary HP cushion added on Non-Owner before `HealthManager.TakeDamage` runs with `hit.NonLethal = true`.
        /// Without this cushion, `NonLethal` clamps `hm.hp >= 1`, causing `SavedHp - hm.hp` to lose 1 damage on lethal
        /// blows and return `0` forever once `hm.hp == 1`!
        /// </summary>
        private const int NonLethalMeasureHeadroom = 100000;

        private sealed class EnemySpawnInfo
        {
            public string KeyKind = string.Empty;
            public Vector3 SpawnPos;
            public bool IsClone;
            public string SceneName = string.Empty;
        }

        private sealed class FsmOwnerBinding
        {
            public readonly TrackedEnemy Enemy;
            public readonly string FsmKey;

            public FsmOwnerBinding(TrackedEnemy enemy, string fsmKey)
            {
                Enemy = enemy;
                FsmKey = fsmKey;
            }
        }

        private const string BgGateWavePrefix = "@bggate:";

        private sealed class BgGateInfo
        {
            public bool IsBgGate;
        }

        private struct PendingBattleWaveUpdate
        {
            public uint SceneId;
            public string BattleName;
            public int WaveIndex;
            public bool Completed;
        }

        private static readonly ConditionalWeakTable<HealthManager, EnemySpawnInfo> SpawnInfoTable =
            new ConditionalWeakTable<HealthManager, EnemySpawnInfo>();
        private static readonly ConditionalWeakTable<PlayMakerFSM, FsmOwnerBinding> FsmOwnerTable =
            new ConditionalWeakTable<PlayMakerFSM, FsmOwnerBinding>();
        private static readonly ConditionalWeakTable<Fsm, BgGateInfo> BgGateInfoTable =
            new ConditionalWeakTable<Fsm, BgGateInfo>();

        private static int _applyingRemoteDamageDepth;
        private static int _applyingRemoteFsmDepth;
        private static int _applyingRemoteBattleStartDepth;
        private static int _bypassGateInterceptDepth;

        public static bool IsApplyingRemoteDamage => _applyingRemoteDamageDepth > 0;
        public static bool IsApplyingRemoteFsmState => _applyingRemoteFsmDepth > 0;
        public static bool IsApplyingRemoteBattleStart => _applyingRemoteBattleStartDepth > 0;

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<uint, TrackedEnemy> _byId = new Dictionary<uint, TrackedEnemy>(64);
        private readonly Dictionary<HealthManager, TrackedEnemy> _byHm = new Dictionary<HealthManager, TrackedEnemy>(64);
        private readonly Dictionary<GameObject, TrackedEnemy> _byGo = new Dictionary<GameObject, TrackedEnemy>(64);
        private readonly Dictionary<string, BattleScene> _battleScenesByName = new Dictionary<string, BattleScene>(8);
        private readonly List<PendingBattleWaveUpdate> _pendingBattleWaves = new List<PendingBattleWaveUpdate>(4);
        private readonly List<BattleScene> _pendingLockInArenas = new List<BattleScene>(4);
        private readonly HashSet<BattleScene> _lockedInArenas = new HashSet<BattleScene>();
        private readonly List<(BattleScene Arena, Gate Gate)> _heldArenaGates = new List<(BattleScene, Gate)>(4);
        private readonly Dictionary<PlayMakerFSM, (string CloseEvent, Vector2 Anchor)> _pendingBgGates =
            new Dictionary<PlayMakerFSM, (string, Vector2)>(8);
        private readonly List<PlayMakerFSM> _pendingBgGateSnapshot = new List<PlayMakerFSM>(8);
        private readonly HashSet<PlayMakerFSM> _closedBgGates = new HashSet<PlayMakerFSM>();
        private readonly Dictionary<string, PlayMakerFSM> _bgGateByPath = new Dictionary<string, PlayMakerFSM>(8, StringComparer.Ordinal);
        private readonly List<TrackedEnemy> _list = new List<TrackedEnemy>(64);
        private readonly HashSet<uint> _deadInScene = new HashSet<uint>();
        private readonly Dictionary<string, ushort> _ordinalCounts = new Dictionary<string, ushort>(32);

        private BattleScene? _currentRemoteStartingArena;
        private uint _scannedSceneId;
        private float _lastMotionSend;
        private float _lastTargetEval;
        private uint _motionSeq;

        public EnemySyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        /// <summary>
        /// Records immutable spawn position & hierarchy path at Awake() before AI/physics/unparenting runs.
        /// </summary>
        public static void CaptureSpawnInfo(HealthManager hm)
        {
            if (hm == null) return;
            if (SpawnInfoTable.TryGetValue(hm, out var existing))
            {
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
            _pendingBattleWaves.Clear();
            _pendingLockInArenas.Clear();
            _lockedInArenas.Clear();
            _heldArenaGates.Clear();
            _pendingBgGates.Clear();
            _pendingBgGateSnapshot.Clear();
            _closedBgGates.Clear();
            _bgGateByPath.Clear();
            _currentRemoteStartingArena = null;
            _list.Clear();
            _deadInScene.Clear();
            _ordinalCounts.Clear();
            _scannedSceneId = 0;
        }

        public void OnAdditiveSubSceneLoaded(Scene additiveScene)
        {
            if (!_runtime.Session.IsActive || !additiveScene.IsValid()) return;
            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId == 0) return;

            if (_scannedSceneId != curSceneId)
            {
                EnsureSceneScanned();
                return;
            }

            string activeRoomName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(activeRoomName)) return;

            var roots = additiveScene.GetRootGameObjects();
            var candidates = new List<(HealthManager hm, EnemySpawnInfo info)>(16);
            for (int r = 0; r < roots.Length; r++)
            {
                if (roots[r] == null) continue;
                var hms = roots[r].GetComponentsInChildren<HealthManager>(true);
                for (int i = 0; i < hms.Length; i++)
                {
                    var hm = hms[i];
                    if (hm == null || _byHm.ContainsKey(hm)) continue;
                    CaptureSpawnInfo(hm);
                    if (SpawnInfoTable.TryGetValue(hm, out var info))
                        candidates.Add((hm, info));
                }

                var battles = roots[r].GetComponentsInChildren<BattleScene>(true);
                for (int b = 0; b < battles.Length; b++)
                {
                    if (battles[b] != null)
                        _battleScenesByName[battles[b].gameObject.name] = battles[b];
                }
            }

            SortEnemyCandidates(candidates);
            bool isBossScene = BossSceneController.IsBossScene || additiveScene.name.IndexOf("_boss", StringComparison.OrdinalIgnoreCase) >= 0;
            int bossHpThreshold = Mathf.Max(1, _runtime.EffectiveBossHpThreshold);

            for (int i = 0; i < candidates.Count; i++)
                RegisterEnemyInternal(candidates[i].hm, activeRoomName, curSceneId, isBossScene, bossHpThreshold);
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

        private bool TryResolveEnemyFsm(PlayMakerFSM fsm, out TrackedEnemy enemy, out string fsmKey)
        {
            if (FsmOwnerTable.TryGetValue(fsm, out FsmOwnerBinding? binding) &&
                binding != null &&
                binding.Enemy.SceneId == _runtime.Session.CurrentSceneId)
            {
                enemy = binding.Enemy;
                fsmKey = binding.FsmKey;
                return true;
            }

            var found = FindByGameObject(fsm.gameObject);
            if (found != null)
            {
                string key = BuildFsmKey(found.Hm.transform, fsm);
                found.FsmsByKey[key] = fsm;
                FsmOwnerTable.Remove(fsm);
                FsmOwnerTable.Add(fsm, new FsmOwnerBinding(found, key));
                enemy = found;
                fsmKey = key;
                return true;
            }

            enemy = null!;
            fsmKey = string.Empty;
            return false;
        }

        public GameObject? ResolveTargetObject(GameObject enemyGo)
        {
            TrackedEnemy? tracked = FindByGameObject(enemyGo);
            if (tracked == null && enemyGo != null)
            {
                var fsm = enemyGo.GetComponent<PlayMakerFSM>();
                if (fsm != null && FsmOwnerTable.TryGetValue(fsm, out var binding))
                    tracked = binding.Enemy;
            }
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

            bool isOwner = _runtime.Session.IsSceneOwner(sceneId);
            ApplySceneOwnershipStateToAllEnemies(isOwner);

            if (deadEntities != null)
            {
                for (int i = 0; i < deadEntities.Count; i++)
                    ApplyRemoteDeath(deadEntities[i]);
            }

            if (battleWaves != null && !isOwner)
            {
                for (int i = 0; i < battleWaves.Count; i++)
                {
                    int rawWave = battleWaves[i].WaveIndex;
                    bool isCompleted = rawWave == int.MaxValue;
                    int cleanWave = isCompleted ? 0 : rawWave;
                    HandleRemoteBattleWave(sceneId, battleWaves[i].BattleObjectName, cleanWave, isCompleted);
                }
            }

            if (isOwner)
                BroadcastLiveEnemySnapshots();
        }

        public void OnPeerEnteredCurrentScene()
        {
            if (!_runtime.Session.IsActive || !_runtime.Session.IsCurrentSceneOwner())
                return;
            EnsureSceneScanned();
            BroadcastLiveEnemySnapshots();
        }

        public bool ShouldSuppressNonOwnerEnemyFsmEvent(Fsm fsm)
        {
            if (fsm == null || fsm.FsmComponent == null) return false;
            var go = fsm.FsmComponent.gameObject;
            if (go == null) return false;

            if (FsmOwnerTable.TryGetValue(fsm.FsmComponent, out var binding) &&
                binding != null &&
                binding.Enemy.SceneId == _runtime.Session.CurrentSceneId)
            {
                return !binding.Enemy.Dead;
            }

            var tracked = FindByGameObject(go);
            return tracked != null && !tracked.Dead;
        }

        private void ApplySceneOwnershipStateToAllEnemies(bool isOwner)
        {
            for (int i = 0; i < _list.Count; i++)
                ApplyEnemyOwnershipState(_list[i], isOwner);
        }

        private static void ApplyEnemyOwnershipState(TrackedEnemy e, bool isOwner)
        {
            if (e.Dead || e.Hm == null) return;

            if (!isOwner)
            {
                if (e.Rb != null && !e.SavedGravityScale.HasValue)
                {
                    e.SavedGravityScale = e.Rb.gravityScale;
                    e.Rb.gravityScale = 0f;
                    e.Rb.linearVelocity = Vector2.zero;
                }
                if (e.DisabledAiBehaviours == null)
                {
                    e.DisabledAiBehaviours = new List<Behaviour>(4);
                    DisableIfPresent<Walker>(e.Hm.gameObject, e.DisabledAiBehaviours);
                    DisableIfPresent<WalkerV2>(e.Hm.gameObject, e.DisabledAiBehaviours);
                    DisableIfPresent<Climber>(e.Hm.gameObject, e.DisabledAiBehaviours);
                    DisableIfPresent<FlockFlyer>(e.Hm.gameObject, e.DisabledAiBehaviours);
                }
            }
            else
            {
                if (e.Rb != null && e.SavedGravityScale.HasValue)
                {
                    e.Rb.gravityScale = e.SavedGravityScale.Value;
                    e.SavedGravityScale = null;
                }
                if (e.DisabledAiBehaviours != null)
                {
                    for (int i = 0; i < e.DisabledAiBehaviours.Count; i++)
                    {
                        var b = e.DisabledAiBehaviours[i];
                        if (b != null) b.enabled = true;
                    }
                    e.DisabledAiBehaviours = null;
                }
            }
        }

        private static void DisableIfPresent<T>(GameObject go, List<Behaviour> disabledList) where T : Behaviour
        {
            var comps = go.GetComponents<T>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && comps[i].enabled)
                {
                    comps[i].enabled = false;
                    disabledList.Add(comps[i]);
                }
            }
        }

        private void BroadcastLiveEnemySnapshots()
        {
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;
                foreach (var kv in e.FsmsByKey)
                {
                    var fsm = kv.Value;
                    if (fsm == null || string.IsNullOrEmpty(fsm.ActiveStateName)) continue;
                    uint seq = ++e.NextFsmStepSeq;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalEnemyFsmState,
                        SceneId = e.SceneId,
                        EntityId = e.EntityId,
                        TextA = kv.Key,
                        TextB = $"{seq}#{fsm.ActiveStateName}",
                    });
                }
                OnOwnerHealthChanged(e.Hm);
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

            FlushPendingBattleWaves(curScene);
            CheckHeldArenaGates();
            CheckPendingBgGates();

            bool isOwner = _runtime.Session.IsSceneOwner(curScene);
            if (!isOwner) return;

            float now = Time.unscaledTime;

            // 1. Evaluate player target for each active enemy with hysteresis (~4 Hz)
            if (now - _lastTargetEval >= TargetEvalIntervalSec)
            {
                _lastTargetEval = now;
                EvaluateTargets(curScene, now);
            }

            // 2. Stream authoritative enemy motion snapshots at configured Hz
            int hz = Mathf.Clamp(_runtime.Config.EnemySyncHz.Value, 10, 30);
            if (now - _lastMotionSend < 1f / hz) return;
            _lastMotionSend = now;
            _motionSeq++;

            bool simFrozen = Time.timeScale <= 0.001f || (GameManager.instance != null && GameManager.instance.isPaused);
            uint ts = (uint)(now * 1000f);
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;

                if (e.Hm.isDead)
                {
                    OnLocalEnemyDied(e.Hm);
                    continue;
                }

                Vector3 pos = e.Hm.transform.position;
                float scaleX = e.Hm.transform.localScale.x < 0f ? -1f : 1f;

                float dx = pos.x - e.LastSentPos.x;
                float dy = pos.y - e.LastSentPos.y;
                float dispSq = dx * dx + dy * dy;

                Vector2 vel;
                if (simFrozen)
                {
                    vel = Vector2.zero;
                }
                else if (e.LastMotionSentAt > 0f && dispSq <= 0.0001f)
                {
                    // Enemy position did not change since previous sample (pinned against floor/wall or idle):
                    // zero velocity so remote Hermite spline/extrapolator never bounces on residual rb gravity!
                    vel = Vector2.zero;
                }
                else
                {
                    vel = e.Rb != null ? e.Rb.linearVelocity : Vector2.zero;
                }

                bool moved = dispSq > 0.0004f || vel.sqrMagnitude > 0.01f || scaleX != e.LastSentScaleX;
                if (!moved && (now - e.LastMotionSentAt) < (simFrozen ? 0.25f : 1.0f)) continue;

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
            if (fsm == null || state == null || state.Fsm == null) return;

            // Ignore internal RunFSM sub-template transitions (`Fsm.Host != null`), which are not top-level states
            if (state.Fsm.Host != null) return;

            if (!TryResolveEnemyFsm(fsm, out TrackedEnemy e, out string fsmKey))
                return;
            if (e.Dead || e.SuppressLocalBroadcast) return;

            uint stepSeq = ++e.NextFsmStepSeq;
            string stateName = state.Name ?? string.Empty;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalEnemyFsmState,
                SceneId = e.SceneId,
                EntityId = e.EntityId,
                TextA = fsmKey,
                TextB = $"{stepSeq}#{stateName}",
            });
        }

        public bool OnBeforeTakeDamage(HealthManager hm, ref HitInstance hit, out EnemyTakeDamageState state)
        {
            state = default;
            if (!_runtime.Session.IsActive || hm == null) return true;

            var e = EnsureTracked(hm);
            if (e == null) return true;
            if (e.SuppressLocalBroadcast || e.ApplyingRemoteDamage) return true;

            uint sceneId = e.SceneId != 0 ? e.SceneId : _runtime.Session.CurrentSceneId;

            if (!_runtime.Session.IsSceneOwner(sceneId))
            {
                HealthManager? forwarded = GameInterop.HmSendDamageTo != null ? GameInterop.HmSendDamageTo(hm) : null;
                int realHp = hm.hp;
                int realForwardedHp = forwarded != null ? forwarded.hp : 0;
                state = new EnemyTakeDamageState
                {
                    ForwardToOwner = true,
                    SceneId = sceneId,
                    EntityId = e.EntityId,
                    SavedHp = realHp,
                    SendDamageTo = forwarded,
                    SavedForwardedHp = realForwardedHp,
                    OriginalHit = hit,
                };

                hm.hp = realHp + NonLethalMeasureHeadroom;
                if (forwarded != null && forwarded != hm)
                    forwarded.hp = realForwardedHp + NonLethalMeasureHeadroom;

                hit.NonLethal = true;
                return true;
            }

            ApplyDamageScaling(e, ref hit);
            return true;
        }

        public void OnAfterTakeDamage(HealthManager hm, in EnemyTakeDamageState state)
        {
            if (!_runtime.Session.IsActive || hm == null) return;

            if (state.ForwardToOwner)
            {
                int dealt = (state.SavedHp + NonLethalMeasureHeadroom) - hm.hp;
                hm.hp = state.SavedHp;

                if (state.SendDamageTo != null && state.SendDamageTo != hm)
                {
                    int fwdDealt = (state.SavedForwardedHp + NonLethalMeasureHeadroom) - state.SendDamageTo.hp;
                    state.SendDamageTo.hp = state.SavedForwardedHp;
                    if (dealt <= 0 && fwdDealt > 0)
                        dealt = fwdDealt;
                }

                float rawMult = state.OriginalHit.Multiplier <= 0f ? 1f : state.OriginalHit.Multiplier;
                int rawHitDamage = Mathf.RoundToInt(state.OriginalHit.DamageDealt * rawMult);
                if (dealt > 0 && rawHitDamage > dealt && state.SavedHp <= rawHitDamage)
                    dealt = rawHitDamage;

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

        public bool OnBeforeApplyExtraDamage(HealthManager hm, ref int damageAmount, out (bool Forward, uint SceneId, uint EntityId, int SavedHp, int RawAmount) state)
        {
            state = default;
            if (!_runtime.Session.IsActive || hm == null || damageAmount <= 0) return true;

            var e = EnsureTracked(hm);
            if (e == null || e.SuppressLocalBroadcast || e.ApplyingRemoteDamage) return true;

            uint sceneId = e.SceneId != 0 ? e.SceneId : _runtime.Session.CurrentSceneId;
            if (!_runtime.Session.IsSceneOwner(sceneId))
            {
                state = (true, sceneId, e.EntityId, hm.hp, damageAmount);
                return false; // Forward DoT tick to SceneOwner without killing or desyncing local HP
            }

            damageAmount = ScaleScalarDamage(e, damageAmount);
            return true;
        }

        public void OnAfterApplyExtraDamage(HealthManager hm, in (bool Forward, uint SceneId, uint EntityId, int SavedHp, int RawAmount) state)
        {
            if (!_runtime.Session.IsActive || hm == null) return;
            if (state.Forward)
            {
                hm.hp = state.SavedHp;
                if (state.RawAmount > 0)
                {
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalEnemyDamage,
                        Damage = new EnemyDamageInfo
                        {
                            SceneId = state.SceneId,
                            EntityId = state.EntityId,
                            DamageDealt = state.RawAmount,
                            Multiplier = 1f,
                            AttackType = (byte)AttackTypes.Generic,
                            Direction = 0f,
                            MagnitudeMultiplier = 0f,
                            SpecialType = 0,
                        },
                    });
                }
                return;
            }

            OnOwnerHealthChanged(hm);
        }

        public void ScaleStunDamageIfNeeded(HealthManager hm, ref float stunDamage)
        {
            if (!_runtime.Session.IsActive || hm == null || stunDamage <= 0f) return;
            var e = FindByHealthManager(hm);
            if (e == null) return;

            float divisor = GetCoopDivisor(e);
            if (divisor > 1.01f)
                stunDamage /= divisor;
        }

        public void OnOwnerHealthChanged(HealthManager hm)
        {
            if (!_runtime.Session.IsActive || hm == null) return;
            var e = FindByHealthManager(hm);
            if (e == null || e.SuppressLocalBroadcast || !_runtime.Session.IsSceneOwner(e.SceneId)) return;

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
            var e = EnsureTracked(hm);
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

                if (!hm.ignorePersistence)
                {
                    var pbi = hm.GetComponent<PersistentBoolItem>();
                    if (pbi != null && !SceneMembership.IsPersonalOrExcludedItem(pbi))
                    {
                        try { pbi.SaveState(); } catch { }
                    }
                }
            }
            if (e.IsBoss)
                ReleasePendingBossGatesIfNoLiveBoss();
        }

        public void OnLocalBattleWave(BattleScene battle, int waveIndex, bool completed)
        {
            if (!_runtime.Session.IsActive || battle == null || IsApplyingRemoteBattleStart) return;

            if (completed && _runtime.Session.IsCurrentSceneOwner())
                ReleaseArenaGatesAndCamLocks(battle);

            bool isOwner = _runtime.Session.IsCurrentSceneOwner();
            // Allow Non-Owner walking into an unstarted arena trigger (`waveIndex == 0 && !completed`)
            // to notify SceneOwner so SceneOwner starts the battle authoritatively!
            if (!isOwner && (completed || waveIndex > 0))
                return;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalBattleWave,
                SceneId = _runtime.Session.CurrentSceneId,
                TextA = battle.gameObject.name,
                IntA = waveIndex,
                BoolA = completed,
            });
        }

        public bool ShouldDeferArenaLockIn(BattleScene arena)
        {
            if (_bypassGateInterceptDepth > 0 || arena == null)
                return false;

            if (GameInterop.BattleCompleted != null && GameInterop.BattleCompleted(arena))
                return false;

            if (IsLocalHeroInsideArena(arena))
            {
                _pendingLockInArenas.Remove(arena);
                _lockedInArenas.Add(arena);
                return false;
            }

            if (!_pendingLockInArenas.Contains(arena))
                _pendingLockInArenas.Add(arena);
            return true;
        }

        public bool ShouldDeferArenaGateClose(Gate gate)
        {
            if (_bypassGateInterceptDepth > 0 || gate == null)
                return false;

            BattleScene? arena = _currentRemoteStartingArena;
            if (arena == null)
                arena = gate.GetComponentInParent<BattleScene>(true);
            if (arena == null && _pendingLockInArenas.Count == 1)
                arena = _pendingLockInArenas[0];
            if (arena == null)
                return false;

            if (_lockedInArenas.Contains(arena) || IsLocalHeroInsideArena(arena))
                return false;

            _heldArenaGates.Add((arena, gate));
            return true;
        }

        public bool OnBeforeBgGateEvent(Fsm fsm, string eventName)
        {
            bool isClose = string.Equals(eventName, "BG CLOSE", StringComparison.Ordinal) ||
                           string.Equals(eventName, "BG QUICK CLOSE", StringComparison.Ordinal);
            bool isOpen = !isClose && (
                          string.Equals(eventName, "BG OPEN", StringComparison.Ordinal) ||
                          string.Equals(eventName, "BG QUICK OPEN", StringComparison.Ordinal) ||
                          string.Equals(eventName, "BG DESTROY", StringComparison.Ordinal));
            if (!isClose && !isOpen)
                return true;

            PlayMakerFSM? gateFsm = fsm.FsmComponent;
            if (gateFsm == null || gateFsm.gameObject == null)
                return true;

            // Leave BattleScene-managed gates to ArenaAsymmetricLockInPatch (`BattleScene.LockInBattle`).
            if (gateFsm.GetComponentInParent<BattleScene>(true) != null || IsManagedByAnyArena(gateFsm))
                return true;

            if (!IsPlayMakerBgGate(fsm))
                return true;

            string gateKey = BuildGateFsmKey(gateFsm);
            _bgGateByPath[gateKey] = gateFsm;

            if (isOpen)
            {
                _pendingBgGates.Remove(gateFsm);
                _closedBgGates.Remove(gateFsm);
                if (_bypassGateInterceptDepth == 0 && _runtime.Session.IsCurrentSceneOwner())
                {
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalBattleWave,
                        SceneId = _runtime.Session.CurrentSceneId,
                        TextA = BgGateWavePrefix + gateKey,
                        IntA = 0,
                        BoolA = true,
                    });
                }
                return true;
            }

            // Close event ("BG CLOSE" / "BG QUICK CLOSE")
            if (_bypassGateInterceptDepth > 0)
            {
                _closedBgGates.Add(gateFsm);
                return true;
            }

            if (_runtime.Session.IsCurrentSceneOwner())
            {
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalBattleWave,
                    SceneId = _runtime.Session.CurrentSceneId,
                    TextA = BgGateWavePrefix + gateKey,
                    IntA = 0,
                    BoolA = false,
                });
            }

            // When playing solo in the current room with no remote trigger, keep 100% vanilla gate behavior.
            bool multiInRoom = _runtime.Session.CountPlayersInScene(_runtime.Session.CurrentSceneId) > 1;
            if (!multiInRoom && !IsApplyingRemoteFsmState && !IsApplyingRemoteBattleStart && _runtime.Session.RemotePeers.Count == 0)
            {
                _closedBgGates.Add(gateFsm);
                return true;
            }

            Vector2 anchor = ResolveBossInteriorAnchor(gateFsm);
            if (!IsApplyingRemoteFsmState && IsLocalHeroInsideBgGate(gateFsm, anchor))
            {
                _closedBgGates.Add(gateFsm);
                return true;
            }

            // Local Hornet is still outside (or right inside the doorway frame) — hold gate open until they step in!
            _pendingBgGates[gateFsm] = (eventName, anchor);
            return false;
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

            if (e.Rb != null && e.Rb.bodyType == RigidbodyType2D.Dynamic)
            {
                e.Rb.linearVelocity = Vector2.zero;
            }
        }

        public void HandleRemoteFsmState(uint sceneId, uint entityId, string fsmKey, string encodedState)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || _runtime.Session.IsSceneOwner(sceneId)) return;
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;

            string stateName = encodedState;
            uint seq = 0;
            int hashIdx = encodedState.IndexOf('#');
            if (hashIdx > 0 && uint.TryParse(encodedState.Substring(0, hashIdx), out uint parsedSeq))
            {
                seq = parsedSeq;
                stateName = encodedState.Substring(hashIdx + 1);
            }

            if (seq != 0 && e.LastAppliedFsmSeq.TryGetValue(fsmKey, out uint prevSeq))
            {
                if ( unchecked((int)(seq - prevSeq)) <= 0 )
                    return; // Reject stale / out-of-order FSM state packet
            }

            PlayMakerFSM? targetFsm = null;
            if (!e.FsmsByKey.TryGetValue(fsmKey, out targetFsm) || targetFsm == null)
            {
                // Fallback match by plain FsmName for backward compatibility
                for (int i = 0; i < e.Fsms.Length; i++)
                {
                    var candidate = e.Fsms[i];
                    if (candidate != null && string.Equals(candidate.FsmName, fsmKey, StringComparison.Ordinal))
                    {
                        targetFsm = candidate;
                        break;
                    }
                }
            }

            if (targetFsm == null || targetFsm.Fsm == null) return;
            if (seq != 0)
                e.LastAppliedFsmSeq[fsmKey] = seq;
            if (targetFsm.ActiveStateName == stateName) return;

            e.SuppressLocalBroadcast = true;
            _applyingRemoteFsmDepth++;
            try
            {
                FsmState? targetState = targetFsm.Fsm.GetState(stateName);
                if (targetState != null)
                    targetFsm.Fsm.SwitchState(targetState);
            }
            catch { }
            finally
            {
                _applyingRemoteFsmDepth--;
                e.SuppressLocalBroadcast = false;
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

            GameObject sourceObj = e.Hm.gameObject;
            if (fromPlayerId != 0 &&
                _runtime.Session.RemotePeers.TryGetValue(fromPlayerId, out var attacker) &&
                attacker.Avatar != null)
            {
                sourceObj = attacker.Avatar.gameObject;
            }

            // Non-Owner ONLY forwards hits that already passed shield/invulnerability checks and reduced HP
            // inside `HealthManager.TakeDamage` on the attacker's client, so never let SceneOwner's local
            // facing/cooldown swallow an accepted teammate strike!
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

            if (GameInterop.HmEvasionByHitRemaining != null)
                GameInterop.HmEvasionByHitRemaining(e.Hm) = -1f;

            int hpBefore = e.Hm.hp;
            e.ApplyingRemoteDamage = true;
            _applyingRemoteDamageDepth++;
            try
            {
                e.Hm.Hit(hit);
                if (e.Hm != null && !e.Hm.isDead && e.Hm.hp >= hpBefore && hit.DamageDealt > 0)
                {
                    e.Hm.ApplyExtraDamage(hit.DamageDealt);
                }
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
            EnsureSceneScanned();
            if (!_byId.TryGetValue(entityId, out var e) || e.Dead || e.Hm == null) return;

            int prevHp = e.Hm.hp;
            e.Hm.hp = hp;
            if (hp <= 0)
            {
                ApplyRemoteDeath(entityId);
            }
            else if (hp < prevHp && e.Flash != null)
            {
                try { e.Flash.flashFocusHeal(); } catch { }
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

            string activeScene = SceneManager.GetActiveScene().name;
            var battles = UnityEngine.Object.FindObjectsByType<BattleScene>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < battles.Length; i++)
            {
                var b = battles[i];
                if (b == null || !SceneMembership.BelongsToActiveRoom(b.gameObject.scene, activeScene))
                    continue;
                _battleScenesByName[b.gameObject.name] = b;
            }
            return _battleScenesByName.TryGetValue(battleObjName, out cached) ? cached : null;
        }

        public void HandleRemoteBattleWave(uint sceneId, string battleObjName, int waveIndex, bool completed)
        {
            if (sceneId != _runtime.Session.CurrentSceneId || string.IsNullOrEmpty(battleObjName)) return;

            if (battleObjName.StartsWith(BgGateWavePrefix, StringComparison.Ordinal))
            {
                HandleRemoteBgGateState(battleObjName.Substring(BgGateWavePrefix.Length), isOpen: completed);
                return;
            }

            bool isOwner = _runtime.Session.IsSceneOwner(sceneId);
            // SceneOwner only accepts remote wave=0 start requests when a Guest stepped into the arena first
            if (isOwner && (completed || waveIndex > 0))
                return;

            var battle = FindBattleSceneByName(battleObjName);
            if (battle == null) return;

            // Wait for BattleScene's post-load wave-deactivation countdown (`loopsUntilDeactivate`)
            if (!completed && GameInterop.BattleLoopsUntilDeactivate != null && GameInterop.BattleLoopsUntilDeactivate(battle) > 0)
            {
                _pendingBattleWaves.Add(new PendingBattleWaveUpdate
                {
                    SceneId = sceneId,
                    BattleName = battleObjName,
                    WaveIndex = waveIndex,
                    Completed = completed,
                });
                return;
            }

            ApplyBattleWaveImmediate(battle, waveIndex, completed, isOwner);
        }

        private void ApplyBattleWaveImmediate(BattleScene battle, int waveIndex, bool completed, bool isOwner)
        {
            try
            {
                if (completed)
                {
                    bool alreadyDone = GameInterop.BattleCompleted != null && GameInterop.BattleCompleted(battle);
                    if (!alreadyDone)
                    {
                        _applyingRemoteBattleStartDepth++;
                        try
                        {
                            if (battle.gameObject.activeInHierarchy && GameInterop.BattleEndBattle != null)
                            {
                                IEnumerator? endRoutine = GameInterop.BattleEndBattle(battle, false);
                                if (endRoutine != null)
                                {
                                    battle.StartCoroutine(endRoutine);
                                    return;
                                }
                            }

                            if (GameInterop.BattleCompleted != null)
                                GameInterop.BattleCompleted(battle) = true;
                            GameInterop.BattleCompletedCall?.Invoke(battle);
                        }
                        finally
                        {
                            _applyingRemoteBattleStartDepth--;
                        }
                    }

                    // Ensure arena gates open and camera locks release so Non-Owner is never softlocked!
                    ReleaseArenaGatesAndCamLocks(battle);
                    return;
                }

                bool started = GameInterop.BattleStarted != null && GameInterop.BattleStarted(battle);
                if (!started)
                {
                    if (isOwner)
                    {
                        battle.StartBattle();
                    }
                    else
                    {
                        _applyingRemoteBattleStartDepth++;
                        _currentRemoteStartingArena = battle;
                        try
                        {
                            battle.StartBattle();
                        }
                        finally
                        {
                            _currentRemoteStartingArena = null;
                            _applyingRemoteBattleStartDepth--;
                        }
                    }
                }

                if (!isOwner && waveIndex > battle.currentWave && battle.gameObject.activeInHierarchy && GameInterop.BattleStartWave != null)
                {
                    _applyingRemoteBattleStartDepth++;
                    try
                    {
                        IEnumerator? waveRoutine = GameInterop.BattleStartWave(battle, waveIndex);
                        if (waveRoutine != null)
                            battle.StartCoroutine(waveRoutine);
                    }
                    finally
                    {
                        _applyingRemoteBattleStartDepth--;
                    }
                }
            }
            catch (Exception ex)
            {
                _runtime.Log.LogDebug($"ApplyBattleWaveImmediate('{battle.name}') error: {ex.Message}");
            }
        }

        private void ReleaseArenaGatesAndCamLocks(BattleScene battle)
        {
            _pendingLockInArenas.Remove(battle);
            _lockedInArenas.Remove(battle);

            _bypassGateInterceptDepth++;
            try
            {
                if (GameInterop.BattleGates != null)
                {
                    var gates = GameInterop.BattleGates(battle);
                    if (gates != null)
                    {
                        for (int i = 0; i < gates.Length; i++)
                        {
                            if (gates[i] != null)
                            {
                                try { gates[i].SendEvent("BG OPEN"); } catch { }
                            }
                        }
                    }
                }
            }
            finally
            {
                _bypassGateInterceptDepth--;
            }

            if (GameInterop.BattleCamLocks != null)
            {
                var locks = GameInterop.BattleCamLocks(battle);
                if (locks != null)
                {
                    for (int i = 0; i < locks.Length; i++)
                    {
                        if (locks[i] != null)
                            locks[i].SetActive(false);
                    }
                }
            }

            for (int i = _heldArenaGates.Count - 1; i >= 0; i--)
            {
                if (_heldArenaGates[i].Arena == battle)
                    _heldArenaGates.RemoveAt(i);
            }
        }

        private void FlushPendingBattleWaves(uint curSceneId)
        {
            if (_pendingBattleWaves.Count == 0) return;
            for (int i = _pendingBattleWaves.Count - 1; i >= 0; i--)
            {
                var p = _pendingBattleWaves[i];
                if (p.SceneId != curSceneId)
                {
                    _pendingBattleWaves.RemoveAt(i);
                    continue;
                }

                var battle = FindBattleSceneByName(p.BattleName);
                if (battle == null)
                {
                    _pendingBattleWaves.RemoveAt(i);
                    continue;
                }

                if (!p.Completed && GameInterop.BattleLoopsUntilDeactivate != null && GameInterop.BattleLoopsUntilDeactivate(battle) > 0)
                    continue;

                _pendingBattleWaves.RemoveAt(i);
                ApplyBattleWaveImmediate(battle, p.WaveIndex, p.Completed, _runtime.Session.IsSceneOwner(curSceneId));
            }
        }

        private void CheckHeldArenaGates()
        {
            for (int i = _pendingLockInArenas.Count - 1; i >= 0; i--)
            {
                var arena = _pendingLockInArenas[i];
                if (arena == null || (GameInterop.BattleCompleted != null && GameInterop.BattleCompleted(arena)))
                {
                    _pendingLockInArenas.RemoveAt(i);
                    continue;
                }

                if (IsLocalHeroInsideArena(arena))
                {
                    _pendingLockInArenas.RemoveAt(i);
                    _lockedInArenas.Add(arena);
                    _bypassGateInterceptDepth++;
                    try
                    {
                        GameInterop.BattleLockIn?.Invoke(arena);
                    }
                    catch { }
                    finally
                    {
                        _bypassGateInterceptDepth--;
                    }
                }
            }

            if (_heldArenaGates.Count == 0) return;
            for (int i = _heldArenaGates.Count - 1; i >= 0; i--)
            {
                var (arena, gate) = _heldArenaGates[i];
                if (arena == null || gate == null || (GameInterop.BattleCompleted != null && GameInterop.BattleCompleted(arena)))
                {
                    _heldArenaGates.RemoveAt(i);
                    continue;
                }

                if (_lockedInArenas.Contains(arena) || IsLocalHeroInsideArena(arena))
                {
                    _heldArenaGates.RemoveAt(i);
                    _bypassGateInterceptDepth++;
                    try { gate.ForceClose(); }
                    catch { }
                    finally { _bypassGateInterceptDepth--; }
                }
            }
        }

        private bool IsLocalHeroInsideArena(BattleScene arena)
        {
            var hero = _runtime.PlayerSync.LocalHero;
            if (hero == null || arena == null) return false;
            Vector2 heroPos = hero.transform.position;

            if (GameInterop.BattleBoxCollider != null)
            {
                var box = GameInterop.BattleBoxCollider(arena);
                if (box != null && ColliderContainsPoint(box, heroPos))
                    return true;
            }

            if (GameInterop.BattlePolygonCollider != null)
            {
                var poly = GameInterop.BattlePolygonCollider(arena);
                if (poly != null && ColliderContainsPoint(poly, heroPos))
                    return true;
            }

            var cols = arena.GetComponents<Collider2D>();
            for (int i = 0; i < cols.Length; i++)
            {
                if (cols[i] != null && ColliderContainsPoint(cols[i], heroPos))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Evaluates 2D point containment even after `BattleScene.StartBattle()` sets `collider.enabled = false`
        /// (where Unity's `Collider2D.OverlapPoint` unconditionally returns `false`!).
        /// </summary>
        private static bool ColliderContainsPoint(Collider2D col, Vector2 worldPt)
        {
            if (col.enabled && col.gameObject.activeInHierarchy)
                return col.OverlapPoint(worldPt);

            Vector2 local = (Vector2)col.transform.InverseTransformPoint(worldPt) - col.offset;
            switch (col)
            {
                case BoxCollider2D box:
                    return Mathf.Abs(local.x) <= box.size.x * 0.5f && Mathf.Abs(local.y) <= box.size.y * 0.5f;
                case CircleCollider2D circle:
                    return local.sqrMagnitude <= circle.radius * circle.radius;
                case CapsuleCollider2D cap:
                    return Mathf.Abs(local.x) <= cap.size.x * 0.5f && Mathf.Abs(local.y) <= cap.size.y * 0.5f;
                case PolygonCollider2D poly:
                    for (int p = 0; p < poly.pathCount; p++)
                    {
                        if (PointInPolygon(poly.GetPath(p), local))
                            return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        private static bool PointInPolygon(Vector2[] pts, Vector2 pt)
        {
            bool inside = false;
            for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
            {
                if ((pts[i].y > pt.y) != (pts[j].y > pt.y) &&
                    pt.x < (pts[j].x - pts[i].x) * (pt.y - pts[i].y) / (pts[j].y - pts[i].y) + pts[i].x)
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        private bool IsManagedByAnyArena(PlayMakerFSM gateFsm)
        {
            if (GameInterop.BattleGates == null) return false;
            foreach (var kv in _battleScenesByName)
            {
                var arena = kv.Value;
                if (arena == null) continue;
                var gates = GameInterop.BattleGates(arena);
                if (gates == null) continue;
                for (int i = 0; i < gates.Length; i++)
                {
                    if (gates[i] == gateFsm)
                        return true;
                }
            }
            return false;
        }

        private static bool IsPlayMakerBgGate(Fsm fsm)
        {
            if (BgGateInfoTable.TryGetValue(fsm, out BgGateInfo? cached))
                return cached.IsBgGate;

            var states = fsm.States;
            // Do not read uninitialized FSM templates
            if (states != null && states.Length > 0 && !states[0].IsInitialized)
                return false;

            bool hasClose = false;
            bool hasOpen = false;
            var globals = fsm.GlobalTransitions;
            if (globals != null)
            {
                for (int i = 0; i < globals.Length; i++)
                {
                    string? ev = globals[i]?.EventName;
                    if (ev == "BG CLOSE" || ev == "BG QUICK CLOSE") hasClose = true;
                    else if (ev == "BG OPEN" || ev == "BG QUICK OPEN" || ev == "BG DESTROY") hasOpen = true;
                }
            }
            if (states != null && (!hasClose || !hasOpen))
            {
                for (int s = 0; s < states.Length && (!hasClose || !hasOpen); s++)
                {
                    var trans = states[s]?.Transitions;
                    if (trans == null) continue;
                    for (int t = 0; t < trans.Length; t++)
                    {
                        string? ev = trans[t]?.EventName;
                        if (ev == "BG CLOSE" || ev == "BG QUICK CLOSE") hasClose = true;
                        else if (ev == "BG OPEN" || ev == "BG QUICK OPEN" || ev == "BG DESTROY") hasOpen = true;
                    }
                }
            }

            var info = new BgGateInfo { IsBgGate = hasClose && hasOpen };
            BgGateInfoTable.Add(fsm, info);
            return info.IsBgGate;
        }

        private static string BuildGateFsmKey(PlayMakerFSM gateFsm)
        {
            string path = BuildHierarchyPath(gateFsm.transform);
            string fsmName = gateFsm.FsmName ?? string.Empty;
            return string.IsNullOrEmpty(fsmName) ? path : $"{path}::{fsmName}";
        }

        private PlayMakerFSM? FindBgGateByKey(string gateKey)
        {
            if (_bgGateByPath.TryGetValue(gateKey, out var cached) && cached != null)
                return cached;

            string activeScene = SceneManager.GetActiveScene().name;
            var allFsms = UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < allFsms.Length; i++)
            {
                var pfsm = allFsms[i];
                if (pfsm == null || pfsm.Fsm == null || !SceneMembership.BelongsToActiveRoom(pfsm.gameObject.scene, activeScene))
                    continue;
                if (!IsPlayMakerBgGate(pfsm.Fsm))
                    continue;
                string k = BuildGateFsmKey(pfsm);
                _bgGateByPath[k] = pfsm;
            }

            return _bgGateByPath.TryGetValue(gateKey, out cached) ? cached : null;
        }

        private void HandleRemoteBgGateState(string gateKey, bool isOpen)
        {
            if (_runtime.Session.IsCurrentSceneOwner()) return;
            PlayMakerFSM? gateFsm = FindBgGateByKey(gateKey);
            if (gateFsm == null) return;

            if (isOpen)
            {
                bool wasClosedOrPending = _pendingBgGates.Remove(gateFsm) | _closedBgGates.Remove(gateFsm);
                if (wasClosedOrPending)
                {
                    _bypassGateInterceptDepth++;
                    try { gateFsm.SendEvent("BG OPEN"); }
                    catch { }
                    finally { _bypassGateInterceptDepth--; }
                }
                return;
            }

            if (_closedBgGates.Contains(gateFsm) || _pendingBgGates.ContainsKey(gateFsm))
                return;

            Vector2 anchor = ResolveBossInteriorAnchor(gateFsm);
            _pendingBgGates[gateFsm] = ("BG CLOSE", anchor);
            CheckPendingBgGates();
        }

        private Vector2 ResolveBossInteriorAnchor(PlayMakerFSM gateFsm)
        {
            Vector2 gatePos = GetGateCenter(gateFsm, out _);

            // 1. Prefer live Boss position in the active room
            TrackedEnemy? bestBoss = null;
            float bestBossSq = float.MaxValue;
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || !e.IsBoss || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;
                float sq = ((Vector2)e.Hm.transform.position - gatePos).sqrMagnitude;
                if (sq > 0.25f && sq < bestBossSq)
                {
                    bestBossSq = sq;
                    bestBoss = e;
                }
            }
            if (bestBoss != null)
                return bestBoss.Hm.transform.position;

            // 2. Fallback: same-scene remote teammate avatar who triggered the encounter inside the room
            uint myScene = _runtime.Session.CurrentSceneId;
            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var p = kv.Value;
                if (p.SceneId == myScene && p.Avatar != null && p.Avatar.IsVisible)
                {
                    Vector2 peerPos = p.Avatar.transform.position;
                    if ((peerPos - gatePos).sqrMagnitude > 0.5f)
                        return peerPos;
                }
            }

            // 3. Fallback: nearest live enemy in the room
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (e.Dead || e.Hm == null || !e.Hm.gameObject.activeInHierarchy) continue;
                Vector2 ep = e.Hm.transform.position;
                if ((ep - gatePos).sqrMagnitude > 0.5f)
                    return ep;
            }

            return gatePos + Vector2.right * 4f;
        }

        private static Vector2 GetGateCenter(PlayMakerFSM gateFsm, out bool isHorizontalHatch)
        {
            isHorizontalHatch = false;
            var col = gateFsm.GetComponent<Collider2D>() ?? gateFsm.GetComponentInChildren<Collider2D>(true);
            if (col != null && col.bounds.size.sqrMagnitude > 0.01f)
            {
                Vector3 sz = col.bounds.size;
                isHorizontalHatch = sz.x > sz.y * 1.4f;
                return col.bounds.center;
            }
            return gateFsm.transform.position;
        }

        private bool IsLocalHeroInsideBgGate(PlayMakerFSM gateFsm, Vector2 interiorAnchor, float minInwardClearance = 1.6f)
        {
            var hero = _runtime.PlayerSync.LocalHero;
            if (hero == null || gateFsm == null) return false;

            Vector2 heroPos = hero.transform.position;
            Vector2 gatePos = GetGateCenter(gateFsm, out bool isHorizontalHatch);
            if (isHorizontalHatch)
            {
                float ny = interiorAnchor.y >= gatePos.y ? 1f : -1f;
                float inward = (heroPos.y - gatePos.y) * ny;
                float ortho = Mathf.Abs(heroPos.x - gatePos.x);
                return inward >= minInwardClearance && ortho <= 24f;
            }
            else
            {
                float nx = interiorAnchor.x >= gatePos.x ? 1f : -1f;
                float inward = (heroPos.x - gatePos.x) * nx;
                float ortho = Mathf.Abs(heroPos.y - gatePos.y);
                return inward >= minInwardClearance && ortho <= 18f;
            }
        }

        private void CheckPendingBgGates()
        {
            if (_pendingBgGates.Count == 0 || _runtime.PlayerSync.LocalHero == null)
                return;

            _pendingBgGateSnapshot.Clear();
            foreach (var kv in _pendingBgGates)
                _pendingBgGateSnapshot.Add(kv.Key);

            // Clean destroyed gates and refresh anchors against live Boss position
            bool allSatisfied = true;
            int validCount = 0;
            for (int i = 0; i < _pendingBgGateSnapshot.Count; i++)
            {
                var gateFsm = _pendingBgGateSnapshot[i];
                if (gateFsm == null || gateFsm.gameObject == null)
                {
                    _pendingBgGates.Remove(gateFsm!);
                    continue;
                }

                validCount++;
                var entry = _pendingBgGates[gateFsm];
                Vector2 refreshedAnchor = ResolveBossInteriorAnchor(gateFsm);
                if ((refreshedAnchor - (Vector2)gateFsm.transform.position).sqrMagnitude > 0.5f)
                {
                    entry = (entry.CloseEvent, refreshedAnchor);
                    _pendingBgGates[gateFsm] = entry;
                }

                if (!IsLocalHeroInsideBgGate(gateFsm, entry.Anchor, minInwardClearance: 1.8f))
                    allSatisfied = false;
            }

            if (validCount == 0 || !allSatisfied)
                return;

            // Local Hornet has stepped past the doorway into the Boss arena — lock all room gates behind them!
            for (int i = 0; i < _pendingBgGateSnapshot.Count; i++)
            {
                var gateFsm = _pendingBgGateSnapshot[i];
                if (gateFsm == null || !_pendingBgGates.TryGetValue(gateFsm, out var entry))
                    continue;

                _pendingBgGates.Remove(gateFsm);
                _closedBgGates.Add(gateFsm);
                _bypassGateInterceptDepth++;
                try
                {
                    gateFsm.SendEvent(entry.CloseEvent);
                }
                catch { }
                finally
                {
                    _bypassGateInterceptDepth--;
                }
            }
        }

        private void ReleasePendingBossGatesIfNoLiveBoss()
        {
            for (int i = 0; i < _list.Count; i++)
            {
                var e = _list[i];
                if (!e.Dead && e.IsBoss && e.Hm != null && e.Hm.hp > 0)
                    return;
            }

            _pendingBgGates.Clear();
            if (_closedBgGates.Count > 0)
            {
                _pendingBgGateSnapshot.Clear();
                foreach (var g in _closedBgGates)
                    _pendingBgGateSnapshot.Add(g);
                _closedBgGates.Clear();

                _bypassGateInterceptDepth++;
                try
                {
                    for (int i = 0; i < _pendingBgGateSnapshot.Count; i++)
                    {
                        var g = _pendingBgGateSnapshot[i];
                        if (g != null && g.gameObject != null)
                        {
                            try { g.SendEvent("BG OPEN"); } catch { }
                        }
                    }
                }
                finally
                {
                    _bypassGateInterceptDepth--;
                }
            }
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
                    e.Hm.Die(0f, AttackTypes.Generic, NailElements.None, null, false, 1f, true, false);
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

            if (e.IsBoss)
                ReleasePendingBossGatesIfNoLiveBoss();
        }

        private float GetCoopDivisor(TrackedEnemy e)
        {
            int players = _runtime.Session.CountPlayersInScene(e.SceneId);
            if (players <= 1) return 1f;

            float multPerExtra = e.IsBoss
                ? Mathf.Max(0f, _runtime.EffectiveBossHpMultiplier)
                : Mathf.Max(0f, _runtime.EffectiveEnemyHpMultiplier);
            return 1f + multPerExtra * (players - 1);
        }

        private int ScaleScalarDamage(TrackedEnemy e, int rawDamage)
        {
            if (rawDamage <= 0) return rawDamage;
            // Exempt full-HP one-shot kills on non-boss enemies (required by specific wishes/puzzles)
            if (!e.IsBoss && e.InitHp > 0 && e.Hm.hp >= e.InitHp && rawDamage >= e.Hm.hp)
                return rawDamage;

            float divisor = GetCoopDivisor(e);
            if (divisor <= 1.01f) return rawDamage;

            float scaled = rawDamage / divisor + e.FractionalDamageCarry;
            int finalInt = Mathf.FloorToInt(scaled);
            if (finalInt < 1)
                finalInt = 1;
            e.FractionalDamageCarry = Mathf.Clamp(scaled - finalInt, -0.5f, 0.5f);
            return finalInt;
        }

        private void ApplyDamageScaling(TrackedEnemy e, ref HitInstance hit)
        {
            float mult = hit.Multiplier <= 0f ? 1f : hit.Multiplier;
            float raw = hit.DamageDealt * mult;
            if (raw <= 0f) return;

            if (!e.IsBoss && e.InitHp > 0 && e.Hm.hp >= e.InitHp && raw >= e.Hm.hp)
                return;

            float divisor = GetCoopDivisor(e);
            if (divisor <= 1.01f) return;

            float scaled = raw / divisor + e.FractionalDamageCarry;
            int finalInt = Mathf.FloorToInt(scaled);
            if (finalInt < 1)
                finalInt = 1;
            e.FractionalDamageCarry = Mathf.Clamp(scaled - finalInt, -0.5f, 0.5f);
            hit.DamageDealt = finalInt;
            hit.Multiplier = 1f;
        }

        private void EvaluateTargets(uint sceneId, float now)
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
                float currentTargetSq = float.MaxValue;
                bool currentTargetValid = false;

                if (e.TargetPlayerId == localId && hero != null)
                {
                    currentTargetValid = true;
                    currentTargetSq = bestSq;
                }

                foreach (var kv in _runtime.Session.RemotePeers)
                {
                    var peer = kv.Value;
                    if (peer.SceneId != sceneId || peer.Avatar == null || !peer.Avatar.IsVisible) continue;
                    float sq = (ePos - peer.Avatar.transform.position).sqrMagnitude;
                    if (peer.PlayerId == e.TargetPlayerId)
                    {
                        currentTargetValid = true;
                        currentTargetSq = sq;
                    }
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        bestId = peer.PlayerId;
                    }
                }

                // Target hold hysteresis: keep current target during hold window unless invalid or another player is significantly closer
                if (currentTargetValid && bestId != e.TargetPlayerId && now < e.TargetHoldUntil)
                {
                    if (bestSq > currentTargetSq * TargetSwitchDistanceAdvantage)
                        continue;
                }

                if (bestId != 0 && bestId != e.TargetPlayerId)
                {
                    e.TargetPlayerId = bestId;
                    e.TargetHoldUntil = now + TargetHoldDurationSec;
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

        private TrackedEnemy? EnsureTracked(HealthManager hm)
        {
            var e = FindByHealthManager(hm);
            if (e == null)
            {
                RegisterEnemy(hm);
                e = FindByHealthManager(hm);
            }
            return e;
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

        public void RegisterEnemy(HealthManager hm)
        {
            if (hm == null || !_runtime.Session.IsActive) return;
            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId == 0) return;

            string activeRoomName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(activeRoomName)) return;
            if (hm.gameObject.scene.IsValid() && !SceneMembership.BelongsToActiveRoom(hm.gameObject.scene, activeRoomName))
                return;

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
            RegisterEnemyInternal(hm, activeRoomName, curSceneId, BossSceneController.IsBossScene, Mathf.Max(1, _runtime.EffectiveBossHpThreshold));
        }

        private void ScanCurrentSceneEnemies()
        {
            string activeRoomName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(activeRoomName)) return;
            uint sceneId = _runtime.Session.CurrentSceneId;

            var battles = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < battles.Length; i++)
            {
                var b = battles[i];
                if (b != null && SceneMembership.BelongsToActiveRoom(b.gameObject.scene, activeRoomName))
                    _battleScenesByName[b.gameObject.name] = b;
            }

            var hms = UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var candidates = new List<(HealthManager hm, EnemySpawnInfo info)>(hms.Length);

            for (int i = 0; i < hms.Length; i++)
            {
                var hm = hms[i];
                if (hm == null || _byHm.ContainsKey(hm)) continue;
                if (!SceneMembership.BelongsToActiveRoom(hm.gameObject.scene, activeRoomName))
                    continue;
                CaptureSpawnInfo(hm);
                if (SpawnInfoTable.TryGetValue(hm, out var info))
                    candidates.Add((hm, info));
            }

            SortEnemyCandidates(candidates);
            bool isBossScene = BossSceneController.IsBossScene;
            int bossHpThreshold = Mathf.Max(1, _runtime.EffectiveBossHpThreshold);

            for (int i = 0; i < candidates.Count; i++)
            {
                RegisterEnemyInternal(candidates[i].hm, activeRoomName, sceneId, isBossScene, bossHpThreshold);
            }
        }

        private static void SortEnemyCandidates(List<(HealthManager hm, EnemySpawnInfo info)> candidates)
        {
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
        }

        private void RegisterEnemyInternal(HealthManager hm, string roomSceneName, uint sceneId, bool isBossScene, int bossHpThreshold)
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

            string bucketKey = $"{keyKind}_{Mathf.RoundToInt(spawnPos.x * 4f)}_{Mathf.RoundToInt(spawnPos.y * 4f)}";
            _ordinalCounts.TryGetValue(bucketKey, out ushort ord);
            _ordinalCounts[bucketKey] = (ushort)(ord + 1);

            uint entityId = NativeEngine.ComputeEntityId(roomSceneName, keyKind, spawnPos.x, spawnPos.y, ord);
            while (_byId.ContainsKey(entityId))
            {
                ord++;
                entityId = NativeEngine.ComputeEntityId(roomSceneName, keyKind, spawnPos.x, spawnPos.y, ord);
            }

            var fsms = hm.GetComponentsInChildren<PlayMakerFSM>(true);
            var tracked = new TrackedEnemy
            {
                EntityId = entityId,
                SceneId = sceneId,
                Hm = hm,
                Rb = hm.GetComponent<Rigidbody2D>(),
                Flash = hm.GetComponent<SpriteFlash>() ?? hm.GetComponentInChildren<SpriteFlash>(true),
                Fsms = fsms,
                InitHp = hm.hp,
                IsBoss = isBossScene
                    || hm.hp >= bossHpThreshold
                    || hm.gameObject.name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0,
                TargetPlayerId = _runtime.Session.LocalPlayerId,
            };

            // Bind every child PlayMakerFSM (including multi-part boss hands that unparent later!)
            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null) continue;
                // Do not claim FSMs belonging to nested independent child HealthManagers
                var owningHm = fsm.GetComponentInParent<HealthManager>(true);
                if (owningHm != null && owningHm != hm)
                    continue;

                string fsmKey = BuildFsmKey(hm.transform, fsm);
                tracked.FsmsByKey[fsmKey] = fsm;
                _byGo[fsm.gameObject] = tracked;
                FsmOwnerTable.Remove(fsm);
                FsmOwnerTable.Add(fsm, new FsmOwnerBinding(tracked, fsmKey));
            }

            _byId[entityId] = tracked;
            _byHm[hm] = tracked;
            _byGo[hm.gameObject] = tracked;
            _list.Add(tracked);

            ApplyEnemyOwnershipState(tracked, _runtime.Session.IsSceneOwner(sceneId));

            if (_deadInScene.Contains(entityId))
                ApplyRemoteDeath(entityId);
        }

        private static string BuildFsmKey(Transform enemyRoot, PlayMakerFSM fsm)
        {
            string fsmName = fsm.FsmName ?? string.Empty;
            if (fsm.transform == enemyRoot)
                return fsmName;
            string rel = RemotePlayerAvatar.GetRelativePath(enemyRoot, fsm.transform);
            return string.IsNullOrEmpty(rel) ? fsmName : $"{rel}::{fsmName}";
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
    }
}
