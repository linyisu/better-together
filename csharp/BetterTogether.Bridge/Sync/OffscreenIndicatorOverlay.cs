using System;
using System.Collections.Generic;
using GlobalEnums;
using UnityEngine;
using UnityEngine.UI;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Renders lightweight screen-edge directional arrows (`→ linyisu 24m`) when a teammate
    /// is in the SAME scene but outside the local camera viewport.
    /// Zero per-frame allocations when distance/direction is unchanged; uses Silksong's native
    /// localized UI Font and each teammate's unified cloak/map accent color.
    /// </summary>
    public sealed class OffscreenIndicatorOverlay
    {
        private sealed class IndicatorEntry
        {
            public RectTransform Rect = null!;
            public Text Label = null!;
            public GameObject Go = null!;
            public int LastDist = -1;
            public string LastArrow = string.Empty;
            public string LastName = string.Empty;
            public Color LastColor;
        }

        private readonly BridgeRuntime _runtime;
        private readonly Dictionary<uint, IndicatorEntry> _entries = new Dictionary<uint, IndicatorEntry>(8);
        private GameObject? _canvasGo;
        private RectTransform? _canvasRect;
        private Camera? _cachedCam;

        public OffscreenIndicatorOverlay(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            foreach (var kv in _entries)
            {
                if (kv.Value.Go != null) kv.Value.Go.SetActive(false);
            }
        }

        public void RemovePeer(uint playerId)
        {
            if (_entries.TryGetValue(playerId, out var entry))
            {
                if (entry.Go != null) UnityEngine.Object.Destroy(entry.Go);
                _entries.Remove(playerId);
            }
        }

        public void Destroy()
        {
            _entries.Clear();
            if (_canvasGo != null)
            {
                UnityEngine.Object.Destroy(_canvasGo);
                _canvasGo = null;
                _canvasRect = null;
            }
        }

        public void TickApply()
        {
            var gm = GameManager.instance;
            var hero = _runtime.PlayerSync.LocalHero ?? HeroController.SilentInstance;
            bool shouldRender = _runtime.Session.IsActive &&
                                _runtime.Config.ShowOffscreenIndicators.Value &&
                                gm != null &&
                                !gm.IsMenuScene() &&
                                !gm.IsNonGameplayScene() &&
                                !gm.isPaused &&
                                gm.GameState == GameState.PLAYING &&
                                !_runtime.AudioAndMap.IsMapOpen &&
                                hero != null;

            if (!shouldRender)
            {
                HideAll();
                return;
            }

            if (_cachedCam == null || !_cachedCam.isActiveAndEnabled)
                _cachedCam = Camera.main;
            if (_cachedCam == null)
            {
                HideAll();
                return;
            }

            uint myScene = _runtime.Session.CurrentSceneId;
            Vector2 heroPos = hero!.transform.position;

            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var peer = kv.Value;
                bool validTarget = myScene != 0 &&
                                   peer.SceneId == myScene &&
                                   peer.Avatar != null &&
                                   peer.Avatar.IsVisible;
                if (!validTarget)
                {
                    HidePeer(peer.PlayerId);
                    continue;
                }

                Vector3 worldPos = peer.Avatar!.transform.position;
                Vector3 vp = _cachedCam.WorldToViewportPoint(worldPos);
                bool onScreen = vp.z > 0f && vp.x >= 0.03f && vp.x <= 0.97f && vp.y >= 0.04f && vp.y <= 0.96f;
                if (onScreen)
                {
                    HidePeer(peer.PlayerId);
                    continue;
                }

                if (!EnsureCanvas())
                    return;

                var entry = EnsureEntry(peer.PlayerId);
                if (entry == null) continue;

                // Direction from viewport center toward teammate
                float dx = vp.x - 0.5f;
                float dy = vp.y - 0.5f;
                if (vp.z < 0f)
                {
                    dx = -dx;
                    dy = -dy;
                }
                if (Mathf.Abs(dx) < 0.0001f && Mathf.Abs(dy) < 0.0001f)
                    dx = 1f;

                // Intersect ray from (0.5, 0.5) with inner viewport margin box [0.06..0.94, 0.08..0.92]
                const float halfW = 0.44f;
                const float halfH = 0.42f;
                float scaleX = Mathf.Abs(dx) > 0.0001f ? halfW / Mathf.Abs(dx) : float.MaxValue;
                float scaleY = Mathf.Abs(dy) > 0.0001f ? halfH / Mathf.Abs(dy) : float.MaxValue;
                float t = Mathf.Min(scaleX, scaleY);
                float edgeX = Mathf.Clamp(0.5f + dx * t, 0.06f, 0.94f);
                float edgeY = Mathf.Clamp(0.5f + dy * t, 0.08f, 0.92f);

                Vector2 canvasSize = _canvasRect!.rect.size;
                entry.Rect.anchoredPosition = new Vector2(
                    (edgeX - 0.5f) * canvasSize.x,
                    (edgeY - 0.5f) * canvasSize.y);

                string arrow = PickArrow(dx, dy);
                float rawDist = Vector2.Distance(heroPos, new Vector2(worldPos.x, worldPos.y));
                int dist = entry.LastDist > 0 && Mathf.Abs(rawDist - entry.LastDist) < 0.62f
                    ? entry.LastDist
                    : Mathf.Max(1, Mathf.RoundToInt(rawDist));
                string name = string.IsNullOrEmpty(peer.Name) ? $"P{peer.PlayerId}" : peer.Name;

                if (dist != entry.LastDist || arrow != entry.LastArrow || name != entry.LastName)
                {
                    entry.LastDist = dist;
                    entry.LastArrow = arrow;
                    entry.LastName = name;
                    entry.Label.text = dx >= 0f
                        ? $"{name} {dist}m {arrow}"
                        : $"{arrow} {name} {dist}m";
                }

                Color accent = RemotePlayerAvatar.GetPlayerAccentColor(peer.PlayerId, peer.CloakHueShift);
                if (entry.LastColor != accent)
                {
                    entry.LastColor = accent;
                    entry.Label.color = accent;
                }

                if (!entry.Go.activeSelf)
                    entry.Go.SetActive(true);
            }
        }

        private void HideAll()
        {
            foreach (var kv in _entries)
            {
                if (kv.Value.Go != null && kv.Value.Go.activeSelf)
                    kv.Value.Go.SetActive(false);
            }
        }

        private void HidePeer(uint playerId)
        {
            if (_entries.TryGetValue(playerId, out var entry) && entry.Go != null && entry.Go.activeSelf)
                entry.Go.SetActive(false);
        }

        private bool EnsureCanvas()
        {
            if (_canvasGo != null && _canvasRect != null) return true;
            Font? font = RemotePlayerAvatar.GetCachedGameUiFont();
            if (font == null) return false;

            _canvasGo = new GameObject("BT_OffscreenIndicatorsCanvas");
            UnityEngine.Object.DontDestroyOnLoad(_canvasGo);
            var canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 50;

            var scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            _canvasRect = _canvasGo.GetComponent<RectTransform>();
            return _canvasRect != null;
        }

        private IndicatorEntry? EnsureEntry(uint playerId)
        {
            if (_entries.TryGetValue(playerId, out var existing) && existing.Go != null)
                return existing;

            Font? font = RemotePlayerAvatar.GetCachedGameUiFont();
            if (font == null || _canvasRect == null) return null;

            var go = new GameObject($"BT_Offscreen_{playerId}");
            go.transform.SetParent(_canvasRect, false);

            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(280f, 40f);

            var text = go.AddComponent<Text>();
            text.font = font;
            text.fontSize = 24;
            text.alignment = TextAnchor.MiddleCenter;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.88f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            var entry = new IndicatorEntry
            {
                Go = go,
                Rect = rect,
                Label = text,
            };
            _entries[playerId] = entry;
            return entry;
        }

        private static string PickArrow(float dx, float dy)
        {
            float angle = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg;
            if (angle < 0f) angle += 360f;
            int sector = Mathf.RoundToInt(angle / 45f) % 8;
            return sector switch
            {
                0 => "→",
                1 => "↗",
                2 => "↑",
                3 => "↖",
                4 => "←",
                5 => "↙",
                6 => "↓",
                _ => "↘",
            };
        }
    }
}
