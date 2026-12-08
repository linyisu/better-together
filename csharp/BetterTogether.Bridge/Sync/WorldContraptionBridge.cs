using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using GlobalEnums;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    public static class SceneObjectAction
    {
        public const byte Break = 0;
        public const byte Activate = 1;
        public const byte Open = 2;
        public const byte OpenNegative = 3;
        public const byte HitProgressBase = 100;
        public const byte HitProgressMaxCount = 60;
    }

    /// <summary>
    /// Real-time world contraption & breakable synchronization:
    /// - Pure PlayMakerFSM multi-hit vine doors, breakable walls, thread barriers & switches
    ///   (including prologue `Moss Vine Cluster` doors in `Tut_01` that carry no `Breakable` or `PersistentBoolItem`),
    ///   analyzed structurally from FSM states/actions with zero hardcoded object or state names.
    /// - C# contraption & breakable components (`Breakable`, `BreakableObject`, `BreakableInfectedVine`,
    ///   `BreakablePole`, `BreakablePoleSimple`, `SuspendedPlatformCut`, `Lever`, `Lever_tk2d`, `Gate`,
    ///   `PersistentActivator`, `PersistentPressurePlate`, `BellBench`).
    /// - Live in-scene refresh when `PersistentBoolItem`, `PersistentIntItem`, or `PlayerDataBool` updates arrive.
    /// </summary>
    public sealed class WorldContraptionBridge
    {
        private const string ActivatedVarName = "Activated";
        private const string FinishedEventName = "FINISHED";
        private const float TriggerCooldownSec = 0.08f;
        private const float PendingTriggerTtlSec = 3.0f;

        private sealed class PlayMakerContraptionInfo
        {
            public readonly PlayMakerFSM Fsm;
            public readonly FsmBool ActivatedVar;
            public readonly FsmInt? HitCountVar;
            public readonly HashSet<string> SetActivatedStates;
            public readonly Dictionary<int, string> HitStateByCount;
            public readonly Dictionary<string, int> HitCountByState;
            public readonly string? LiveBreakState;
            public readonly string? ReloadBrokenState;

            public PlayMakerContraptionInfo(
                PlayMakerFSM fsm,
                FsmBool activatedVar,
                FsmInt? hitCountVar,
                HashSet<string> setActivatedStates,
                Dictionary<int, string> hitStateByCount,
                Dictionary<string, int> hitCountByState,
                string? liveBreakState,
                string? reloadBrokenState)
            {
                Fsm = fsm;
                ActivatedVar = activatedVar;
                HitCountVar = hitCountVar;
                SetActivatedStates = setActivatedStates;
                HitStateByCount = hitStateByCount;
                HitCountByState = hitCountByState;
                LiveBreakState = liveBreakState;
                ReloadBrokenState = reloadBrokenState;
            }
        }

        private sealed class PmContraptionCacheBox
        {
            public readonly PlayMakerContraptionInfo? Info;
            public PmContraptionCacheBox(PlayMakerContraptionInfo? info) => Info = info;
        }

        private struct PendingRemoteTrigger
        {
            public uint SceneId;
            public string ObjectKey;
            public byte Action;
            public float ExpireAt;
        }

        private static readonly ConditionalWeakTable<PlayMakerFSM, PmContraptionCacheBox> PmContraptionCache =
            new ConditionalWeakTable<PlayMakerFSM, PmContraptionCacheBox>();

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<string, GameObject> _byExactKey = new Dictionary<string, GameObject>(256);
        private readonly Dictionary<string, GameObject> _byPath = new Dictionary<string, GameObject>(256);
        private readonly Dictionary<string, List<PersistentBoolItem>> _persistentBools = new Dictionary<string, List<PersistentBoolItem>>(64);
        private readonly Dictionary<string, List<PersistentIntItem>> _persistentInts = new Dictionary<string, List<PersistentIntItem>>(32);
        private readonly List<Lever> _levers = new List<Lever>(16);
        private readonly List<Lever_tk2d> _leversTk2d = new List<Lever_tk2d>(16);
        private readonly List<BridgeLever> _bridgeLevers = new List<BridgeLever>(8);
        private readonly List<PersistentPressurePlate> _plates = new List<PersistentPressurePlate>(16);
        private readonly Dictionary<string, float> _lastTriggerByKey = new Dictionary<string, float>(32);
        private readonly List<PendingRemoteTrigger> _pendingTriggers = new List<PendingRemoteTrigger>(8);

        private uint _indexedSceneId;
        private int _suppressEmitDepth;

        public bool IsSuppressingEmit => _suppressEmitDepth > 0;

        public WorldContraptionBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _byExactKey.Clear();
            _byPath.Clear();
            _persistentBools.Clear();
            _persistentInts.Clear();
            _levers.Clear();
            _leversTk2d.Clear();
            _bridgeLevers.Clear();
            _plates.Clear();
            _lastTriggerByKey.Clear();
            _pendingTriggers.Clear();
            _indexedSceneId = 0;
        }

        public void OnLocalSceneChanged(uint newSceneId)
        {
            if (_indexedSceneId != newSceneId)
                Reset();
        }

        public void OnAdditiveSubSceneLoaded()
        {
            // Force re-index on next query so gates/breakables/items in `<Room>_boss` are included
            _indexedSceneId = 0;
        }

        public void Tick()
        {
            if (_pendingTriggers.Count == 0) return;

            uint curSceneId = _runtime.Session.CurrentSceneId;
            float now = Time.unscaledTime;

            for (int i = _pendingTriggers.Count - 1; i >= 0; i--)
            {
                PendingRemoteTrigger item = _pendingTriggers[i];
                if (item.SceneId != curSceneId || now >= item.ExpireAt)
                {
                    _pendingTriggers.RemoveAt(i);
                    continue;
                }

                if (TryResolveAndApplyRemoteTrigger(item.SceneId, item.ObjectKey, item.Action, allowDefer: false))
                {
                    _pendingTriggers.RemoveAt(i);
                }
            }
        }

        public bool IsPersonalOrExcludedPersistentBool(string? sceneName, string? objectId)
        {
            if (string.IsNullOrEmpty(objectId)) return false;
            if (SceneMembership.IsRecordedPersonalKey(sceneName, objectId))
                return true;

            string activeScene = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(activeScene) || !ScenesMatch(activeScene, sceneName ?? string.Empty))
                return false;

            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId != 0)
                EnsureSceneIndexed(curSceneId);

            if (!_persistentBools.TryGetValue(objectId!, out var items))
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                if (SceneMembership.IsPersonalOrExcludedItem(items[i]))
                    return true;
            }
            return false;
        }

        public static string BuildObjectKey(Transform tr)
        {
            if (tr == null) return string.Empty;
            string path = EnemySyncBridge.BuildHierarchyPath(tr);
            Vector3 pos = tr.position;
            return $"{path}@{Mathf.RoundToInt(pos.x * 2f)},{Mathf.RoundToInt(pos.y * 2f)}";
        }

        /// <summary>
        /// Structural hook called from `FsmState.ActivateActions` Postfix.
        /// Captures pure PlayMakerFSM multi-hit vine doors (e.g. `Moss Vine Cluster` in `Tut_01`),
        /// breakable walls, thread barriers, and FSM switches with zero hardcoded object/state names.
        /// </summary>
        public void OnLocalFsmStateActivated(PlayMakerFSM? fsm, FsmState? state)
        {
            if (_suppressEmitDepth > 0 || fsm == null || state == null || !_runtime.Session.IsActive)
                return;
            if (!_runtime.EffectiveSyncWorldProgress)
                return;

            var rawFsm = fsm.Fsm;
            if (rawFsm == null || !rawFsm.Started || rawFsm.Host != null)
                return;

            // Fast O(1) pre-filter: contraption FSMs carry PlayMaker's standard `Activated` FsmBool
            if (fsm.FsmVariables?.FindFsmBool(ActivatedVarName) == null)
                return;

            PlayMakerContraptionInfo? info = GetOrAnalyzePlayMakerContraption(fsm);
            if (info == null)
                return;

            string stateName = state.Name;
            if (string.IsNullOrEmpty(stateName))
                return;

            // 1. Final break / open / activation state (`SetBoolValue(Activated = true)` or `LiveBreakState`)
            if (info.SetActivatedStates.Contains(stateName) ||
                string.Equals(stateName, info.LiveBreakState, StringComparison.Ordinal))
            {
                OnLocalContraptionTriggered(fsm, SceneObjectAction.Break);
                return;
            }

            // 2. Intermediate hit state on multi-hit vine doors / walls (e.g. Hit 1, Hit 2, Hit 3)
            if (!info.ActivatedVar.Value &&
                info.HitCountByState.TryGetValue(stateName, out int hitStep) &&
                hitStep >= 1 && hitStep <= SceneObjectAction.HitProgressMaxCount)
            {
                OnLocalContraptionTriggered(fsm, (byte)(SceneObjectAction.HitProgressBase + hitStep));
            }
        }

        /// <summary>
        /// Called immediately when a local player breaks a vine/wall/object or triggers a lever/gate/plate.
        /// 1. Flushes any attached `PersistentBoolItem` immediately to `SceneData` (instead of waiting until room exit).
        /// 2. Broadcasts a reliable `SceneObjectTrigger` so same-room peers & late room entrants see the
        ///    exact visual hit/break/open/activation immediately (even for non-persistent prologue vines/props).
        /// </summary>
        public void OnLocalContraptionTriggered(Component? comp, byte action, PersistentBoolItem? explicitPersistent = null)
        {
            if (comp == null || _suppressEmitDepth > 0 || !_runtime.Session.IsActive) return;
            if (!_runtime.EffectiveSyncWorldProgress) return;

            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId == 0) return;

            if (_indexedSceneId != 0 && _indexedSceneId != curSceneId)
                Reset();

            string activeScene = SceneManager.GetActiveScene().name;
            if (!comp.gameObject.scene.IsValid() || !SceneMembership.BelongsToActiveRoom(comp.gameObject.scene, activeScene))
                return;

            // 1. Flush PersistentBoolItem / PersistentIntItem immediately on terminal actions so SceneData replicates NOW!
            if (action < SceneObjectAction.HitProgressBase)
            {
                PersistentBoolItem? pbi = explicitPersistent ?? FindAttachedPersistentBool(comp);
                if (pbi != null && !SceneMembership.IsPersonalOrExcludedItem(pbi))
                {
                    try { pbi.SaveState(); } catch { }
                }
            }
            if (comp is RosaryCache rc && GameInterop.RosaryCachePersistent != null)
            {
                PersistentIntItem? pii = GameInterop.RosaryCachePersistent(rc);
                if (pii != null)
                {
                    try { pii.SaveState(); } catch { }
                }
            }

            // 2. Emit reliable same-scene contraption trigger
            string key = BuildObjectKey(comp.transform);
            if (string.IsNullOrEmpty(key)) return;
            string dedupKey = $"{action}:{key}";
            float now = Time.unscaledTime;
            if (_lastTriggerByKey.TryGetValue(dedupKey, out float lastAt) && now - lastAt < TriggerCooldownSec)
                return;
            _lastTriggerByKey[dedupKey] = now;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalSceneObjectTrigger,
                SceneId = curSceneId,
                TextA = key,
                ByteA = action,
            });
        }

        public void HandleRemoteSceneObjectTrigger(uint sceneId, string objectKey, byte action)
        {
            if (!_runtime.EffectiveSyncWorldProgress) return;
            if (sceneId != _runtime.Session.CurrentSceneId || string.IsNullOrEmpty(objectKey)) return;

            TryResolveAndApplyRemoteTrigger(sceneId, objectKey, action, allowDefer: true);
        }

        private bool TryResolveAndApplyRemoteTrigger(uint sceneId, string objectKey, byte action, bool allowDefer)
        {
            EnsureSceneIndexed(sceneId);

            GameObject? target = LookupTargetObject(objectKey);
            if (target == null)
            {
                // Object may be in an additive sub-scene or late-instantiated hierarchy; force re-index once or defer
                if (allowDefer)
                {
                    _indexedSceneId = 0;
                    EnsureSceneIndexed(sceneId);
                    target = LookupTargetObject(objectKey);
                }
                if (target == null)
                {
                    if (allowDefer)
                        EnqueuePendingTrigger(sceneId, objectKey, action);
                    return false;
                }
            }

            // If target is a pure PlayMakerFSM contraption whose FSM hasn't run Start() yet (e.g. frame 0 of late join),
            // defer by 1-2 frames until `Fsm.Started == true` so its actions & linked CamLocks initialize cleanly first!
            if (HasUnstartedActivatedFsm(target))
            {
                if (allowDefer)
                    EnqueuePendingTrigger(sceneId, objectKey, action);
                return false;
            }

            string dedupKey = $"{action}:{objectKey}";
            _lastTriggerByKey[dedupKey] = Time.unscaledTime;

            _suppressEmitDepth++;
            try
            {
                return ApplyContraptionAction(target, action);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"HandleRemoteSceneObjectTrigger('{objectKey}', {action}) failed: {ex.Message}");
                return true;
            }
            finally
            {
                _suppressEmitDepth--;
            }
        }

        private GameObject? LookupTargetObject(string objectKey)
        {
            if (_byExactKey.TryGetValue(objectKey, out GameObject? target) && target != null)
                return target;

            int atIdx = objectKey.LastIndexOf('@');
            string path = atIdx > 0 ? objectKey.Substring(0, atIdx) : objectKey;
            _byPath.TryGetValue(path, out target);
            return target;
        }

        private void EnqueuePendingTrigger(uint sceneId, string objectKey, byte action)
        {
            float expire = Time.unscaledTime + PendingTriggerTtlSec;
            for (int i = 0; i < _pendingTriggers.Count; i++)
            {
                if (_pendingTriggers[i].SceneId == sceneId &&
                    string.Equals(_pendingTriggers[i].ObjectKey, objectKey, StringComparison.Ordinal))
                {
                    // Terminal action (< 100) always supersedes intermediate hit progress (>= 100)
                    byte prevAct = _pendingTriggers[i].Action;
                    byte mergedAct = (prevAct < SceneObjectAction.HitProgressBase && action >= SceneObjectAction.HitProgressBase)
                        ? prevAct
                        : action;
                    _pendingTriggers[i] = new PendingRemoteTrigger
                    {
                        SceneId = sceneId,
                        ObjectKey = objectKey,
                        Action = mergedAct,
                        ExpireAt = expire,
                    };
                    return;
                }
            }

            _pendingTriggers.Add(new PendingRemoteTrigger
            {
                SceneId = sceneId,
                ObjectKey = objectKey,
                Action = action,
                ExpireAt = expire,
            });
        }

        /// <summary>
        /// Refreshes live scene objects immediately after `WorldSaveSyncBridge.HandleRemoteWorldFlag()`
        /// writes a `PersistentBool`, `PersistentInt`, or `PlayerDataBool` into `SceneData` / `PlayerData`.
        /// </summary>
        public void ApplyRemoteWorldFlag(in WorldFlagValue flag)
        {
            if (!_runtime.EffectiveSyncWorldProgress) return;
            uint curSceneId = _runtime.Session.CurrentSceneId;
            if (curSceneId == 0) return;

            string activeScene = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(activeScene)) return;

            _suppressEmitDepth++;
            try
            {
                switch (flag.Kind)
                {
                    case WorldFlagKind.PersistentBool:
                        if (!string.IsNullOrEmpty(flag.Key) && ScenesMatch(activeScene, flag.SceneName))
                        {
                            EnsureSceneIndexed(curSceneId);
                            ApplyLivePersistentBool(flag.Key, flag.BoolValue);
                        }
                        break;

                    case WorldFlagKind.PersistentInt:
                        if (!string.IsNullOrEmpty(flag.Key) && ScenesMatch(activeScene, flag.SceneName))
                        {
                            EnsureSceneIndexed(curSceneId);
                            ApplyLivePersistentInt(flag.Key, flag.IntValue);
                        }
                        break;

                    case WorldFlagKind.PlayerDataBool:
                        if (flag.BoolValue && !string.IsNullOrEmpty(flag.Key))
                        {
                            EnsureSceneIndexed(curSceneId);
                            ApplyLivePlayerDataBool(flag.Key);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"ApplyRemoteWorldFlag({flag.Kind}, '{flag.Key}') live refresh failed: {ex.Message}");
            }
            finally
            {
                _suppressEmitDepth--;
            }
        }

        private void ApplyLivePersistentBool(string objectId, bool val)
        {
            if (!_persistentBools.TryGetValue(objectId, out var items)) return;

            for (int i = 0; i < items.Count; i++)
            {
                var pbi = items[i];
                if (pbi == null) continue;
                if (SceneMembership.IsPersonalOrExcludedItem(pbi)) continue;

                if (pbi.HasLoadedValue && pbi.LoadedValue == val) continue;

                var breakable = pbi.GetComponent<Breakable>();
                if (breakable != null && breakable.IsBroken == val) continue;

                var lever = pbi.GetComponent<Lever>();
                if (lever != null && GameInterop.LeverActivated != null && GameInterop.LeverActivated(lever) == val) continue;

                var leverTk2d = pbi.GetComponent<Lever_tk2d>();
                if (leverTk2d != null && GameInterop.LeverTk2dActivated != null && GameInterop.LeverTk2dActivated(leverTk2d) == val) continue;

                pbi.PreSetup();

                var suspendedPlat = pbi.GetComponent<SuspendedPlatformBase>();
                if (val && suspendedPlat != null)
                {
                    if (GameInterop.SuspendedPlatformBaseActivated == null || !GameInterop.SuspendedPlatformBaseActivated(suspendedPlat))
                        suspendedPlat.CutDown();
                    continue;
                }

                if (val && breakable == null && lever == null && leverTk2d == null &&
                    pbi.GetComponent<UnlockablePropBase>() == null &&
                    pbi.GetComponent<HealthManager>() == null)
                {
                    if (!TryApplyPlayMakerContraption(pbi.gameObject, SceneObjectAction.Break))
                        TryPokePersistentFsm(pbi);
                }
            }
        }

        private void ApplyLivePersistentInt(string objectId, int val)
        {
            if (!_persistentInts.TryGetValue(objectId, out var items)) return;
            for (int i = 0; i < items.Count; i++)
            {
                var pii = items[i];
                if (pii == null) continue;
                if (pii.HasLoadedValue && pii.LoadedValue == val) continue;
                pii.PreSetup();
            }
        }

        private void ApplyLivePlayerDataBool(string fieldName)
        {
            for (int i = 0; i < _levers.Count; i++)
            {
                var l = _levers[i];
                if (l == null || GameInterop.LeverPdBool == null) continue;
                if (string.Equals(GameInterop.LeverPdBool(l), fieldName, StringComparison.Ordinal))
                    l.SetActivated(fromStart: false);
            }

            for (int i = 0; i < _leversTk2d.Count; i++)
            {
                var l = _leversTk2d[i];
                if (l == null || GameInterop.LeverTk2dPdBool == null) continue;
                if (string.Equals(GameInterop.LeverTk2dPdBool(l), fieldName, StringComparison.Ordinal))
                    ActivateLeverTk2d(l);
            }

            for (int i = 0; i < _plates.Count; i++)
            {
                var p = _plates[i];
                if (p == null || GameInterop.PlatePdBool == null) continue;
                if (string.Equals(GameInterop.PlatePdBool(p), fieldName, StringComparison.Ordinal))
                    ActivatePressurePlate(p);
            }

            for (int i = 0; i < _bridgeLevers.Count; i++)
            {
                var bl = _bridgeLevers[i];
                if (bl == null) continue;
                if (string.Equals(bl.playerDataBool, fieldName, StringComparison.Ordinal))
                    ApplyBridgeLever(bl);
            }
        }

        private bool ApplyContraptionAction(GameObject target, byte action)
        {
            // 1. Intermediate cooperative hit progress (`HitProgressBase + hitsDone`)
            if (action >= SceneObjectAction.HitProgressBase)
            {
                int hitsDone = action - SceneObjectAction.HitProgressBase;
                if (hitsDone <= 0) return true;

                var progBreakable = target.GetComponent<Breakable>();
                if (progBreakable != null)
                {
                    ApplyBreakableHitProgress(progBreakable, hitsDone);
                    return true;
                }

                var progRosary = target.GetComponent<RosaryCache>();
                if (progRosary != null)
                {
                    ApplyRosaryCacheProgress(progRosary, hitsDone);
                    return true;
                }

                TryApplyPlayMakerContraption(target, action);
                return true;
            }

            // 2. Terminal Break / Cut
            if (action == SceneObjectAction.Break)
            {
                var rosaryCache = target.GetComponent<RosaryCache>();
                if (rosaryCache != null)
                {
                    int stateCount = GameInterop.RosaryCacheGetStateCount != null
                        ? GameInterop.RosaryCacheGetStateCount(rosaryCache)
                        : 0;
                    int curState = GameInterop.RosaryCacheState != null
                        ? GameInterop.RosaryCacheState(rosaryCache)
                        : 0;
                    int fullTarget = stateCount > 0 ? stateCount : curState + 1;
                    ApplyRosaryCacheProgress(rosaryCache, fullTarget);
                    return true;
                }

                var suspendedPlatform = target.GetComponent<SuspendedPlatformBase>();
                if (suspendedPlatform != null)
                {
                    if (GameInterop.SuspendedPlatformBaseActivated == null || !GameInterop.SuspendedPlatformBaseActivated(suspendedPlatform))
                        suspendedPlatform.CutDown();
                    return true;
                }

                var activatorPlat = target.GetComponent<ActivatorPlatform>();
                if (activatorPlat != null)
                {
                    int guard = 0;
                    while ((GameInterop.ActivatorPlatformIsBroken == null || !GameInterop.ActivatorPlatformIsBroken(activatorPlat)) && guard++ < 8)
                        activatorPlat.Hit(CreateSyntheticNailHit(target));
                    return true;
                }

                var breakable = target.GetComponent<Breakable>();
                if (breakable != null)
                {
                    if (!breakable.IsBroken)
                        breakable.BreakSelf();
                    return true;
                }

                var suspendedCut = target.GetComponent<SuspendedPlatformCut>();
                if (suspendedCut != null)
                {
                    if (GameInterop.SuspendedCutActivated == null || !GameInterop.SuspendedCutActivated(suspendedCut))
                        suspendedCut.Cut();
                    return true;
                }

                var breakObj = target.GetComponent<BreakableObject>();
                if (breakObj != null)
                {
                    ApplyBreakableObject(breakObj);
                    return true;
                }

                var vine = target.GetComponent<BreakableInfectedVine>();
                if (vine != null)
                {
                    ApplyBreakableInfectedVine(vine);
                    return true;
                }

                var pole = target.GetComponent<BreakablePole>();
                if (pole != null)
                {
                    pole.Hit(CreateSyntheticNailHit(target));
                    return true;
                }

                var poleSimple = target.GetComponent<BreakablePoleSimple>();
                if (poleSimple != null)
                {
                    poleSimple.Hit(CreateSyntheticNailHit(target));
                    return true;
                }

                if (TryApplyPlayMakerContraption(target, SceneObjectAction.Break))
                    return true;
            }

            // 3. Levers, Plates, Gates, Activators & Fallback PlayMakerFSM contraptions
            var lever = target.GetComponent<Lever>();
            if (lever != null)
            {
                lever.SetActivated(fromStart: false);
                return true;
            }

            var leverTk2d = target.GetComponent<Lever_tk2d>();
            if (leverTk2d != null)
            {
                ActivateLeverTk2d(leverTk2d);
                return true;
            }

            var activator = target.GetComponent<PersistentActivator>();
            if (activator != null)
            {
                activator.Activate();
                return true;
            }

            var plate = target.GetComponent<PersistentPressurePlate>();
            if (plate != null)
            {
                ActivatePressurePlate(plate);
                return true;
            }

            var tempPlate = target.GetComponent<TempPressurePlate>();
            if (tempPlate != null)
            {
                ActivateTempPressurePlate(tempPlate);
                return true;
            }

            var bridgeLever = target.GetComponent<BridgeLever>();
            if (bridgeLever != null)
            {
                ApplyBridgeLever(bridgeLever);
                return true;
            }

            var harpoonRing = target.GetComponent<HarpoonRingSlideLock>();
            if (harpoonRing != null)
            {
                if (GameInterop.HarpoonRingIsComplete == null || !GameInterop.HarpoonRingIsComplete(harpoonRing))
                    harpoonRing.HeroOnRing();
                return true;
            }

            var trapdoor = target.GetComponent<Trapdoor>();
            if (trapdoor != null)
            {
                if (GameInterop.TrapdoorIsOpen == null || !GameInterop.TrapdoorIsOpen(trapdoor))
                    trapdoor.OpenDoor(action == SceneObjectAction.OpenNegative ? -1 : 1);
                return true;
            }

            var receptacle = target.GetComponent<ItemReceptacle>();
            if (receptacle != null)
            {
                if (GameInterop.ItemReceptacleIsActivated == null || !GameInterop.ItemReceptacleIsActivated(receptacle))
                {
                    try { GameInterop.ItemReceptacleStartedActivated?.Invoke(receptacle); } catch { }
                }
                return true;
            }

            var weaverBtn = target.GetComponent<WeaverLiftButton>();
            if (weaverBtn != null)
            {
                if ((GameInterop.WeaverLiftButtonIsActive == null || !GameInterop.WeaverLiftButtonIsActive(weaverBtn)) &&
                    GameInterop.WeaverLiftButtonOnHit != null)
                {
                    GameInterop.WeaverLiftButtonOnHit(weaverBtn);
                }
                return true;
            }

            var unlockable = target.GetComponent<UnlockablePropBase>();
            if (unlockable != null && unlockable is not BounceBalloon)
            {
                unlockable.Open();
                return true;
            }

            if (TryApplyPlayMakerContraption(target, action))
                return true;

            var fallbackBreakable = target.GetComponent<Breakable>();
            if (fallbackBreakable != null && !fallbackBreakable.IsBroken)
                fallbackBreakable.BreakSelf();

            return true;
        }

        private static void ApplyBreakableHitProgress(Breakable breakable, int hitsDone)
        {
            if (breakable.IsBroken ||
                GameInterop.BreakableHitsToBreak == null ||
                GameInterop.BreakableHitsLeft == null)
            {
                return;
            }

            int toBreak = GameInterop.BreakableHitsToBreak(breakable);
            if (toBreak <= 1) return;

            int targetLeft = Mathf.Max(1, toBreak - hitsDone);
            if (GameInterop.BreakableHitsLeft(breakable) > targetLeft)
                GameInterop.BreakableHitsLeft(breakable) = targetLeft;
        }

        private static bool HasUnstartedActivatedFsm(GameObject target)
        {
            var fsms = target.GetComponents<PlayMakerFSM>();
            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || fsm.Fsm == null) continue;
                if (fsm.FsmVariables?.FindFsmBool(ActivatedVarName) != null && !fsm.Fsm.Started)
                    return true;
            }
            return false;
        }

        private static bool TryApplyPlayMakerContraption(GameObject target, byte action)
        {
            var fsms = target.GetComponents<PlayMakerFSM>();
            bool applied = false;
            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || fsm.Fsm == null || !fsm.Fsm.Started) continue;
                PlayMakerContraptionInfo? info = GetOrAnalyzePlayMakerContraption(fsm);
                if (info == null) continue;

                if (action >= SceneObjectAction.HitProgressBase)
                {
                    int hitsDone = action - SceneObjectAction.HitProgressBase;
                    if (info.ActivatedVar.Value)
                    {
                        applied = true;
                        continue;
                    }
                    if (info.HitCountVar != null && info.HitCountVar.Value < hitsDone)
                    {
                        info.HitCountVar.Value = hitsDone;
                        string curState = fsm.ActiveStateName ?? string.Empty;
                        if (info.HitStateByCount.TryGetValue(hitsDone, out string? stepState) &&
                            !string.IsNullOrEmpty(stepState) &&
                            !string.Equals(curState, stepState, StringComparison.Ordinal) &&
                            !info.SetActivatedStates.Contains(curState))
                        {
                            fsm.SetState(stepState);
                        }
                    }
                    applied = true;
                    continue;
                }

                // Terminal break / activate:
                string active = fsm.ActiveStateName ?? string.Empty;
                bool alreadyInBreak =
                    info.SetActivatedStates.Contains(active) ||
                    (!string.IsNullOrEmpty(info.LiveBreakState) && string.Equals(active, info.LiveBreakState, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(info.ReloadBrokenState) && string.Equals(active, info.ReloadBrokenState, StringComparison.Ordinal));

                if (info.ActivatedVar.Value && alreadyInBreak)
                {
                    applied = true;
                    continue;
                }

                string? destState = info.LiveBreakState ?? info.ReloadBrokenState;
                info.ActivatedVar.Value = true;
                if (!string.IsNullOrEmpty(destState) && !alreadyInBreak)
                {
                    fsm.SetState(destState);
                    applied = true;
                }
            }
            return applied;
        }

        private static PlayMakerContraptionInfo? GetOrAnalyzePlayMakerContraption(PlayMakerFSM fsm)
        {
            if (fsm == null || fsm.Fsm == null || !fsm.Fsm.Started || fsm.Fsm.Host != null)
                return null;

            if (PmContraptionCache.TryGetValue(fsm, out PmContraptionCacheBox? cached))
                return cached.Info;

            PlayMakerContraptionInfo? analyzed = AnalyzePlayMakerContraption(fsm);
            PmContraptionCache.Add(fsm, new PmContraptionCacheBox(analyzed));
            return analyzed;
        }

        private static PlayMakerContraptionInfo? AnalyzePlayMakerContraption(PlayMakerFSM fsm)
        {
            GameObject go = fsm.gameObject;
            if (go == null) return null;

            // 1. Exclude Hero, HealthManager enemies/bosses, BattleScenes, and dedicated C# contraptions
            var hero = HeroController.SilentInstance;
            if (hero != null && fsm.transform.IsChildOf(hero.transform))
                return null;
            if (go.GetComponentInParent<HealthManager>(true) != null ||
                go.GetComponentInChildren<HealthManager>(true) != null)
            {
                return null;
            }
            if (go.GetComponent<Breakable>() != null ||
                go.GetComponent<Lever>() != null ||
                go.GetComponent<Lever_tk2d>() != null ||
                go.GetComponent<BridgeLever>() != null ||
                go.GetComponent<HarpoonRingSlideLock>() != null ||
                go.GetComponent<Trapdoor>() != null ||
                go.GetComponent<WeaverLiftButton>() != null ||
                go.GetComponent<UnlockablePropBase>() != null ||
                go.GetComponent<BattleScene>() != null)
            {
                return null;
            }

            var pbi = go.GetComponent<PersistentBoolItem>();
            if (pbi != null && SceneMembership.IsPersonalOrExcludedItem(pbi))
                return null;
            if (SceneMembership.IsPersonalOrExcludedObject(go))
                return null;

            FsmBool? activatedVar = fsm.FsmVariables?.FindFsmBool(ActivatedVarName);
            if (activatedVar == null)
                return null;

            var states = fsm.Fsm.States;
            if (states == null || states.Length == 0)
                return null;

            bool listensForHeroHits = false;
            FsmInt? hitCountVar = null;
            var setActivatedStates = new HashSet<string>(StringComparer.Ordinal);
            string? reloadBrokenState = null;
            var rawSwitchCandidates = new List<(FsmState State, IntSwitch Switch)>(2);

            for (int s = 0; s < states.Length; s++)
            {
                FsmState? st = states[s];
                var actions = st?.Actions;
                if (st == null || actions == null) continue;

                for (int a = 0; a < actions.Length; a++)
                {
                    FsmStateAction? act = actions[a];
                    if (act == null || !act.Enabled) continue;

                    if (act is ReceivedDamageBase)
                    {
                        listensForHeroHits = true;
                    }
                    else if (act is Trigger2dEvent trig && IsHeroAttackTag(trig.collideTag?.Value))
                    {
                        listensForHeroHits = true;
                    }
                    else if (act is SetBoolValue sbv &&
                             string.Equals(sbv.boolVariable?.Name, ActivatedVarName, StringComparison.Ordinal) &&
                             sbv.boolValue != null && !sbv.boolValue.IsNone && sbv.boolValue.Value)
                    {
                        setActivatedStates.Add(st.Name);
                    }
                    else if (act is BoolTest bt &&
                             string.Equals(bt.boolVariable?.Name, ActivatedVarName, StringComparison.Ordinal) &&
                             bt.isTrue != null && !string.IsNullOrEmpty(bt.isTrue.Name))
                    {
                        string? target = FindTransitionTarget(st, bt.isTrue.Name);
                        if (!string.IsNullOrEmpty(target))
                            reloadBrokenState ??= target;
                    }
                    else if (act is IntAdd ia && !ia.everyFrame &&
                             ia.intVariable != null && !string.IsNullOrEmpty(ia.intVariable.Name))
                    {
                        hitCountVar ??= fsm.FsmVariables?.FindFsmInt(ia.intVariable.Name) ?? ia.intVariable;
                    }
                    else if (act is IntSwitch isw && !isw.everyFrame)
                    {
                        rawSwitchCandidates.Add((st, isw));
                    }
                    else
                    {
                        string tn = act.GetType().Name;
                        if (tn.StartsWith("ReceivedDamage", StringComparison.Ordinal))
                            listensForHeroHits = true;
                    }
                }
            }

            // Non-persistent FSMs (like prologue `Moss Vine Cluster`) MUST listen for hero attacks to qualify;
            // persistent FSMs qualify if they either listen for hero attacks or explicitly set `Activated = true`.
            if (!listensForHeroHits && (pbi == null || setActivatedStates.Count == 0))
                return null;
            if (setActivatedStates.Count == 0 && string.IsNullOrEmpty(reloadBrokenState))
                return null;

            // Determine `LiveBreakState`:
            // If an `End` state sets `Activated = true` and has a single-exit deterministic `FINISHED` predecessor
            // without branch tests (e.g. `Hit 4 -> FINISHED -> End` in `Moss Vine Cluster`, where `Hit 4` plays the
            // final snap animations and sends `VINES CUT` to `CamLock Upper Vine Cluster`), start at that predecessor!
            string? liveBreakState = null;
            foreach (string endName in setActivatedStates)
            {
                liveBreakState = FindDeterministicPredecessor(states, endName) ?? endName;
                break;
            }

            var hitStateByCount = new Dictionary<int, string>(4);
            var hitCountByState = new Dictionary<string, int>(4, StringComparer.Ordinal);
            if (hitCountVar != null)
            {
                for (int i = 0; i < rawSwitchCandidates.Count; i++)
                {
                    var (swState, isw) = rawSwitchCandidates[i];
                    if (!string.Equals(isw.intVariable?.Name, hitCountVar.Name, StringComparison.Ordinal))
                        continue;
                    if (isw.compareTo == null || isw.sendEvent == null)
                        continue;

                    int len = Mathf.Min(isw.compareTo.Length, isw.sendEvent.Length);
                    for (int k = 0; k < len; k++)
                    {
                        FsmInt? cmp = isw.compareTo[k];
                        FsmEvent? ev = isw.sendEvent[k];
                        if (cmp == null || ev == null || string.IsNullOrEmpty(ev.Name)) continue;

                        int countVal = cmp.Value;
                        if (countVal <= 0 || countVal > SceneObjectAction.HitProgressMaxCount) continue;

                        string? dest = FindTransitionTarget(swState, ev.Name);
                        if (string.IsNullOrEmpty(dest)) continue;
                        if (setActivatedStates.Contains(dest!) ||
                            string.Equals(dest, liveBreakState, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        hitStateByCount[countVal] = dest!;
                        hitCountByState[dest!] = countVal;
                    }
                }
            }

            return new PlayMakerContraptionInfo(
                fsm,
                activatedVar,
                hitCountVar,
                setActivatedStates,
                hitStateByCount,
                hitCountByState,
                liveBreakState,
                reloadBrokenState);
        }

        private static string? FindDeterministicPredecessor(FsmState[] states, string targetStateName)
        {
            string? candidate = null;
            for (int i = 0; i < states.Length; i++)
            {
                FsmState? st = states[i];
                if (st == null || string.Equals(st.Name, targetStateName, StringComparison.Ordinal))
                    continue;

                var trs = st.Transitions;
                if (trs == null || trs.Length != 1)
                    continue;
                if (!string.Equals(trs[0].EventName, FinishedEventName, StringComparison.Ordinal) ||
                    !string.Equals(trs[0].ToState, targetStateName, StringComparison.Ordinal))
                {
                    continue;
                }

                // Must not be a branch/wait-for-hit state (e.g. exclude `PD Bool` with `StringCompare`, or `Init`)
                if (ContainsBranchOrHitWaitAction(st))
                    continue;

                if (candidate != null)
                    return null; // Ambiguous multiple predecessors -> use `targetStateName` directly
                candidate = st.Name;
            }
            return candidate;
        }

        private static bool ContainsBranchOrHitWaitAction(FsmState state)
        {
            var actions = state.Actions;
            if (actions == null) return false;
            for (int i = 0; i < actions.Length; i++)
            {
                var a = actions[i];
                if (a == null || !a.Enabled) continue;
                if (a is BoolTest || a is IntSwitch || a is IntCompare || a is StringCompare ||
                    a is ReceivedDamageBase || a is Trigger2dEvent || a is NextFrameEvent)
                {
                    return true;
                }
                string tn = a.GetType().Name;
                if (tn.IndexOf("CheckAlertRange", StringComparison.Ordinal) >= 0 ||
                    tn.IndexOf("Compare", StringComparison.Ordinal) >= 0 ||
                    tn.IndexOf("Test", StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static string? FindTransitionTarget(FsmState state, string eventName)
        {
            var trs = state.Transitions;
            if (trs == null) return null;
            for (int i = 0; i < trs.Length; i++)
            {
                if (string.Equals(trs[i]?.EventName, eventName, StringComparison.Ordinal))
                    return trs[i].ToState;
            }
            return null;
        }

        private static bool IsHeroAttackTag(string? tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            return string.Equals(tag, "Nail Attack", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(tag, "Hero Spell", StringComparison.OrdinalIgnoreCase);
        }

        private static void ApplyBreakableObject(BreakableObject obj)
        {
            if (GameInterop.BreakableObjectActivated != null)
            {
                if (GameInterop.BreakableObjectActivated(obj)) return;
                GameInterop.BreakableObjectActivated(obj) = true;
            }

            if (obj.flingDebris != null)
            {
                for (int i = 0; i < obj.flingDebris.Length; i++)
                {
                    var d = obj.flingDebris[i];
                    if (d != null) d.SetActive(true);
                }
            }

            var sr = obj.GetComponent<SpriteRenderer>();
            if (sr != null) sr.enabled = false;
            var col = obj.GetComponent<Collider2D>();
            if (col != null) col.enabled = false;
        }

        private static void ApplyBreakableInfectedVine(BreakableInfectedVine vine)
        {
            if (GameInterop.BreakableVineActivated != null)
            {
                if (GameInterop.BreakableVineActivated(vine)) return;
                GameInterop.BreakableVineActivated(vine) = true;
            }

            if (vine.blobs != null)
            {
                for (int i = 0; i < vine.blobs.Length; i++)
                {
                    if (vine.blobs[i] != null)
                        vine.blobs[i].SetActive(false);
                }
            }

            if (vine.effects != null)
            {
                for (int i = 0; i < vine.effects.Length; i++)
                {
                    if (vine.effects[i] != null)
                        vine.effects[i].SetActive(true);
                }
            }

            var col = vine.GetComponent<Collider2D>();
            if (col != null) col.enabled = false;
        }

        private static void ActivateLeverTk2d(Lever_tk2d lever)
        {
            if (GameInterop.LeverTk2dActivated != null)
            {
                if (GameInterop.LeverTk2dActivated(lever)) return;
                GameInterop.LeverTk2dActivated(lever) = true;
            }

            var anim = lever.GetComponent<tk2dSpriteAnimator>();
            if (anim != null)
            {
                try { anim.Play("Activated"); } catch { }
            }

            var col = GameInterop.LeverTk2dCollider != null ? GameInterop.LeverTk2dCollider(lever) : null;
            if (col != null) col.enabled = false;

            var gates = GameInterop.LeverTk2dGates != null ? GameInterop.LeverTk2dGates(lever) : null;
            if (gates != null)
            {
                for (int i = 0; i < gates.Length; i++)
                {
                    if (gates[i] != null) gates[i].Open();
                }
            }

            var fsmGates = GameInterop.LeverTk2dFsmGates != null ? GameInterop.LeverTk2dFsmGates(lever) : null;
            string? evName = GameInterop.LeverTk2dFsmEvent != null ? GameInterop.LeverTk2dFsmEvent(lever) : null;
            if (string.IsNullOrEmpty(evName)) evName = "OPEN";
            if (fsmGates != null)
            {
                for (int i = 0; i < fsmGates.Length; i++)
                {
                    if (fsmGates[i] == null) continue;
                    try
                    {
                        fsmGates[i].SendEvent("OPEN");
                        if (!string.Equals(evName, "OPEN", StringComparison.Ordinal))
                            fsmGates[i].SendEvent(evName);
                    }
                    catch { }
                }
            }

            var camLocks = GameInterop.LeverTk2dCamLocks != null ? GameInterop.LeverTk2dCamLocks(lever) : null;
            if (camLocks != null)
            {
                for (int i = 0; i < camLocks.Length; i++)
                {
                    if (camLocks[i] != null) camLocks[i].SetActive(false);
                }
            }

            var tinker = GameInterop.LeverTk2dTinker != null ? GameInterop.LeverTk2dTinker(lever) : null;
            if (tinker != null) tinker.SetActive(true);

            try { lever.CustomGateOpen?.Invoke(); } catch { }
            try { lever.CustomGateActivated?.Invoke(); } catch { }
        }

        private static void ActivatePressurePlate(PersistentPressurePlate plate)
        {
            if (GameInterop.PlateActivated != null && GameInterop.PlateActivated(plate)) return;
            if (GameInterop.PlateActivate != null)
            {
                try { GameInterop.PlateActivate(plate); } catch { }
            }
        }

        private static void ActivateTempPressurePlate(TempPressurePlate plate)
        {
            if (GameInterop.TempPlateIsActivated != null && GameInterop.TempPlateIsActivated(plate))
                return;
            if (GameInterop.PressurePlateStartDrop != null)
            {
                try { GameInterop.PressurePlateStartDrop(plate, true); } catch { }
            }
        }

        private static void ApplyBridgeLever(BridgeLever lever)
        {
            if (GameInterop.BridgeLeverActivated != null)
            {
                if (GameInterop.BridgeLeverActivated(lever)) return;
                GameInterop.BridgeLeverActivated(lever) = true;
            }
            if (GameInterop.BridgeLeverOpenBridge != null)
            {
                try
                {
                    var routine = GameInterop.BridgeLeverOpenBridge(lever);
                    if (routine != null)
                        lever.StartCoroutine(routine);
                }
                catch { }
            }
        }

        private static void TryPokePersistentFsm(PersistentBoolItem pbi)
        {
            PlayMakerFSM? fsm = GameInterop.PersistentBoolFsm != null ? GameInterop.PersistentBoolFsm(pbi) : null;
            if (fsm == null || fsm.Fsm == null) return;

            var activeState = fsm.Fsm.ActiveState;
            if (activeState?.Transitions != null)
            {
                for (int i = 0; i < activeState.Transitions.Length; i++)
                {
                    var tr = activeState.Transitions[i];
                    string? ev = tr?.EventName;
                    if (string.IsNullOrEmpty(ev)) continue;
                    if (ev!.IndexOf("ACTIVATE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        ev.IndexOf("OPEN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        ev.IndexOf("BREAK", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        fsm.SendEvent(ev);
                        return;
                    }
                }
            }
        }

        private static void ApplyRosaryCacheProgress(RosaryCache cache, int targetState)
        {
            if (GameInterop.RosaryCacheState == null)
            {
                cache.Hit(CreateSyntheticNailHit(cache.gameObject));
                return;
            }
            int guard = 0;
            while (GameInterop.RosaryCacheState(cache) < targetState && guard++ < 16)
            {
                int prev = GameInterop.RosaryCacheState(cache);
                cache.Hit(CreateSyntheticNailHit(cache.gameObject));
                if (GameInterop.RosaryCacheState(cache) <= prev)
                    break;
            }
        }

        private static HitInstance CreateSyntheticNailHit(GameObject target)
        {
            return new HitInstance
            {
                Source = target,
                AttackType = AttackTypes.Nail,
                DamageDealt = 1,
                Multiplier = 1f,
                Direction = 0f,
                MagnitudeMultiplier = 1f,
                IsFirstHit = true,
            };
        }

        private static PersistentBoolItem? FindAttachedPersistentBool(Component comp)
        {
            if (comp is Breakable b && GameInterop.BreakablePersistent != null)
            {
                var p = GameInterop.BreakablePersistent(b);
                if (p != null) return p;
            }
            else if (comp is Lever l && GameInterop.LeverPersistent != null)
            {
                var p = GameInterop.LeverPersistent(l);
                if (p != null) return p;
            }
            else if (comp is PersistentActivator pa && GameInterop.ActivatorPersistent != null)
            {
                var p = GameInterop.ActivatorPersistent(pa);
                if (p != null) return p;
            }
            else if (comp is PersistentPressurePlate pp && GameInterop.PlatePersistent != null)
            {
                var p = GameInterop.PlatePersistent(pp);
                if (p != null) return p;
            }
            else if (comp is HarpoonRingSlideLock hr && GameInterop.HarpoonRingPersistent != null)
            {
                var p = GameInterop.HarpoonRingPersistent(hr);
                if (p != null) return p;
            }
            else if (comp is Trapdoor td && GameInterop.TrapdoorPersistent != null)
            {
                var p = GameInterop.TrapdoorPersistent(td);
                if (p != null) return p;
            }
            else if (comp is WeaverLiftButton wlb && GameInterop.WeaverLiftButtonPersistent != null)
            {
                var p = GameInterop.WeaverLiftButtonPersistent(wlb);
                if (p != null) return p;
            }
            else if (comp is SuspendedPlatformBase spb && GameInterop.SuspendedPlatformBasePersistent != null)
            {
                var p = GameInterop.SuspendedPlatformBasePersistent(spb);
                if (p != null) return p;
            }
            return comp.GetComponent<PersistentBoolItem>() ?? comp.GetComponentInParent<PersistentBoolItem>();
        }

        private void EnsureSceneIndexed(uint sceneId)
        {
            if (_indexedSceneId == sceneId) return;
            Reset();
            _indexedSceneId = sceneId;

            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;

            IndexComponents<Breakable>(sceneName);
            IndexComponents<BreakableObject>(sceneName);
            IndexComponents<BreakableInfectedVine>(sceneName);
            IndexComponents<BreakablePole>(sceneName);
            IndexComponents<BreakablePoleSimple>(sceneName);
            IndexComponents<SuspendedPlatformCut>(sceneName);
            IndexComponents<SuspendedPlatformBase>(sceneName);
            IndexComponents<RosaryCache>(sceneName);
            IndexComponents<ActivatorPlatform>(sceneName);
            IndexComponents<HarpoonRingSlideLock>(sceneName);
            IndexComponents<TempPressurePlate>(sceneName);
            IndexComponents<Trapdoor>(sceneName);
            IndexComponents<ItemReceptacle>(sceneName);
            IndexComponents<WeaverLiftButton>(sceneName);
            IndexComponents<UnlockablePropBase>(sceneName);
            IndexComponents<PersistentActivator>(sceneName);

            var bridgeLevers = UnityEngine.Object.FindObjectsByType<BridgeLever>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < bridgeLevers.Length; i++)
            {
                var bl = bridgeLevers[i];
                if (bl == null || !IsInScene(bl.gameObject, sceneName)) continue;
                _bridgeLevers.Add(bl);
                RegisterObjectKeys(bl.gameObject);
            }

            // Index pure PlayMakerFSM contraptions carrying `Activated` (e.g. prologue `Moss Vine Cluster`,
            // multi-hit breakable walls, thread barriers) WITHOUT touching `FsmState.Actions`!
            var fsms = UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || !IsInScene(fsm.gameObject, sceneName)) continue;
                if (fsm.FsmVariables?.FindFsmBool(ActivatedVarName) == null) continue;
                RegisterObjectKeys(fsm.gameObject);
            }

            var levers = UnityEngine.Object.FindObjectsByType<Lever>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < levers.Length; i++)
            {
                var l = levers[i];
                if (l == null || !IsInScene(l.gameObject, sceneName)) continue;
                _levers.Add(l);
                RegisterObjectKeys(l.gameObject);
            }

            var leversTk2d = UnityEngine.Object.FindObjectsByType<Lever_tk2d>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < leversTk2d.Length; i++)
            {
                var l = leversTk2d[i];
                if (l == null || !IsInScene(l.gameObject, sceneName)) continue;
                _leversTk2d.Add(l);
                RegisterObjectKeys(l.gameObject);
            }

            var plates = UnityEngine.Object.FindObjectsByType<PersistentPressurePlate>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < plates.Length; i++)
            {
                var p = plates[i];
                if (p == null || !IsInScene(p.gameObject, sceneName)) continue;
                _plates.Add(p);
                RegisterObjectKeys(p.gameObject);
            }

            var pBools = UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < pBools.Length; i++)
            {
                var pbi = pBools[i];
                if (pbi == null || !IsInScene(pbi.gameObject, sceneName)) continue;
                _ = SceneMembership.IsPersonalOrExcludedItem(pbi);
                RegisterObjectKeys(pbi.gameObject);
                string id = pbi.ItemData?.ID ?? pbi.gameObject.name;
                if (string.IsNullOrEmpty(id)) continue;
                if (!_persistentBools.TryGetValue(id, out var list))
                {
                    list = new List<PersistentBoolItem>(2);
                    _persistentBools[id] = list;
                }
                list.Add(pbi);
            }

            var pInts = UnityEngine.Object.FindObjectsByType<PersistentIntItem>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < pInts.Length; i++)
            {
                var pii = pInts[i];
                if (pii == null || !IsInScene(pii.gameObject, sceneName)) continue;
                string id = pii.ItemData?.ID ?? pii.gameObject.name;
                if (string.IsNullOrEmpty(id)) continue;
                if (!_persistentInts.TryGetValue(id, out var list))
                {
                    list = new List<PersistentIntItem>(2);
                    _persistentInts[id] = list;
                }
                list.Add(pii);
            }
        }

        private void IndexComponents<T>(string sceneName) where T : Component
        {
            var arr = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < arr.Length; i++)
            {
                var c = arr[i];
                if (c == null || !IsInScene(c.gameObject, sceneName)) continue;
                RegisterObjectKeys(c.gameObject);
            }
        }

        private void RegisterObjectKeys(GameObject go)
        {
            string exact = BuildObjectKey(go.transform);
            if (!string.IsNullOrEmpty(exact) && !_byExactKey.ContainsKey(exact))
                _byExactKey[exact] = go;
            string path = EnemySyncBridge.BuildHierarchyPath(go.transform);
            if (!string.IsNullOrEmpty(path) && !_byPath.ContainsKey(path))
                _byPath[path] = go;
        }

        private static bool IsInScene(GameObject go, string sceneName)
        {
            return go != null && SceneMembership.BelongsToActiveRoom(go.scene, sceneName);
        }

        private static bool ScenesMatch(string activeScene, string flagScene)
        {
            if (string.IsNullOrEmpty(flagScene)) return true;
            if (string.Equals(activeScene, flagScene, StringComparison.Ordinal)) return true;
            string baseA = GameManager.GetBaseSceneName(activeScene);
            string baseB = GameManager.GetBaseSceneName(flagScene);
            return string.Equals(baseA, baseB, StringComparison.Ordinal);
        }
    }
}
