using System;
using System.Collections.Generic;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using GlobalEnums;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    public static class SceneObjectAction
    {
        public const byte Break = 0;
        public const byte Activate = 1;
        public const byte Open = 2;
    }

    /// <summary>
    /// Real-time world contraption & breakable synchronization (prologue vine doors, breakable walls,
    /// levers, gates, pressure plates, persistent switches, and live in-scene `PersistentBoolItem` /
    /// `PersistentIntItem` / `PlayerDataBool` refresh).
    ///
    /// Zero per-frame scans: the scene object lookup table is built lazily at most once per scene
    /// when a remote trigger or world flag arrives.
    /// </summary>
    public sealed class WorldContraptionBridge
    {
        private const float TriggerCooldownSec = 0.15f;

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<string, GameObject> _byExactKey = new Dictionary<string, GameObject>(128);
        private readonly Dictionary<string, GameObject> _byPath = new Dictionary<string, GameObject>(128);
        private readonly Dictionary<string, List<PersistentBoolItem>> _persistentBools = new Dictionary<string, List<PersistentBoolItem>>(64);
        private readonly Dictionary<string, List<PersistentIntItem>> _persistentInts = new Dictionary<string, List<PersistentIntItem>>(32);
        private readonly List<Lever> _levers = new List<Lever>(16);
        private readonly List<Lever_tk2d> _leversTk2d = new List<Lever_tk2d>(16);
        private readonly List<PersistentPressurePlate> _plates = new List<PersistentPressurePlate>(16);
        private readonly Dictionary<string, float> _lastTriggerByKey = new Dictionary<string, float>(32);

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
            _plates.Clear();
            _lastTriggerByKey.Clear();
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

        public bool IsPersonalOrExcludedPersistentBool(string? sceneName, string? objectId)
        {
            if (string.IsNullOrEmpty(objectId)) return false;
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
        /// Called immediately when a local player breaks a vine/wall/object or triggers a lever/gate/plate.
        /// 1. Flushes any attached `PersistentBoolItem` immediately to `SceneData` (instead of waiting until room exit).
        /// 2. Broadcasts a reliable `SceneObjectTrigger` so same-room peers & late room entrants see the
        ///    exact visual break/open/activation immediately (even for non-persistent prologue vines/props).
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

            // 1. Flush PersistentBoolItem immediately so SceneData.PersistentBools replicates NOW rather than on room exit!
            PersistentBoolItem? pbi = explicitPersistent ?? FindAttachedPersistentBool(comp);
            if (pbi != null)
            {
                try { pbi.SaveState(); } catch { }
            }

            // 2. Emit reliable same-scene contraption trigger (short cooldown allows toggleable contraptions)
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

            EnsureSceneIndexed(sceneId);

            GameObject? target = null;
            if (!_byExactKey.TryGetValue(objectKey, out target) || target == null)
            {
                int atIdx = objectKey.LastIndexOf('@');
                string path = atIdx > 0 ? objectKey.Substring(0, atIdx) : objectKey;
                _byPath.TryGetValue(path, out target);
            }
            if (target == null) return;

            string dedupKey = $"{action}:{objectKey}";
            _lastTriggerByKey[dedupKey] = Time.unscaledTime;

            _suppressEmitDepth++;
            try
            {
                ApplyContraptionAction(target, action);
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"HandleRemoteSceneObjectTrigger('{objectKey}', {action}) failed: {ex.Message}");
            }
            finally
            {
                _suppressEmitDepth--;
            }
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

                // Avoid duplicate UnityEvent firing if already broken/loaded with this exact value
                if (pbi.HasLoadedValue && pbi.LoadedValue == val) continue;

                var breakable = pbi.GetComponent<Breakable>();
                if (breakable != null && breakable.IsBroken == val) continue;

                var lever = pbi.GetComponent<Lever>();
                if (lever != null && GameInterop.LeverActivated != null && GameInterop.LeverActivated(lever) == val) continue;

                var leverTk2d = pbi.GetComponent<Lever_tk2d>();
                if (leverTk2d != null && GameInterop.LeverTk2dActivated != null && GameInterop.LeverTk2dActivated(leverTk2d) == val) continue;

                // Re-running PreSetup() calls PersistentItem<bool>.Start() which reads the updated
                // SceneData.PersistentBools entry and invokes OnSetSaveState + SetValueOnFSM across all 50+ classes!
                pbi.PreSetup();

                // For pure PlayMakerFSM-driven doors/vines (no C# Breakable/Lever/Gate component),
                // poke standard activation events if the FSM supports them and hasn't transitioned yet.
                if (val && breakable == null && lever == null && leverTk2d == null &&
                    pbi.GetComponent<UnlockablePropBase>() == null &&
                    pbi.GetComponent<HealthManager>() == null)
                {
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
        }

        private void ApplyContraptionAction(GameObject target, byte action)
        {
            if (action == SceneObjectAction.Break)
            {
                var breakable = target.GetComponent<Breakable>();
                if (breakable != null)
                {
                    if (!breakable.IsBroken)
                        breakable.BreakSelf();
                    return;
                }

                var breakObj = target.GetComponent<BreakableObject>();
                if (breakObj != null)
                {
                    ApplyBreakableObject(breakObj);
                    return;
                }

                var vine = target.GetComponent<BreakableInfectedVine>();
                if (vine != null)
                {
                    ApplyBreakableInfectedVine(vine);
                    return;
                }

                var pole = target.GetComponent<BreakablePole>();
                if (pole != null)
                {
                    pole.Hit(CreateSyntheticNailHit(target));
                    return;
                }

                var poleSimple = target.GetComponent<BreakablePoleSimple>();
                if (poleSimple != null)
                {
                    poleSimple.Hit(CreateSyntheticNailHit(target));
                    return;
                }
            }

            var lever = target.GetComponent<Lever>();
            if (lever != null)
            {
                lever.SetActivated(fromStart: false);
                return;
            }

            var leverTk2d = target.GetComponent<Lever_tk2d>();
            if (leverTk2d != null)
            {
                ActivateLeverTk2d(leverTk2d);
                return;
            }

            var activator = target.GetComponent<PersistentActivator>();
            if (activator != null)
            {
                activator.Activate();
                return;
            }

            var plate = target.GetComponent<PersistentPressurePlate>();
            if (plate != null)
            {
                ActivatePressurePlate(plate);
                return;
            }

            var unlockable = target.GetComponent<UnlockablePropBase>();
            if (unlockable != null)
            {
                unlockable.Open();
                return;
            }

            // Fallback: if the object has a Breakable even under non-Break action
            var fallbackBreakable = target.GetComponent<Breakable>();
            if (fallbackBreakable != null && !fallbackBreakable.IsBroken)
                fallbackBreakable.BreakSelf();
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

        private static void TryPokePersistentFsm(PersistentBoolItem pbi)
        {
            PlayMakerFSM? fsm = GameInterop.PersistentBoolFsm != null ? GameInterop.PersistentBoolFsm(pbi) : null;
            if (fsm == null || fsm.Fsm == null) return;

            // Structural FSM transition analysis: inspect actual outgoing transitions from ActiveState first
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
            return comp.GetComponent<PersistentBoolItem>();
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
            IndexComponents<UnlockablePropBase>(sceneName);
            IndexComponents<PersistentActivator>(sceneName);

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
