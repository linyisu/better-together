using System;
using System.Collections.Generic;
using BetterTogether.Bridge.Interop;
using BetterTogether.Bridge.Patches;
using BetterTogether.Native;
using UnityEngine;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Synchronizes Hornet's ObjectPool-spawned thrown tools (Straight Pin, Threefold Pin, Longpin,
    /// Tacks, Sting Shards, Boomerangs, Cogflies, Silk Snare), silk projectiles, movement VFX
    /// (Dash Puff, parent-attached Faydown Cloak Double Jump wings), and detached Harpoon Needle + Thread.
    /// </summary>
    public sealed class VfxSyncBridge
    {
        public const uint HarpoonReservedInstanceId = 0xFFFFFFF0u;
        private const string HeroAttachedPrefix = "@hero:";
        private const string HarpoonSpecialPrefab = "@harpoon";

        private const int MaxLocalTracked = 64;
        private const int MaxRemoteGhosts = 64;
        private const int MaxSameFrameBurstPerPrefab = 8;
        private const float PerPrefabBurstWindowSec = 0.03f;
        private const float MaxLocalTrapLifetimeSec = 30.0f;
        private const float OrphanGhostSafetyTimeoutSec = 35.0f;

        private struct PrefabBurstTracker
        {
            public int LastFrame;
            public int CountInWindow;
            public float WindowStartTime;
        }

        private struct PendingLocalSpawn
        {
            public string WirePrefabName;
            public GameObject Go;
            public bool AttachedToHero;
            public float QueuedTime;
        }

        private sealed class TrackedLocalVfx
        {
            public uint InstanceId;
            public GameObject Go = null!;
            public bool AttachedToHero;
            public Vector3 LastPos;
            public float LastRotZ;
            public float LastScaleX;
            public float SpawnTime;
        }

        private sealed class RemoteGhostVfx
        {
            public uint OwnerPlayerId;
            public GameObject Go = null!;
            public LineRenderer? HarpoonThreadLine;
            public bool AttachedToAvatar;
            public float SpawnedAt;
        }

        private readonly BridgeRuntime _runtime;
        private static Material? _cachedSilkThreadMat;
        private uint _nextInstanceId = 1;
        private float _lastTrackTime;
        private GameObject? _stagingRoot;

        private readonly Dictionary<string, GameObject?> _prefabCache = new Dictionary<string, GameObject?>(64);
        private readonly Dictionary<string, bool> _prefabIsVisual = new Dictionary<string, bool>(64);
        private readonly Dictionary<string, PrefabBurstTracker> _burstByPrefab = new Dictionary<string, PrefabBurstTracker>(32);
        private readonly List<PendingLocalSpawn> _pendingLocalSpawns = new List<PendingLocalSpawn>(16);
        private readonly List<TrackedLocalVfx> _localActive = new List<TrackedLocalVfx>(64);
        private readonly Dictionary<(uint playerId, uint instanceId), RemoteGhostVfx> _remoteGhosts =
            new Dictionary<(uint, uint), RemoteGhostVfx>(64);
        private readonly List<(uint, uint)> _expiredKeys = new List<(uint, uint)>(16);

        private bool _localHarpoonActive;
        private Vector3 _lastHarpoonPos;
        private float _lastHarpoonRotZ;

        public VfxSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _pendingLocalSpawns.Clear();
            _localActive.Clear();
            _burstByPrefab.Clear();
            _localHarpoonActive = false;
            foreach (var kv in _remoteGhosts)
            {
                if (kv.Value.Go != null) UnityEngine.Object.Destroy(kv.Value.Go);
            }
            _remoteGhosts.Clear();
            if (_stagingRoot != null)
            {
                UnityEngine.Object.Destroy(_stagingRoot);
                _stagingRoot = null;
            }
        }

        public void OnLocalPoolSpawn(GameObject prefab, GameObject spawned, bool attachedToHero)
        {
            if (!_runtime.Session.IsActive || prefab == null || spawned == null) return;
            var hero = _runtime.PlayerSync.LocalHero;
            if (hero == null) return;

            string prefabName = prefab.name;
            if (string.IsNullOrEmpty(prefabName)) return;

            if (!_prefabCache.TryGetValue(prefabName, out var cached) || cached == null)
                _prefabCache[prefabName] = prefab;

            if (!IsVisualPrefab(prefabName, prefab))
                return;

            if (_localActive.Count + _pendingLocalSpawns.Count >= MaxLocalTracked)
                return;

            // Allow multi-projectile bursts in the same frame/window (e.g. Threefold Pin = 3, Tacks = 4-6)
            float now = Time.unscaledTime;
            int fc = Time.frameCount;
            if (_burstByPrefab.TryGetValue(prefabName, out var burst))
            {
                if (fc != burst.LastFrame && (now - burst.WindowStartTime) >= PerPrefabBurstWindowSec)
                {
                    burst.LastFrame = fc;
                    burst.WindowStartTime = now;
                    burst.CountInWindow = 1;
                }
                else
                {
                    if (burst.CountInWindow >= MaxSameFrameBurstPerPrefab)
                        return;
                    burst.CountInWindow++;
                }
            }
            else
            {
                burst = new PrefabBurstTracker { LastFrame = fc, CountInWindow = 1, WindowStartTime = now };
            }
            _burstByPrefab[prefabName] = burst;

            _pendingLocalSpawns.Add(new PendingLocalSpawn
            {
                WirePrefabName = attachedToHero ? (HeroAttachedPrefix + prefabName) : prefabName,
                Go = spawned,
                AttachedToHero = attachedToHero,
                QueuedTime = now,
            });
        }

        public void UpdateDetachedHarpoon(Transform? harpoonNeedle, Transform? heroRoot)
        {
            if (!_runtime.Session.IsActive || heroRoot == null)
                return;

            bool isDetachedActive = harpoonNeedle != null &&
                                    harpoonNeedle.gameObject.activeInHierarchy &&
                                    !harpoonNeedle.IsChildOf(heroRoot);

            if (!isDetachedActive)
            {
                if (_localHarpoonActive)
                {
                    _localHarpoonActive = false;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalVfxDespawn,
                        SceneId = _runtime.Session.CurrentSceneId,
                        InstanceId = HarpoonReservedInstanceId,
                    });
                }
                return;
            }

            Vector3 pos = harpoonNeedle!.position;
            float rotZ = harpoonNeedle.eulerAngles.z;
            Vector3 sc = harpoonNeedle.lossyScale;

            if (!_localHarpoonActive)
            {
                _localHarpoonActive = true;
                _lastHarpoonPos = pos;
                _lastHarpoonRotZ = rotZ;
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalVfxSpawn,
                    SceneId = _runtime.Session.CurrentSceneId,
                    InstanceId = HarpoonReservedInstanceId,
                    TextA = HarpoonSpecialPrefab,
                    FloatA = pos.x,
                    FloatB = pos.y,
                    FloatC = rotZ,
                    FloatD = sc.x,
                    FloatE = sc.y,
                });
            }
            else if ((pos - _lastHarpoonPos).sqrMagnitude > 0.001f || Mathf.Abs(Mathf.DeltaAngle(rotZ, _lastHarpoonRotZ)) > 1.5f)
            {
                _lastHarpoonPos = pos;
                _lastHarpoonRotZ = rotZ;
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalVfxMove,
                    SceneId = _runtime.Session.CurrentSceneId,
                    InstanceId = HarpoonReservedInstanceId,
                    FloatA = pos.x,
                    FloatB = pos.y,
                    FloatC = rotZ,
                    FloatD = sc.x,
                });
            }
        }

        public void TickCollect()
        {
            float now = Time.unscaledTime;
            var hero = _runtime.PlayerSync.LocalHero;

            // 1. Flush deferred spawns with final post-Spawn scale/rotation/position
            if (_pendingLocalSpawns.Count > 0)
            {
                if (_runtime.Session.IsActive)
                {
                    for (int i = 0; i < _pendingLocalSpawns.Count; i++)
                    {
                        var p = _pendingLocalSpawns[i];
                        if (p.Go == null || !p.Go.activeInHierarchy) continue;

                        uint id = _nextInstanceId++;
                        if (id >= HarpoonReservedInstanceId)
                        {
                            _nextInstanceId = 1;
                            id = 1;
                        }

                        Transform tr = p.Go.transform;
                        bool stillAttached = p.AttachedToHero && hero != null && tr.IsChildOf(hero.transform);
                        Vector3 pos = stillAttached ? (tr.position - hero!.transform.position) : tr.position;
                        Vector3 sc = stillAttached ? tr.localScale : tr.lossyScale;
                        float rotZ = tr.eulerAngles.z;

                        string wireName = p.WirePrefabName;
                        if (p.AttachedToHero && !stillAttached && wireName.StartsWith(HeroAttachedPrefix, StringComparison.Ordinal))
                            wireName = wireName.Substring(HeroAttachedPrefix.Length);

                        _localActive.Add(new TrackedLocalVfx
                        {
                            InstanceId = id,
                            Go = p.Go,
                            AttachedToHero = stillAttached,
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
                            TextA = wireName,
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

            // 2. Maintain harpoon thread lines & expire orphaned remote ghosts
            _expiredKeys.Clear();
            foreach (var kv in _remoteGhosts)
            {
                var g = kv.Value;
                if (g.Go == null || (now - g.SpawnedAt) > OrphanGhostSafetyTimeoutSec)
                {
                    _expiredKeys.Add(kv.Key);
                    continue;
                }

                if (g.HarpoonThreadLine != null &&
                    _runtime.Session.RemotePeers.TryGetValue(g.OwnerPlayerId, out var ownerPeer) &&
                    ownerPeer.Avatar != null && ownerPeer.Avatar.IsVisible)
                {
                    g.HarpoonThreadLine.SetPosition(0, ownerPeer.Avatar.transform.position);
                    g.HarpoonThreadLine.SetPosition(1, g.Go.transform.position);
                }
            }
            for (int i = 0; i < _expiredKeys.Count; i++)
            {
                var k = _expiredKeys[i];
                if (_remoteGhosts.TryGetValue(k, out var g) && g.Go != null)
                    UnityEngine.Object.Destroy(g.Go);
                _remoteGhosts.Remove(k);
            }

            // 3. Stream movement/rotation/flip updates for live local projectiles & traps at 25 Hz
            if (!_runtime.Session.IsActive || _localActive.Count == 0) return;
            if (now - _lastTrackTime < 0.04f) return;
            _lastTrackTime = now;

            for (int i = _localActive.Count - 1; i >= 0; i--)
            {
                var entry = _localActive[i];
                bool dead = entry.Go == null || !entry.Go.activeInHierarchy || (now - entry.SpawnTime > MaxLocalTrapLifetimeSec);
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

                if (entry.AttachedToHero)
                    continue; // Parented directly to RemotePlayerAvatar on peers — moves automatically!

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
            if (sceneId != _runtime.Session.CurrentSceneId || string.IsNullOrEmpty(prefabName)) return;
            if (_remoteGhosts.Count >= MaxRemoteGhosts) return;

            var key = (playerId, instanceId);
            if (_remoteGhosts.TryGetValue(key, out var existing) && existing.Go != null)
                UnityEngine.Object.Destroy(existing.Go);

            if (string.Equals(prefabName, HarpoonSpecialPrefab, StringComparison.Ordinal))
            {
                SpawnRemoteHarpoonGhost(playerId, key, x, y, rotZ, scaleX, scaleY);
                return;
            }

            bool attachToAvatar = false;
            string actualPrefabName = prefabName;
            if (prefabName.StartsWith(HeroAttachedPrefix, StringComparison.Ordinal))
            {
                attachToAvatar = true;
                actualPrefabName = prefabName.Substring(HeroAttachedPrefix.Length);
            }

            GameObject? prefab = ResolvePrefabByName(actualPrefabName);
            if (prefab == null) return;

            var localHero = _runtime.PlayerSync.LocalHero;
            float z = localHero != null ? localHero.transform.position.z : prefab.transform.position.z;

            RemotePlayerAvatar? ownerAvatar = null;
            if (attachToAvatar && _runtime.Session.RemotePeers.TryGetValue(playerId, out var peer))
                ownerAvatar = peer.Avatar;

            EnsureStagingRoot();

            bool prevSuppress = ObjectPoolVfxPatch.Suppress;
            ObjectPoolVfxPatch.Suppress = true;
            GameObject? ghost = null;
            try
            {
                ghost = UnityEngine.Object.Instantiate(prefab, _stagingRoot!.transform);
                ghost.name = $"BT_VfxGhost_{playerId}_{instanceId}";
                StripGhostComponentsImmediate(ghost);

                if (attachToAvatar && ownerAvatar != null)
                {
                    ghost.transform.SetParent(ownerAvatar.transform, false);
                    ghost.transform.localPosition = new Vector3(x, y, -0.002f);
                    ghost.transform.localRotation = Quaternion.Euler(0f, 0f, rotZ);
                    ghost.transform.localScale = new Vector3(
                        Mathf.Abs(scaleX) > 0.001f ? scaleX : 1f,
                        Mathf.Abs(scaleY) > 0.001f ? scaleY : 1f,
                        1f);
                }
                else
                {
                    attachToAvatar = false;
                    ghost.transform.SetParent(null, false);
                    ghost.transform.position = new Vector3(x, y, z);
                    ghost.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
                    ghost.transform.localScale = new Vector3(
                        Mathf.Abs(scaleX) > 0.001f ? scaleX : 1f,
                        Mathf.Abs(scaleY) > 0.001f ? scaleY : 1f,
                        1f);
                }

                ghost.SetActive(true);
                EnsureGhostVisualsActive(ghost);
            }
            finally
            {
                ObjectPoolVfxPatch.Suppress = prevSuppress;
            }

            if (ghost == null) return;
            _remoteGhosts[key] = new RemoteGhostVfx
            {
                OwnerPlayerId = playerId,
                Go = ghost,
                AttachedToAvatar = attachToAvatar,
                SpawnedAt = Time.unscaledTime,
            };
        }

        private void SpawnRemoteHarpoonGhost(
            uint playerId,
            (uint, uint) key,
            float x,
            float y,
            float rotZ,
            float scaleX,
            float scaleY)
        {
            var localHero = _runtime.PlayerSync.LocalHero;
            float z = localHero != null ? localHero.transform.position.z : 0.004f;
            Transform? needleTemplate = _runtime.PlayerSync.LocalHarpoonNeedleTemplate;

            EnsureStagingRoot();
            GameObject ghost;
            bool prevSuppress = ObjectPoolVfxPatch.Suppress;
            ObjectPoolVfxPatch.Suppress = true;
            try
            {
                if (needleTemplate != null)
                {
                    ghost = UnityEngine.Object.Instantiate(needleTemplate.gameObject, _stagingRoot!.transform);
                    StripGhostComponentsImmediate(ghost);
                }
                else
                {
                    ghost = new GameObject();
                }

                ghost.name = $"BT_HarpoonGhost_{playerId}";
                ghost.transform.SetParent(null, false);
                ghost.transform.position = new Vector3(x, y, z);
                ghost.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
                ghost.transform.localScale = new Vector3(
                    Mathf.Abs(scaleX) > 0.001f ? scaleX : 1f,
                    Mathf.Abs(scaleY) > 0.001f ? scaleY : 1f,
                    1f);

                // Attach clean silk thread LineRenderer linking remote Hornet to the harpoon tip
                var lr = ghost.GetComponent<LineRenderer>() ?? ghost.AddComponent<LineRenderer>();
                lr.useWorldSpace = true;
                lr.positionCount = 2;
                lr.startWidth = 0.045f;
                lr.endWidth = 0.035f;
                if (_cachedSilkThreadMat == null)
                {
                    Shader? sh = Shader.Find("Sprites/Default");
                    if (sh != null)
                        _cachedSilkThreadMat = new Material(sh);
                }
                if (_cachedSilkThreadMat != null)
                    lr.sharedMaterial = _cachedSilkThreadMat;
                Color silkColor = new Color(0.96f, 0.97f, 1.0f, 0.85f);
                lr.startColor = silkColor;
                lr.endColor = silkColor;
                Vector3 origin = new Vector3(x, y, z);
                if (_runtime.Session.RemotePeers.TryGetValue(playerId, out var peer) && peer.Avatar != null)
                    origin = peer.Avatar.transform.position;
                lr.SetPosition(0, origin);
                lr.SetPosition(1, new Vector3(x, y, z));

                ghost.SetActive(true);
                EnsureGhostVisualsActive(ghost);

                _remoteGhosts[key] = new RemoteGhostVfx
                {
                    OwnerPlayerId = playerId,
                    Go = ghost,
                    HarpoonThreadLine = lr,
                    AttachedToAvatar = false,
                    SpawnedAt = Time.unscaledTime,
                };
            }
            finally
            {
                ObjectPoolVfxPatch.Suppress = prevSuppress;
            }
        }

        public void HandleRemoteMove(uint playerId, uint sceneId, uint instanceId, float x, float y, float rotZ, float scaleX)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            if (!_remoteGhosts.TryGetValue((playerId, instanceId), out var ghost) || ghost.Go == null) return;
            if (ghost.AttachedToAvatar) return;

            ghost.Go.transform.position = new Vector3(x, y, ghost.Go.transform.position.z);
            ghost.Go.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
            var sc = ghost.Go.transform.localScale;
            ghost.Go.transform.localScale = new Vector3(Mathf.Abs(scaleX) > 0.001f ? scaleX : sc.x, sc.y, sc.z);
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

        private void EnsureStagingRoot()
        {
            if (_stagingRoot == null)
            {
                _stagingRoot = new GameObject("_BT_VfxStaging");
                _stagingRoot.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_stagingRoot);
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

                    if (found == null && GameInterop.ObjectPoolPooledObjects != null &&
                        GameInterop.ObjectPoolPooledObjects(pool) is Dictionary<GameObject, List<GameObject>> dict)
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

                if (found == null)
                {
                    var all = Resources.FindObjectsOfTypeAll<GameObject>();
                    for (int i = 0; i < all.Length; i++)
                    {
                        var go = all[i];
                        if (go == null || go.name != prefabName) continue;
                        if (go.scene.IsValid()) continue;
                        found = go;
                        break;
                    }
                }
            }
            catch { }

            _prefabCache[prefabName] = found;
            return found;
        }

        private static void EnsureGhostVisualsActive(GameObject ghost)
        {
            var renderers = ghost.GetComponentsInChildren<Renderer>(false);
            if (renderers.Length > 0) return;

            var particles = ghost.GetComponentsInChildren<ParticleSystem>(false);
            if (particles.Length > 0) return;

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

            var allParticles = ghost.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < allParticles.Length; i++)
            {
                var ps = allParticles[i];
                if (ps == null) continue;
                ActivateChainToRoot(ps.transform, ghost.transform);
                ps.Play(true);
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
