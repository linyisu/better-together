using System;
using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Native;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Synchronizes distance-attenuated remote teammate SFX and compass-free real-time Quick/Wide Map
    /// teammate markers (colored Hornet icon + mini name label) using Silksong's native `GameMap.GetMapPosition`.
    /// </summary>
    public sealed class AudioAndMapBridge
    {
        private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly FieldInfo? GameMapCompassIconField = typeof(GameMap).GetField("compassIcon", AnyInstance);
        private static readonly FieldInfo? GameMapCurrentSceneField = typeof(GameMap).GetField("currentScene", AnyInstance);
        private static readonly FieldInfo? GameMapCurrentSceneObjField = typeof(GameMap).GetField("currentSceneObj", AnyInstance);
        private static readonly FieldInfo? GameMapCurrentScenePosField = typeof(GameMap).GetField("currentScenePos", AnyInstance);
        private static readonly FieldInfo? GameMapCurrentSceneSizeField = typeof(GameMap).GetField("currentSceneSize", AnyInstance);
        private static readonly MethodInfo? GameMapGetMapPositionMethod = typeof(GameMap).GetMethod(
            "GetMapPosition",
            AnyInstance,
            null,
            new[] { typeof(Vector2), typeof(GameMapScene), typeof(GameObject), typeof(Vector2), typeof(Vector2) },
            null);

        private sealed class MapPinEntry
        {
            public GameObject Root = null!;
            public SpriteRenderer? IconRenderer;
            public TextMesh? LabelMesh;
            public string LastLabel = string.Empty;
            public Color LastColor;
        }

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<string, AudioClip> _clipCache = new Dictionary<string, AudioClip>(64);
        private readonly Dictionary<uint, MapPinEntry> _pins = new Dictionary<uint, MapPinEntry>(8);

        private float _lastAudioSent;
        private float _lastMapSent;
        private Vector2 _lastSentMapPos = new Vector2(float.NaN, float.NaN);
        private string _lastMapSceneName = string.Empty;
        private bool _isMapOpen;
        private GameObject? _compassTemplateRef;

        public bool IsMapOpen => _isMapOpen;

        public AudioAndMapBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void SetMapOpen(bool open)
        {
            _isMapOpen = open;
            if (!open)
            {
                foreach (var kv in _pins)
                {
                    if (kv.Value.Root != null && kv.Value.Root.activeSelf)
                        kv.Value.Root.SetActive(false);
                }
            }
        }

        public void Reset()
        {
            foreach (var kv in _pins)
            {
                if (kv.Value.Root != null) UnityEngine.Object.Destroy(kv.Value.Root);
            }
            _pins.Clear();
            _lastSentMapPos = new Vector2(float.NaN, float.NaN);
            _lastMapSceneName = string.Empty;
            _isMapOpen = false;
        }

        public void RemovePeer(uint playerId)
        {
            if (_pins.TryGetValue(playerId, out var entry))
            {
                if (entry.Root != null) UnityEngine.Object.Destroy(entry.Root);
                _pins.Remove(playerId);
            }
        }

        public void OnLocalHeroAudio(AudioClip clip, Vector3 pos, float volume, float pitch)
        {
            if (!_runtime.Session.IsActive || !_runtime.Config.EnableRemoteAudio.Value || clip == null) return;
            float now = Time.unscaledTime;
            if (now - _lastAudioSent < 0.045f) return;
            _lastAudioSent = now;

            string name = clip.name;
            if (string.IsNullOrEmpty(name)) return;
            if (!_clipCache.ContainsKey(name)) _clipCache[name] = clip;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerAudio,
                SceneId = _runtime.Session.CurrentSceneId,
                TextA = name,
                FloatA = pos.x,
                FloatB = pos.y,
                FloatC = volume,
                FloatD = pitch,
            });
        }

        public void HandleRemoteAudio(uint playerId, uint sceneId, string clipName, float x, float y, float volume, float pitch)
        {
            if (!_runtime.Config.EnableRemoteAudio.Value || sceneId != _runtime.Session.CurrentSceneId) return;
            if (string.IsNullOrEmpty(clipName)) return;

            if (!_clipCache.TryGetValue(clipName, out var clip) || clip == null)
                return;

            var hero = _runtime.PlayerSync.LocalHero;
            float dist = hero != null ? Vector2.Distance(hero.transform.position, new Vector2(x, y)) : 0f;
            float atten = Mathf.Clamp01(1f - dist / 26f);
            if (atten <= 0.02f) return;

            AudioSource.PlayClipAtPoint(clip, new Vector3(x, y, 0f), Mathf.Clamp01(volume * atten * 0.7f));
        }

        public void HandleRemoteMapPos(uint playerId, float x, float y)
        {
            if (_runtime.Session.RemotePeers.TryGetValue(playerId, out var peer))
            {
                peer.MapX = x;
                peer.MapY = y;
                peer.HasMapPos = true;
            }
        }

        public void TickCollect()
        {
            if (!_runtime.Session.IsActive || !_runtime.Config.EnableMapIcons.Value) return;
            float now = Time.unscaledTime;
            if (now - _lastMapSent < 0.4f) return;
            _lastMapSent = now;

            if (!TryComputeLocalMapPosition(out Vector2 mapPos))
                return;

            // Skip sending invalid unmapped interior sentinel (-1000, -1000)
            if (mapPos.x < -500f || mapPos.y < -500f)
                return;

            // Avoid redundant sends if stationary (still heartbeat occasionally via scene change)
            if (!float.IsNaN(_lastSentMapPos.x) && (mapPos - _lastSentMapPos).sqrMagnitude < 0.0004f)
                return;

            _lastSentMapPos = mapPos;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerMapPos,
                FloatA = mapPos.x,
                FloatB = mapPos.y,
            });
        }

        public void TickApply()
        {
            if (!_runtime.Session.IsActive || !_runtime.Config.EnableMapIcons.Value)
            {
                if (_pins.Count > 0) SetMapOpen(false);
                return;
            }

            var gm = GameManager.instance;
            var gameMap = gm != null ? gm.gameMap : null;
            if (gameMap == null) return;

            EnsureCompassTemplate(gameMap);
            bool show = _isMapOpen || (_compassTemplateRef != null && _compassTemplateRef.activeInHierarchy);

            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var peer = kv.Value;
                if (!peer.HasMapPos || !show)
                {
                    if (_pins.TryGetValue(peer.PlayerId, out var hidden) && hidden.Root != null && hidden.Root.activeSelf)
                        hidden.Root.SetActive(false);
                    continue;
                }

                UpdatePin(gameMap, peer);
            }
        }

        private bool TryComputeLocalMapPosition(out Vector2 mapPos)
        {
            mapPos = Vector2.zero;
            var gm = GameManager.instance;
            var hero = _runtime.PlayerSync.LocalHero ?? HeroController.SilentInstance;
            if (gm == null || hero == null || gm.IsMenuScene() || gm.IsNonGameplayScene())
                return false;

            var gameMap = gm.gameMap;
            if (gameMap == null) return false;

            try
            {
                string activeScene = SceneManager.GetActiveScene().name;
                GameObject? sceneObj = GameMapCurrentSceneObjField?.GetValue(gameMap) as GameObject;
                if (sceneObj == null || activeScene != _lastMapSceneName)
                {
                    _lastMapSceneName = activeScene;
                    _lastSentMapPos = new Vector2(float.NaN, float.NaN);
                    gameMap.UpdateCurrentScene();
                    sceneObj = GameMapCurrentSceneObjField?.GetValue(gameMap) as GameObject;
                }

                if (sceneObj != null && GameMapGetMapPositionMethod != null &&
                    GameMapCurrentScenePosField != null && GameMapCurrentSceneSizeField != null)
                {
                    var mapScene = GameMapCurrentSceneField?.GetValue(gameMap) as GameMapScene;
                    var scenePos = (Vector2)GameMapCurrentScenePosField.GetValue(gameMap);
                    var sceneSize = (Vector2)GameMapCurrentSceneSizeField.GetValue(gameMap);
                    if (sceneSize.x <= 0.01f || sceneSize.y <= 0.01f)
                    {
                        var tm = gm.tilemap;
                        if (tm != null && tm.width > 0 && tm.height > 0)
                            sceneSize = new Vector2(tm.width, tm.height);
                    }

                    if (sceneSize.x > 0.01f && sceneSize.y > 0.01f)
                    {
                        Vector2 heroPos = hero.transform.position;
                        object? res = GameMapGetMapPositionMethod.Invoke(
                            gameMap,
                            new object?[] { heroPos, mapScene, sceneObj, scenePos, sceneSize });
                        if (res is Vector2 computed)
                        {
                            mapPos = computed;
                            return true;
                        }
                    }
                }

                // Fallback: if compass icon is actively displayed, read its localPosition
                EnsureCompassTemplate(gameMap);
                if (_compassTemplateRef != null && _compassTemplateRef.activeInHierarchy)
                {
                    Vector3 lp = _compassTemplateRef.transform.localPosition;
                    mapPos = new Vector2(lp.x, lp.y);
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void EnsureCompassTemplate(GameMap gameMap)
        {
            if (_compassTemplateRef != null) return;
            if (GameMapCompassIconField != null)
                _compassTemplateRef = GameMapCompassIconField.GetValue(gameMap) as GameObject;
            if (_compassTemplateRef == null)
            {
                var t = gameMap.transform.Find("Compass Icon");
                if (t != null) _compassTemplateRef = t.gameObject;
            }
        }

        private void UpdatePin(GameMap gameMap, RemotePeerState peer)
        {
            EnsureCompassTemplate(gameMap);
            if (_compassTemplateRef == null || _compassTemplateRef.transform.parent == null) return;

            if (!_pins.TryGetValue(peer.PlayerId, out var entry) || entry.Root == null)
            {
                var pin = UnityEngine.Object.Instantiate(_compassTemplateRef, _compassTemplateRef.transform.parent);
                pin.name = $"BT_MapPin_{peer.PlayerId}";
                // Strip any scripts from cloned compass icon so native code never disables/moves it
                foreach (var mb in pin.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb != null) UnityEngine.Object.Destroy(mb);
                }

                var sr = pin.GetComponentInChildren<SpriteRenderer>(true);
                TextMesh? label = CreateMapPinLabel(pin.transform, sr, peer.Name);

                entry = new MapPinEntry
                {
                    Root = pin,
                    IconRenderer = sr,
                    LabelMesh = label,
                    LastLabel = peer.Name,
                };
                _pins[peer.PlayerId] = entry;
            }

            Color accent = RemotePlayerAvatar.GetPlayerAccentColor(peer.PlayerId, peer.CloakHueShift);
            if (entry.IconRenderer != null && entry.LastColor != accent)
            {
                entry.IconRenderer.color = accent;
                entry.LastColor = accent;
            }
            if (entry.LabelMesh != null)
            {
                if (entry.LastLabel != peer.Name)
                {
                    entry.LabelMesh.text = peer.Name;
                    entry.LastLabel = peer.Name;
                }
                entry.LabelMesh.color = accent;
            }

            if (!entry.Root.activeSelf)
                entry.Root.SetActive(true);
            float z = _compassTemplateRef.transform.localPosition.z - 0.15f;
            entry.Root.transform.localPosition = new Vector3(peer.MapX, peer.MapY, z);
        }

        private static TextMesh? CreateMapPinLabel(Transform pinRoot, SpriteRenderer? iconRenderer, string playerName)
        {
            try
            {
                Font? uiFont = RemotePlayerAvatar.GetCachedGameUiFont();
                if (uiFont == null) return null;

                var labelGo = new GameObject("NameLabel");
                labelGo.transform.SetParent(pinRoot, false);
                labelGo.transform.localPosition = new Vector3(0f, -0.55f, -0.05f);
                labelGo.transform.localScale = new Vector3(0.055f, 0.055f, 1f);
                labelGo.layer = pinRoot.gameObject.layer;

                var tm = labelGo.AddComponent<TextMesh>();
                tm.font = uiFont;
                tm.text = playerName ?? string.Empty;
                tm.fontSize = 36;
                tm.characterSize = 1f;
                tm.anchor = TextAnchor.UpperCenter;
                tm.alignment = TextAlignment.Center;
                tm.color = Color.white;

                var mr = labelGo.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    if (uiFont.material != null)
                        mr.sharedMaterial = uiFont.material;
                    if (iconRenderer != null)
                    {
                        mr.sortingLayerID = iconRenderer.sortingLayerID;
                        mr.sortingOrder = iconRenderer.sortingOrder + 5;
                    }
                }
                return tm;
            }
            catch
            {
                return null;
            }
        }
    }
}
