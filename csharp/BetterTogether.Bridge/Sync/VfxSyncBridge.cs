using System;
using System.Collections.Generic;
using BetterTogether.Bridge.Patches;
using BetterTogether.Native;
using UnityEngine;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Synchronizes detached ObjectPool-spawned Hornet skills, tools, silk projectiles, and impact VFX
    /// as pure-visual stripped ghosts (all damage/physics/FSM scripts removed on remote clients).
    /// </summary>
    public sealed class VfxSyncBridge
    {
        private const int MaxLocalTracked = 24;
        private const int MaxRemoteGhosts = 24;
        private const float MinSpawnIntervalSec = 0.05f;

        private readonly BridgeRuntime _runtime;
        private uint _nextInstanceId = 1;
        private float _lastTrackTime;
        private float _lastLocalSpawnEmitTime;

        private readonly Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>(64);
        private readonly List<TrackedLocalVfx> _localActive = new List<TrackedLocalVfx>(32);
        private readonly Dictionary<(uint playerId, uint instanceId), RemoteGhostVfx> _remoteGhosts =
            new Dictionary<(uint, uint), RemoteGhostVfx>(32);
        private readonly List<(uint, uint)> _expiredKeys = new List<(uint, uint)>(16);

        private sealed class TrackedLocalVfx
        {
            public uint InstanceId;
            public GameObject Go = null!;
            public Vector3 LastPos;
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
            _localActive.Clear();
            foreach (var kv in _remoteGhosts)
            {
                if (kv.Value.Go != null) UnityEngine.Object.Destroy(kv.Value.Go);
            }
            _remoteGhosts.Clear();
        }

        public void OnLocalPoolSpawn(GameObject prefab, GameObject spawned, Vector3 position, Quaternion rotation)
        {
            if (!_runtime.Session.IsActive || prefab == null || spawned == null) return;
            var hero = _runtime.PlayerSync.LocalHero;
            if (hero == null) return;

            string prefabName = prefab.name;
            if (string.IsNullOrEmpty(prefabName)) return;
            if (!_prefabCache.ContainsKey(prefabName))
                _prefabCache[prefabName] = prefab;

            // Only replicate VFX/projectiles originating close to local Hornet (tightened radius + rate cap
            // so ambient biome particles/pollen/dust cannot flood TCP or trigger remote Instantiate storms).
            if ((position - hero.transform.position).sqrMagnitude > 36f) return;
            float now = Time.unscaledTime;
            if (_localActive.Count >= MaxLocalTracked || (now - _lastLocalSpawnEmitTime) < MinSpawnIntervalSec)
                return;
            _lastLocalSpawnEmitTime = now;

            uint id = _nextInstanceId++;
            Vector3 sc = spawned.transform.localScale;
            float rotZ = rotation.eulerAngles.z;

            _localActive.Add(new TrackedLocalVfx
            {
                InstanceId = id,
                Go = spawned,
                LastPos = position,
                SpawnTime = now,
            });

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalVfxSpawn,
                SceneId = _runtime.Session.CurrentSceneId,
                InstanceId = id,
                TextA = prefabName,
                FloatA = position.x,
                FloatB = position.y,
                FloatC = rotZ,
                FloatD = sc.x,
                FloatE = sc.y,
            });
        }

        public void TickCollect()
        {
            float now = Time.unscaledTime;

            // Expire orphaned remote ghosts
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

            if (!_runtime.Session.IsActive || _localActive.Count == 0) return;
            if (now - _lastTrackTime < 0.04f) return; // 25 Hz tracking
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

                Vector3 pos = entry.Go!.transform.position;
                if ((pos - entry.LastPos).sqrMagnitude > 0.0025f)
                {
                    entry.LastPos = pos;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalVfxMove,
                        SceneId = _runtime.Session.CurrentSceneId,
                        InstanceId = entry.InstanceId,
                        FloatA = pos.x,
                        FloatB = pos.y,
                        FloatC = entry.Go.transform.eulerAngles.z,
                        FloatD = entry.Go.transform.localScale.x,
                    });
                }
            }
        }

        public void HandleRemoteSpawn(uint playerId, uint sceneId, uint instanceId, string prefabName,
            float x, float y, float rotZ, float scaleX, float scaleY)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            if (_remoteGhosts.Count >= MaxRemoteGhosts) return;
            if (!_prefabCache.TryGetValue(prefabName, out GameObject? prefab) || prefab == null)
                return;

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
                ghost.transform.localScale = new Vector3(scaleX, scaleY, 1f);
                ghost.SetActive(true);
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
