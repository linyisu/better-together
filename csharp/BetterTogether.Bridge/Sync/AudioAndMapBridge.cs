using System;
using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Native;
using UnityEngine;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Synchronizes distance-attenuated remote teammate SFX and Quick/Wide Map compass pins.
    /// </summary>
    public sealed class AudioAndMapBridge
    {
        private static readonly FieldInfo? GameMapCompassIconField =
            typeof(GameMap).GetField("compassIcon", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<string, AudioClip> _clipCache = new Dictionary<string, AudioClip>(64);
        private readonly Dictionary<uint, GameObject> _quickPins = new Dictionary<uint, GameObject>();
        private readonly Dictionary<uint, GameObject> _widePins = new Dictionary<uint, GameObject>();

        private float _lastAudioSent;
        private float _lastMapSent;
        private GameObject? _quickCompassRef;
        private GameObject? _wideCompassRef;

        public AudioAndMapBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            foreach (var kv in _quickPins) if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value);
            foreach (var kv in _widePins) if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value);
            _quickPins.Clear();
            _widePins.Clear();
        }

        public void RemovePeer(uint playerId)
        {
            if (_quickPins.TryGetValue(playerId, out var qp))
            {
                if (qp != null) UnityEngine.Object.Destroy(qp);
                _quickPins.Remove(playerId);
            }
            if (_widePins.TryGetValue(playerId, out var wp))
            {
                if (wp != null) UnityEngine.Object.Destroy(wp);
                _widePins.Remove(playerId);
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
            if (now - _lastMapSent < 0.35f) return;
            _lastMapSent = now;

            EnsureCompassRefs();
            if (_quickCompassRef != null)
            {
                Vector3 lp = _quickCompassRef.transform.localPosition;
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalPlayerMapPos,
                    FloatA = lp.x,
                    FloatB = lp.y,
                });
            }
        }

        public void TickApply()
        {
            if (!_runtime.Session.IsActive || !_runtime.Config.EnableMapIcons.Value) return;
            EnsureCompassRefs();

            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var p = kv.Value;
                if (!p.HasMapPos) continue;
                UpdatePin(_quickCompassRef, _quickPins, p.PlayerId, p.MapX, p.MapY);
                UpdatePin(_wideCompassRef, _widePins, p.PlayerId, p.MapX, p.MapY);
            }
        }

        private void EnsureCompassRefs()
        {
            // Prefer Silksong's GameManager.instance.gameMap singleton instead of hardcoded GameObject.Find names
            var gameMap = GameManager.instance != null ? GameManager.instance.gameMap : null;
            if (_quickCompassRef == null && gameMap != null && GameMapCompassIconField != null)
            {
                _quickCompassRef = GameMapCompassIconField.GetValue(gameMap) as GameObject;
            }
            if (_quickCompassRef == null && gameMap != null)
            {
                var t = gameMap.transform.Find("Compass Icon");
                if (t != null) _quickCompassRef = t.gameObject;
            }
            if (_wideCompassRef == null && gameMap != null && gameMap.transform.parent != null)
            {
                var wide = gameMap.transform.parent.Find("Wide Map(Clone)");
                if (wide != null)
                {
                    var t = wide.Find("Compass Icon");
                    if (t != null) _wideCompassRef = t.gameObject;
                }
            }
        }

        private static void UpdatePin(GameObject? template, Dictionary<uint, GameObject> dict, uint playerId, float x, float y)
        {
            if (template == null || template.transform.parent == null) return;
            if (!dict.TryGetValue(playerId, out var pin) || pin == null)
            {
                pin = UnityEngine.Object.Instantiate(template, template.transform.parent);
                pin.name = $"BT_MapPin_{playerId}";
                var sr = pin.GetComponent<SpriteRenderer>();
                if (sr != null) sr.color = new Color(0.45f, 0.92f, 1.0f, 0.95f);
                dict[playerId] = pin;
            }
            pin.SetActive(template.activeInHierarchy);
            pin.transform.localPosition = new Vector3(x, y, template.transform.localPosition.z);
        }
    }
}
