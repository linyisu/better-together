using System;
using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Bridge.Patches;
using BetterTogether.Native;
using UnityEngine;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Synchronizes ObjectPool-spawned Hornet skills, tools, silk projectiles, and impact VFX
    /// as pure-visual stripped ghosts (all damage/physics/FSM scripts removed on remote clients).
    ///
    /// Key design details:
    /// - Filters out audio-only prefabs (e.g. AudioEvent.SpawnAndPlayOneShot) that have no Renderer/ParticleSystem
    ///   so they never waste bandwidth, stall remote Instantiate, or consume VFX throttle budgets.
    /// - Defers LocalVfxSpawn emission to TickCollect() so callers (HeroController.Dash / ThrowTool / PlayMaker)
    ///   finish flipping `localScale.x`, rotating, and activating child sprites BEFORE we capture the initial pose.
    /// - Resolves unknown remote prefab names from Silksong's ObjectPool even if the local player hasn't cast that
    ///   skill/tool yet during this session.
    /// </summary>
    public sealed class VfxSyncBridge
    {
        private const int MaxLocalTracked = 32;
        private const int MaxRemoteGhosts = 32;
        private const float PerPrefabThrottleSec = 0.04f;

        private static readonly FieldInfo? PooledObjectsField =
            typeof(ObjectPool).GetField("pooledObjects", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly BridgeRuntime _runtime;
        private uint _nextInstanceId = 1;
        private float _lastTrackTime;

        private readonly Dictionary<string, GameObject?> _prefabCache = new Dictionary<string, GameObject?>(64);
        private readonly Dictionary<string, bool> _prefabIsVisual = new Dictionary<string, bool>(64);
        private readonly Dictionary<string, float> _lastSpawnByPrefab = new Dictionary<string, float>(32);
        private readonly List<PendingLocalSpawn> _pendingLocalSpawns = new List<PendingLocalSpawn>(16);
        private readonly List<TrackedLocalVfx> _localActive = new List<TrackedLocalVfx>(32);
        private readonly Dictionary<(uint playerId, uint instanceId), RemoteGhostVfx> _remoteGhosts =
            new Dictionary<(uint, uint), RemoteGhostVfx>(32);
        private readonly List<(uint, uint)> _expiredKeys = new List<(uint, uint)>(16);

        private struct PendingLocalSpawn
        {
            public string PrefabName;
            public GameObject Go;
            public float QueuedTime;
        }

        private sealed class TrackedLocalVfx
        {
            public uint InstanceId;
            public GameObject Go = null!;
            public Vector3 LastPos;
            public float LastRotZ;
            public float LastScaleX;
            public float SpawnTime;
        }

        private sealed class RemoteGhostVfx
        {
            public GameObject Go = null!;
            public float LastUpdated;
        }

        public VfxSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _pendingLocalSpawns.Clear();
            _localActive.Clear();
            _lastSpawnByPrefab.Clear();
            foreach (var kv in _remoteGhosts)
            {
                if (kv.Value.Go != null) UnityEngine.Object.Destroy(kv.Value.Go);
            }
            _remoteGhosts.Clear();
        }

        public void OnLocalPoolSpawn(GameObject prefab, GameObject spawned, Vector3 worldPosition, Quaternion worldRotation)
        {
            if (!_runtime.Session.IsActive || prefab == null || spawned == null) return;
            var hero = _runtime.PlayerSync.LocalHero;
            if (hero == null) return;

            string prefabName = prefab.name;
            if (string.IsNullOrEmpty(prefabName)) return;

            if (!_prefabCache.TryGetValue(prefabName, out var cached) || cached == null)
                _prefabCache[prefabName] = prefab;

            // Skip pure-audio or non-visual pooled objects (AudioEvent.SpawnAndPlayOneShot, logic markers, etc.)
            if (!IsVisualPrefab(prefabName, prefab))
                return;

            // Only replicate VFX/projectiles originating close to local Hornet.
            if ((worldPosition - hero.transform.position).sqrMagnitude > 49f) return;

            float now = Time.unscaledTime;
            if (_localActive.Count + _pendingLocalSpawns.Count >= MaxLocalTracked)
                return;
            if (_lastSpawnByPrefab.TryGetValue(prefabName, out float lastAt) && (now - lastAt) < PerPrefabThrottleSec)
                return;
            _lastSpawnByPrefab[prefabName] = now;

            // Defer capture to TickCollect so HeroController.Dash / ThrowTool / PlayMaker finishes
            // flipping localScale.x and setting rotation after ObjectPool.Spawn returns.
            _pendingLocalSpawns.Add(new PendingLocalSpawn
            {
                PrefabName = prefabName,
                Go = spawned,
                QueuedTime = now,
            });
        }

        public void TickCollect()
        {
            float now = Time.unscaledTime;

            // 1. Flush deferred spawns immediately with their final post-Spawn scale/rotation/position
            if (_pendingLocalSpawns.Count > 0)
            {
                if (_runtime.Session.IsActive)
                {
                    for (int i = 0; i < _pendingLocalSpawns.Count; i++)
                    {
                        var p = _pendingLocalSpawns[i];
                        if (p.Go == null || !p.Go.activeInHierarchy) continue;

                        uint id = _nextInstanceId++;
                        Transform tr = p.Go.transform;
                        Vector3 pos = tr.position;
                        Vector3 sc = tr.lossyScale;
                        float rotZ = tr.eulerAngles.z;

                        _localActive.Add(new TrackedLocalVfx
                        {
                            InstanceId = id,
                            Go = p.Go,
                            LastPos = pos,
                            LastRotZ = rotZ,
                            LastScaleX = sc.x,
                            SpawnTime = p.QueuedTime,
                        });

                        _runtime.EnqueueEvent(new BridgeEvent
                        {
                            Kind = BridgeEventKind.LocalVfxSpawn,
                            SceneId = _runtime.Session.CurrentSceneId,
                            InstanceId = id,
                            TextA = p.PrefabName,
                            FloatA = pos.x,
                            FloatB = pos.y,
                            FloatC = rotZ,
                            FloatD = sc.x,
                            FloatE = sc.y,
                        });
                    }
                }
                _pendingLocalSpawns.Clear();
            }

            // 2. Expire orphaned remote ghosts
            _expiredKeys.Clear();
            foreach (var kv in _remoteGhosts)
            {
                if (kv.Value.Go == null || now - kv.Value.LastUpdated > 5.0f)
                    _expiredKeys.Add(kv.Key);
            }
            for (int i = 0; i < _expiredKeys.Count; i++)
            {
                var k = _expiredKeys[i];
                if (_remoteGhosts.TryGetValue(k, out var g) && g.Go != null)
                    UnityEngine.Object.Destroy(g.Go);
                _remoteGhosts.Remove(k);
            }

            // 3. Stream movement/rotation/flip updates for live local projectiles & VFX at 25 Hz
            if (!_runtime.Session.IsActive || _localActive.Count == 0) return;
            if (now - _lastTrackTime < 0.04f) return;
            _lastTrackTime = now;

            for (int i = _localActive.Count - 1; i >= 0; i--)
            {
                var entry = _localActive[i];
                bool dead = entry.Go == null || !entry.Go.activeInHierarchy || (now - entry.SpawnTime > 6.0f);
                if (dead)
                {
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalVfxDespawn,
                        SceneId = _runtime.Session.CurrentSceneId,
                        InstanceId = entry.InstanceId,
                    });
                    _localActive.RemoveAt(i);
                    continue;
                }

                Transform tr = entry.Go!.transform;
                Vector3 pos = tr.position;
                float rotZ = tr.eulerAngles.z;
                float scaleX = tr.lossyScale.x;
                bool changed = (pos - entry.LastPos).sqrMagnitude > 0.0025f
                    || Mathf.Abs(Mathf.DeltaAngle(rotZ, entry.LastRotZ)) > 2.0f
                    || Mathf.Abs(scaleX - entry.LastScaleX) > 0.05f;
                if (changed)
                {
                    entry.LastPos = pos;
                    entry.LastRotZ = rotZ;
                    entry.LastScaleX = scaleX;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalVfxMove,
                        SceneId = _runtime.Session.CurrentSceneId,
                        InstanceId = entry.InstanceId,
                        FloatA = pos.x,
                        FloatB = pos.y,
                        FloatC = rotZ,
                        FloatD = scaleX,
                    });
                }
            }
        }

        public void HandleRemoteSpawn(uint playerId, uint sceneId, uint instanceId, string prefabName,
            float x, float y, float rotZ, float scaleX, float scaleY)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            if (_remoteGhosts.Count >= MaxRemoteGhosts) return;

            GameObject? prefab = ResolvePrefabByName(prefabName);
            if (prefab == null) return;

            var key = (playerId, instanceId);
            if (_remoteGhosts.TryGetValue(key, out var existing) && existing.Go != null)
                UnityEngine.Object.Destroy(existing.Go);

            var localHero = _runtime.PlayerSync.LocalHero;
            float z = localHero != null ? localHero.transform.position.z : prefab.transform.position.z;

            // Instantiate under an inactive staging parent with ObjectPoolVfxPatch suppressed so
            // stripped gameplay scripts (PlayMakerFSM / Enemy / Projectile Awake) NEVER run or ping-pong back!
            bool prevSuppress = ObjectPoolVfxPatch.Suppress;
            ObjectPoolVfxPatch.Suppress = true;
            GameObject? ghost = null;
            var staging = new GameObject("_BT_VfxStaging");
            staging.SetActive(false);
            try
            {
                ghost = UnityEngine.Object.Instantiate(prefab, staging.transform);
                ghost.name = $"BT_VfxGhost_{playerId}_{instanceId}";
                StripGhostComponentsImmediate(ghost);
                ghost.transform.SetParent(null, false);
                ghost.transform.position = new Vector3(x, y, z);
                ghost.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
                ghost.transform.localScale = new Vector3(
                    Mathf.Abs(scaleX) > 0.001f ? scaleX : 1f,
                    Mathf.Abs(scaleY) > 0.001f ? scaleY : 1f,
                    1f);
                ghost.SetActive(true);
                EnsureGhostVisualsActive(ghost);
            }
            finally
            {
                UnityEngine.Object.Destroy(staging);
                ObjectPoolVfxPatch.Suppress = prevSuppress;
            }

            if (ghost == null) return;
            _remoteGhosts[key] = new RemoteGhostVfx
            {
                Go = ghost,
                LastUpdated = Time.unscaledTime,
            };
        }

        public void HandleRemoteMove(uint playerId, uint sceneId, uint instanceId, float x, float y, float rotZ, float scaleX)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            if (!_remoteGhosts.TryGetValue((playerId, instanceId), out var ghost) || ghost.Go == null) return;
            ghost.Go.transform.position = new Vector3(x, y, ghost.Go.transform.position.z);
            ghost.Go.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
            var sc = ghost.Go.transform.localScale;
            ghost.Go.transform.localScale = new Vector3(scaleX, sc.y, sc.z);
            ghost.LastUpdated = Time.unscaledTime;
        }

        public void HandleRemoteDespawn(uint playerId, uint instanceId)
        {
            var key = (playerId, instanceId);
            if (_remoteGhosts.TryGetValue(key, out var ghost))
            {
                if (ghost.Go != null) UnityEngine.Object.Destroy(ghost.Go);
                _remoteGhosts.Remove(key);
            }
        }

        private bool IsVisualPrefab(string prefabName, GameObject prefab)
        {
            if (_prefabIsVisual.TryGetValue(prefabName, out bool isVisual))
                return isVisual;

            isVisual = prefab.GetComponentInChildren<Renderer>(true) != null
                || prefab.GetComponentInChildren<ParticleSystem>(true) != null;
            _prefabIsVisual[prefabName] = isVisual;
            return isVisual;
        }

        private GameObject? ResolvePrefabByName(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return null;
            if (_prefabCache.TryGetValue(prefabName, out GameObject? cached))
                return cached;

            GameObject? found = null;
            try
            {
                // 1. Search ObjectPool's startupPools & pooledObjects (already loaded in memory for hero skills/tools)
                var pool = ObjectPool.instance;
                if (pool != null)
                {
                    if (pool.startupPools != null)
                    {
                        for (int i = 0; i < pool.startupPools.Length; i++)
                        {
                            var p = pool.startupPools[i]?.prefab;
                            if (p != null && p.name == prefabName)
                            {
                                found = p;
                                break;
                            }
                        }
                    }

                    if (found == null && PooledObjectsField != null &&
                        PooledObjectsField.GetValue(pool) is Dictionary<GameObject, List<GameObject>> dict)
                    {
                        foreach (var key in dict.Keys)
                        {
                            if (key != null && key.name == prefabName)
                            {
                                found = key;
                                break;
                            }
                        }
                    }
                }

                // 2. Fallback: loaded prefab GameObjects (only runs once per unseen prefab name)
                if (found == null)
                {
                    var all = Resources.FindObjectsOfTypeAll<GameObject>();
                    for (int i = 0; i < all.Length; i++)
                    {
                        var go = all[i];
                        if (go == null || go.name != prefabName) continue;
                        if (go.scene.IsValid()) continue; // prefer prefab asset over live scene instance
                        found = go;
                        break;
                    }
                }
            }
            catch { }

            _prefabCache[prefabName] = found;
            return found;
        }

        /// <summary>
        /// Handles script-driven VFX prefabs like DashEffect whose children are all disabled by default
        /// until their MonoBehaviour.Play() activates them (which was stripped on the ghost).
        /// </summary>
        private static void EnsureGhostVisualsActive(GameObject ghost)
        {
            var renderers = ghost.GetComponentsInChildren<Renderer>(false);
            if (renderers.Length > 0) return;

            var particles = ghost.GetComponentsInChildren<ParticleSystem>(false);
            if (particles.Length > 0) return;

            // Activate primary child tk2dSpriteAnimator(s) (e.g. DashEffect's heroDashPuff)
            var anims = ghost.GetComponentsInChildren<tk2dSpriteAnimator>(true);
            for (int i = 0; i < anims.Length; i++)
            {
                var anim = anims[i];
                if (anim == null) continue;
                ActivateChainToRoot(anim.transform, ghost.transform);
                var clip = anim.DefaultClip ?? (anim.Library != null && anim.Library.clips != null && anim.Library.clips.Length > 0 ? anim.Library.clips[0] : null);
                if (clip != null)
                    anim.PlayFromFrame(clip, 0);
            }

            // Activate a primary non-biome-alternate ParticleSystem child if present (e.g. dashDust)
            var allParticles = ghost.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < allParticles.Length; i++)
            {
                var ps = allParticles[i];
                if (ps == null) continue;
                string n = ps.gameObject.name;
                if (n.IndexOf("Grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Bone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }
                ActivateChainToRoot(ps.transform, ghost.transform);
                ps.Play(true);
                break;
            }
        }

        private static void ActivateChainToRoot(Transform leaf, Transform root)
        {
            Transform? cur = leaf;
            while (cur != null && cur != root)
            {
                if (!cur.gameObject.activeSelf) cur.gameObject.SetActive(true);
                cur = cur.parent;
            }
        }

        private static void StripGhostComponentsImmediate(GameObject root)
        {
            foreach (var col in root.GetComponentsInChildren<Collider2D>(true)) UnityEngine.Object.DestroyImmediate(col);
            foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true)) UnityEngine.Object.DestroyImmediate(rb);
            foreach (var audio in root.GetComponentsInChildren<AudioSource>(true)) UnityEngine.Object.DestroyImmediate(audio);
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.StartsWith("tk2d", StringComparison.Ordinal)) continue;
                UnityEngine.Object.DestroyImmediate(mb);
            }
        }
    }
}
