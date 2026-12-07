using System;
using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Native;
using GlobalEnums;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Non-damaging sparring hitbox attached to each remote teammate avatar on Layer 11 (Enemies).
    /// Because its BoxCollider2D is a trigger, teammates never physically block movement, YET
    /// Hornet's needle slashes, down-slash pogos, dash slashes, and spells collide cleanly,
    /// returning `IHitResponder.Response.GenericHit` for native pogo bounce + clash feedback
    /// while dealing STRICTLY ZERO HP damage (no PvP).
    /// </summary>
    public sealed class SparringHitResponder : MonoBehaviour, IHitResponder
    {
        public uint TargetPlayerId { get; set; }
        public RemotePlayerAvatar? OwnerAvatar { get; set; }

        private float _lastHitTime;

        public IHitResponder.HitResponse Hit(HitInstance damageInstance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || !rt.EffectiveEnableSparringHitbox)
                return IHitResponder.Response.None;

            // Only react to local Hornet attacks (never environmental hazards or enemy AoEs on Layer 11)
            if (!damageInstance.IsHeroDamage)
                return IHitResponder.Response.None;

            float now = Time.unscaledTime;
            if (now - _lastHitTime < 0.11f)
                return IHitResponder.Response.None;
            _lastHitTime = now;

            Vector3 pos = transform.position;
            float dir = damageInstance.Direction;
            byte atkType = (byte)damageInstance.AttackType;

            OwnerAvatar?.TriggerSparVisual(pos, dir);

            rt.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerSparHit,
                SceneId = rt.Session.CurrentSceneId,
                PlayerId = TargetPlayerId,
                FloatA = pos.x,
                FloatB = pos.y,
                FloatC = dir,
                IntA = atkType,
            });

            // Returning GenericHit gives Hornet authentic needle hit-stop, pogo bounce, and sparks — with ZERO damage!
            return IHitResponder.Response.GenericHit;
        }
    }

    /// <summary>
    /// Visual representation of a remote teammate in the local scene:
    /// - Cloned Hornet tk2dSpriteAnimator + all 7 crest libraries + child attack/VFX animators & ParticleSystems.
    /// - Non-damaging sparring hitbox (IHitResponder, zero PvP).
    /// - Native TextMeshPro overhead nameplate using Silksong's built-in TMP_FontAsset (zero IMGUI, zero tofu).
    /// </summary>
    public sealed class RemotePlayerAvatar : MonoBehaviour
    {
        public const string HeroMainVisibleToken = "__bt_hero_visible__";

        private static readonly Dictionary<ToolCrestId, ToolCrest> CrestCache =
            new Dictionary<ToolCrestId, ToolCrest>();
        private static readonly List<ToolCrest> AllDiscoveredCrests = new List<ToolCrest>(12);
        private static readonly Dictionary<string, tk2dSpriteAnimation> AnimLibByName =
            new Dictionary<string, tk2dSpriteAnimation>(16, StringComparer.Ordinal);
        private static readonly Dictionary<string, tk2dSpriteAnimationClip?> FallbackClipCache =
            new Dictionary<string, tk2dSpriteAnimationClip?>(64);
        private static readonly HashSet<string> LoggedMissingClips = new HashSet<string>(16);
        private static readonly FieldInfo? WindyAnimLibField =
            typeof(HeroAnimationController).GetField("windyAnimLib", BindingFlags.Instance | BindingFlags.NonPublic);
        private static tk2dSpriteAnimation? _cachedWindyAnimLib;
        private static TMP_FontAsset? _cachedGameTmpFont;
        private static Material? _cachedGameTmpMat;
        private static Font? _cachedGameUiFont;
        private static AudioClip? _cachedClashClip;
        private static Material? _cachedSparkMat;

        public uint PlayerId { get; private set; }
        public string PlayerName { get; private set; } = string.Empty;
        public bool IsVisible { get; private set; }

        private tk2dSprite? _sprite;
        private tk2dSpriteAnimator? _animator;
        private MeshRenderer? _mainMeshRenderer;
        private Vector3 _baseScale = Vector3.one;
        private float _defaultHeroZ = 0.004f;

        private readonly Dictionary<string, SubAnimEntry> _subAnims = new Dictionary<string, SubAnimEntry>(32);
        private readonly Dictionary<string, ParticleSystem> _subParticles = new Dictionary<string, ParticleSystem>(16);
        private readonly Dictionary<string, SpriteRenderer> _subToggleVisuals = new Dictionary<string, SpriteRenderer>(32);
        private readonly List<SubAnimEntry> _subAnimList = new List<SubAnimEntry>(32);

        private GameObject? _sparHitboxGo;
        private Collider2D? _sparCollider;
        private GameObject? _nameplateGo;
        private Material? _nameplateMatInstance;
        private float _nameplateY = 1.65f;
        private float _lastNameplateRetryTime = -10f;
        private float _lastAppliedHueShift;
        private float _flashTimer;
        private Color _baseSpriteColor = new Color(0.95f, 0.97f, 1.0f, 0.96f);
        private string _lastOverrideLibPrefix = string.Empty;
        private ToolCrestId _lastCrest = ToolCrestId.Unknown;

        private sealed class SubAnimEntry
        {
            public GameObject Go = null!;
            public tk2dSpriteAnimator Animator = null!;
            public MeshRenderer? Renderer;
            public float HideAtTime;
        }

        public static RemotePlayerAvatar Create(uint playerId, string playerName, HeroController templateHero)
        {
            var root = new GameObject($"BT_RemotePlayer_{playerId}_{playerName}");
            DontDestroyOnLoad(root);

            try
            {
                var avatar = root.AddComponent<RemotePlayerAvatar>();
                avatar.Initialize(playerId, playerName, templateHero);
                return avatar;
            }
            catch
            {
                Destroy(root);
                throw;
            }
        }

        private void Initialize(uint playerId, string playerName, HeroController templateHero)
        {
            PlayerId = playerId;
            PlayerName = playerName;
            gameObject.layer = templateHero.gameObject.layer;
            _defaultHeroZ = templateHero.transform.position.z;

            var heroSprite = templateHero.GetComponent<tk2dSprite>();
            var heroAnim = templateHero.GetComponent<tk2dSpriteAnimator>();
            var heroMesh = templateHero.GetComponent<MeshRenderer>();

            if (heroSprite != null)
            {
                _sprite = gameObject.AddComponent<tk2dSprite>();
                _sprite.SetSprite(heroSprite.Collection, heroSprite.spriteId);
                _sprite.scale = heroSprite.scale;
                _sprite.FlipX = heroSprite.FlipX;
                _sprite.FlipY = heroSprite.FlipY;
                _sprite.color = _baseSpriteColor;
                _sprite.SortingOrder = heroSprite.SortingOrder;
            }

            if (heroMesh != null)
            {
                var mr = gameObject.GetComponent<MeshRenderer>();
                _mainMeshRenderer = mr;
                if (mr != null)
                {
                    mr.sortingLayerID = heroMesh.sortingLayerID;
                    mr.sortingOrder = heroMesh.sortingOrder;
                }
            }

            if (heroAnim != null)
            {
                _animator = gameObject.AddComponent<tk2dSpriteAnimator>();
                _animator.Library = heroAnim.Library;
                _animator.AnimationCompleted += OnAvatarAnimationCompleted;
                if (_animator.Library != null && _animator.Library.clips.Length > 0)
                {
                    var idleClip = _animator.GetClipByName("Idle");
                    _animator.Play(idleClip ?? _animator.Library.clips[0]);
                }
            }

            _baseScale = new Vector3(
                Mathf.Abs(templateHero.transform.localScale.x) > 0.01f ? Mathf.Abs(templateHero.transform.localScale.x) : 1f,
                Mathf.Abs(templateHero.transform.localScale.y) > 0.01f ? Mathf.Abs(templateHero.transform.localScale.y) : 1f,
                1f);
            transform.localScale = _baseScale;

            CacheCrestLibraries(templateHero);
            CloneVisualSubtree(templateHero.transform);
            BuildSparringHitbox(templateHero);
            IgnoreCollisionWithHero(templateHero);
            BuildNativeTmpNameplate(templateHero);
            SetVisible(false);
        }

        /// <summary>
        /// Procedurally recolors Hornet's crimson cloak via Silksong's built-in GPU HSV hue-shift shader
        /// (`CAN_HUESHIFT` + `_HueShift`), leaving her white mask (S≈0) and black body (V≈0) untouched.
        /// Uses tk2dSprite's internal per-instance `instancedMaterials` cache so shared atlas materials
        /// are never mutated.
        /// </summary>
        public static void ApplyCloakHueToSprite(tk2dSprite? sprite, float hueShift)
        {
            if (sprite == null) return;
            try
            {
                float clamped = Mathf.Clamp(hueShift, -1f, 1f);
                if (Mathf.Abs(clamped) > 0.005f)
                {
                    sprite.EnableKeyword("CAN_HUESHIFT");
                    sprite.SetFloat(PoisonTintBase.HueShiftPropId, clamped);
                }
                else
                {
                    sprite.DisableKeyword("CAN_HUESHIFT");
                    sprite.SetFloat(PoisonTintBase.HueShiftPropId, 0f);
                }
            }
            catch { }
        }

        public void ApplyCloakHue(float hueShift)
        {
            _lastAppliedHueShift = hueShift;
            ApplyCloakHueToSprite(_sprite, hueShift);
            if (_nameplateGo != null)
            {
                Color accent = Mathf.Abs(hueShift) > 0.005f
                    ? GetPlayerAccentColor(PlayerId, hueShift)
                    : new Color(0.96f, 0.88f, 0.64f, 0.96f);
                var tmp = _nameplateGo.GetComponent<TextMeshPro>();
                if (tmp != null) tmp.color = accent;
                var tm = _nameplateGo.GetComponent<TextMesh>();
                if (tm != null) tm.color = accent;
            }
        }

        public void SetVisible(bool visible)
        {
            IsVisible = visible;
            if (visible && _mainMeshRenderer != null && !_mainMeshRenderer.enabled)
                _mainMeshRenderer.enabled = true;
            if (gameObject.activeSelf != visible)
                gameObject.SetActive(visible);
        }

        public void ApplyPose(in InterpolatedPose pose)
        {
            var rt = BridgeRuntime.Instance;
            var localHero = rt?.PlayerSync.LocalHero;
            float heroZ = localHero != null ? localHero.transform.position.z : _defaultHeroZ;
            // Tiny +0.001f Z offset keeps teammates just behind local Hornet while staying in front of all scene backgrounds.
            transform.position = new Vector3(pose.X, pose.Y, heroZ + 0.001f);
            float sign = pose.ScaleX < 0f ? -1f : 1f;
            transform.localScale = new Vector3(_baseScale.x * sign, _baseScale.y, 1f);

            if (_sparHitboxGo != null)
            {
                bool sparEnabled = rt == null || rt.EffectiveEnableSparringHitbox;
                if (_sparHitboxGo.activeSelf != sparEnabled)
                    _sparHitboxGo.SetActive(sparEnabled);
            }

            if (_nameplateGo != null)
            {
                // Keep nameplate unflipped regardless of Hornet facing direction
                var npScale = _nameplateGo.transform.localScale;
                _nameplateGo.transform.localScale = new Vector3(Mathf.Abs(npScale.x) * sign, npScale.y, npScale.z);
                bool show = rt == null || rt.Config.ShowNameplates.Value;
                if (_nameplateGo.activeSelf != show)
                    _nameplateGo.SetActive(show);
            }
        }

        public void ApplyAnimation(string clipName, ToolCrestId crest, int startFrame, float fps)
        {
            if (_animator == null || string.IsNullOrEmpty(clipName)) return;
            if (_mainMeshRenderer != null && !_mainMeshRenderer.enabled)
                _mainMeshRenderer.enabled = true;

            int pipeIdx = clipName.IndexOf('|');
            _lastOverrideLibPrefix = (pipeIdx > 0 && pipeIdx < clipName.Length - 1)
                ? clipName.Substring(0, pipeIdx + 1)
                : string.Empty;
            _lastCrest = crest;

            tk2dSpriteAnimationClip? clip = ResolveHeroClip(clipName, crest);
            if (clip == null)
            {
                if (LoggedMissingClips.Add(clipName))
                {
                    BridgeRuntime.Instance?.Log?.LogWarning(
                        $"RemotePlayerAvatar #{PlayerId}: could not resolve animation clip '{clipName}' (crest={crest})");
                }
                return;
            }

            float effectiveFps = fps > 0.01f ? fps : Mathf.Max(1f, clip.fps);
            float overrideFps = fps > 0.01f ? fps : tk2dSpriteAnimator.DefaultFps;

            // `startFrame < 0` is a periodic idempotent posture reconciliation heartbeat for looping clips
            // (e.g. "Idle", "Idle Hurt", "Walk", "Sit"). If already playing the exact clip, leave its phase untouched!
            if (startFrame < 0)
            {
                if (_animator.CurrentClip == clip && _animator.Playing)
                    return;

                int resumeFrame = clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection && clip.loopStart > 0
                    ? clip.loopStart
                    : 0;
                float resumeTime = resumeFrame > 0 ? (resumeFrame + 0.001f) / effectiveFps : 0f;
                _animator.Play(clip, resumeTime, overrideFps);
                return;
            }

            bool isContinuousLoop = clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.Loop ||
                                    clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection;
            if (isContinuousLoop && startFrame == 0 && _animator.CurrentClip == clip && _animator.Playing)
                return;

            // Match tk2dSpriteAnimator.PlayFromFrame's +0.001f epsilon so IEEE float rounding never drops a frame.
            float startTime = startFrame > 0 ? (startFrame + 0.001f) / effectiveFps : 0f;

            // Stop first so genuine restarts (e.g. consecutive needle slashes) replay cleanly from frame 0.
            // (Redundant EveryFrame no-op calls are already filtered at the source by HeroAnimatorPatch.Prefix.)
            if (_animator.CurrentClip == clip)
                _animator.Stop();
            _animator.Play(clip, startTime, overrideFps);
        }

        private tk2dSpriteAnimationClip? ResolveHeroClip(string clipSpec, ToolCrestId crest)
        {
            string clipName = clipSpec;
            int sepIdx = clipSpec.IndexOf('|');
            if (sepIdx > 0 && sepIdx < clipSpec.Length - 1)
            {
                string libName = clipSpec.Substring(0, sepIdx);
                clipName = clipSpec.Substring(sepIdx + 1);
                tk2dSpriteAnimationClip? overrideClip = ResolveClipFromNamedLibrary(libName, clipName);
                if (overrideClip != null)
                    return overrideClip;
            }

            tk2dSpriteAnimationClip? clip = null;
            if (crest != ToolCrestId.Unknown && CrestCache.TryGetValue(crest, out ToolCrest? toolCrest) &&
                toolCrest != null && toolCrest.HeroConfig != null)
            {
                clip = toolCrest.HeroConfig.GetAnimationClip(clipName);
            }

            if (clip == null && _animator != null)
                clip = _animator.GetClipByName(clipName);

            if (clip == null && _cachedWindyAnimLib != null)
                clip = _cachedWindyAnimLib.GetClipByName(clipName);

            if (clip == null)
            {
                for (int i = 0; i < AllDiscoveredCrests.Count; i++)
                {
                    var c = AllDiscoveredCrests[i];
                    if (c != null && c.HeroConfig != null)
                    {
                        clip = c.HeroConfig.GetAnimationClip(clipName);
                        if (clip != null) break;
                    }
                }
            }

            if (clip == null)
            {
                if (FallbackClipCache.TryGetValue(clipName, out var cached))
                    return cached;

                RefreshLoadedAnimLibraries();
                foreach (var kv in AnimLibByName)
                {
                    if (kv.Value == null) continue;
                    var candidate = kv.Value.GetClipByName(clipName);
                    if (candidate != null)
                    {
                        clip = candidate;
                        break;
                    }
                }
                FallbackClipCache[clipName] = clip;
            }

            return clip;
        }

        private static tk2dSpriteAnimationClip? ResolveClipFromNamedLibrary(string libName, string clipName)
        {
            if (!AnimLibByName.TryGetValue(libName, out var lib) || lib == null)
            {
                RefreshLoadedAnimLibraries();
                AnimLibByName.TryGetValue(libName, out lib);
            }
            return lib != null ? lib.GetClipByName(clipName) : null;
        }

        private static void RefreshLoadedAnimLibraries()
        {
            try
            {
                var libs = Resources.FindObjectsOfTypeAll<tk2dSpriteAnimation>();
                for (int i = 0; i < libs.Length; i++)
                {
                    var lib = libs[i];
                    if (lib != null && !string.IsNullOrEmpty(lib.name))
                        AnimLibByName[lib.name] = lib;
                }
            }
            catch { }
        }

        public void ApplySubAnim(string relativePath, string clipName, bool visible, float durationSec)
        {
            if (!_subAnims.TryGetValue(relativePath, out SubAnimEntry? entry)) return;
            if (!visible || string.IsNullOrEmpty(clipName))
            {
                entry.Go.SetActive(false);
                entry.HideAtTime = 0f;
                return;
            }

            tk2dSpriteAnimationClip? clip = entry.Animator.GetClipByName(clipName);
            if (clip == null) return;

            // Ensure all intermediate cloned parents up to the avatar root are active.
            Transform cur = entry.Go.transform;
            while (cur != null && cur != transform)
            {
                if (!cur.gameObject.activeSelf) cur.gameObject.SetActive(true);
                cur = cur.parent;
            }

            if (entry.Renderer != null) entry.Renderer.enabled = true;
            entry.Animator.Stop();
            entry.Animator.PlayFromFrame(clip, 0);
            bool isLooping = clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.Loop ||
                             clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection ||
                             clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.PingPong;
            if (isLooping)
            {
                entry.HideAtTime = Time.unscaledTime + 6.0f;
            }
            else
            {
                float dur = durationSec > 0.02f ? durationSec : (clip.frames.Length / Mathf.Max(1f, clip.fps));
                entry.HideAtTime = Time.unscaledTime + Mathf.Clamp(dur, 0.08f, 3.0f);
            }
        }

        public void ApplyParticle(string relativePath, bool playing)
        {
            if (string.Equals(relativePath, HeroMainVisibleToken, StringComparison.Ordinal))
            {
                if (_mainMeshRenderer != null)
                    _mainMeshRenderer.enabled = playing;
                return;
            }

            if (_subParticles.TryGetValue(relativePath, out ParticleSystem? ps) && ps != null)
            {
                if (playing)
                {
                    ActivateParentsToAvatarRoot(ps.transform);
                    ps.Play(true);
                }
                else
                {
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
                return;
            }

            if (_subToggleVisuals.TryGetValue(relativePath, out SpriteRenderer? toggleSr) && toggleSr != null)
            {
                if (playing)
                {
                    ActivateParentsToAvatarRoot(toggleSr.transform);
                    toggleSr.enabled = true;
                }
                else
                {
                    toggleSr.enabled = false;
                }
            }
        }

        public void ApplyAmbientTint(Color tintColor)
        {
            _baseSpriteColor = new Color(tintColor.r * 0.96f, tintColor.g * 0.97f, tintColor.b, 0.96f);
            if (_flashTimer <= 0f && _sprite != null)
                _sprite.color = _baseSpriteColor;
        }

        private void ActivateParentsToAvatarRoot(Transform leaf)
        {
            Transform? cur = leaf;
            while (cur != null && cur != transform)
            {
                if (!cur.gameObject.activeSelf)
                    cur.gameObject.SetActive(true);
                cur = cur.parent;
            }
        }

        public void FlashSparOnly()
        {
            _flashTimer = 0.14f;
            if (_sprite != null)
                _sprite.color = new Color(1.0f, 0.94f, 0.65f, 1.0f);
        }

        public void TriggerSparVisual(Vector3 hitPos, float direction)
        {
            FlashSparOnly();
            SpawnClashSpark(hitPos, direction);
            PlayClashAudio(hitPos);
        }

        /// <summary>
        /// Mirrors `HeroAnimationController.AnimationCompleteDelegate` for `WrapMode.Once` locomotion
        /// transition clips (`"Idle To Run"`, `"Idle To Run Short"`, `"Idle To Run Weak"`, `"Land To Run"`,
        /// `"Dash To Run"`, `"Slash To Run"`, `"Sprint To Run"`, `"Run To Idle"`, `"Dash To Idle"`) so the
        /// avatar never freezes on the final frame of a transition clip while waiting for the next UDP packet.
        /// </summary>
        private void OnAvatarAnimationCompleted(tk2dSpriteAnimator animator, tk2dSpriteAnimationClip completedClip)
        {
            if (animator == null || completedClip == null || string.IsNullOrEmpty(completedClip.name))
                return;
            if (completedClip.wrapMode != tk2dSpriteAnimationClip.WrapMode.Once)
                return;

            string n = completedClip.name;
            string? followUp = null;
            int followUpStartFrame = 0;

            if (n.EndsWith(" To Run", StringComparison.Ordinal) ||
                string.Equals(n, "Idle To Run Short", StringComparison.Ordinal) ||
                string.Equals(n, "Idle To Run Weak", StringComparison.Ordinal))
            {
                followUp = "Run";
                if (string.Equals(n, "Dash To Run", StringComparison.Ordinal))
                    followUpStartFrame = 2;
            }
            else if (n.EndsWith(" To Walk", StringComparison.Ordinal))
            {
                followUp = "Walk";
            }
            else if (n.EndsWith(" To Idle", StringComparison.Ordinal))
            {
                followUp = "Idle";
            }

            if (followUp == null)
                return;

            string spec = string.IsNullOrEmpty(_lastOverrideLibPrefix)
                ? followUp
                : (_lastOverrideLibPrefix + followUp);
            tk2dSpriteAnimationClip? nextClip = ResolveHeroClip(spec, _lastCrest);
            if (nextClip == null)
                return;

            float effFps = Mathf.Max(1f, nextClip.fps);
            int clampedFrame = nextClip.frames != null && nextClip.frames.Length > 0
                ? Mathf.Clamp(followUpStartFrame, 0, nextClip.frames.Length - 1)
                : 0;
            float startTime = clampedFrame > 0 ? (clampedFrame + 0.001f) / effFps : 0f;
            animator.Play(nextClip, startTime, tk2dSpriteAnimator.DefaultFps);
        }

        private void OnDestroy()
        {
            if (_animator != null)
                _animator.AnimationCompleted -= OnAvatarAnimationCompleted;
            if (_nameplateMatInstance != null)
            {
                Destroy(_nameplateMatInstance);
                _nameplateMatInstance = null;
            }
        }

        private void Update()
        {
            float now = Time.unscaledTime;

            if (_flashTimer > 0f)
            {
                _flashTimer -= Time.deltaTime;
                if (_flashTimer <= 0f && _sprite != null)
                    _sprite.color = _baseSpriteColor;
            }

            for (int i = 0; i < _subAnimList.Count; i++)
            {
                var entry = _subAnimList[i];
                if (entry.HideAtTime > 0f && now >= entry.HideAtTime)
                {
                    entry.HideAtTime = 0f;
                    if (entry.Go != null) entry.Go.SetActive(false);
                }
            }

            if (_nameplateGo == null && now - _lastNameplateRetryTime >= 1.0f)
            {
                _lastNameplateRetryTime = now;
                var hero = BridgeRuntime.Instance?.PlayerSync.LocalHero;
                if (hero != null)
                {
                    BuildNativeTmpNameplate(hero);
                    if (_nameplateGo != null)
                        ApplyCloakHue(_lastAppliedHueShift);
                }
            }
        }

        private void BuildSparringHitbox(HeroController templateHero)
        {
            _sparHitboxGo = new GameObject("SparringHitbox");
            _sparHitboxGo.transform.SetParent(transform, false);

            var heroBox = templateHero.GetComponent<BoxCollider2D>();
            Vector2 boxOffset = heroBox != null ? heroBox.offset : new Vector2(0f, -0.15f);
            Vector2 boxSize = heroBox != null && heroBox.size.sqrMagnitude > 0.01f
                ? heroBox.size
                : new Vector2(0.85f, 1.45f);

            _sparHitboxGo.transform.localPosition = new Vector3(boxOffset.x, boxOffset.y, 0f);
            int enemyLayer = LayerMask.NameToLayer("Enemies");
            _sparHitboxGo.layer = enemyLayer >= 0 ? enemyLayer : (int)PhysLayers.ENEMIES;

            // Kinematic Rigidbody2D avoids per-frame static Box2D tree rebuilds on moving triggers.
            var rb = _sparHitboxGo.AddComponent<Rigidbody2D>();
            rb.bodyType = RigidbodyType2D.Kinematic;
            rb.simulated = true;

            var col = _sparHitboxGo.AddComponent<BoxCollider2D>();
            col.isTrigger = true;
            col.size = boxSize;
            _sparCollider = col;

            var responder = _sparHitboxGo.AddComponent<SparringHitResponder>();
            responder.TargetPlayerId = PlayerId;
            responder.OwnerAvatar = this;

            bool sparEnabled = BridgeRuntime.Instance == null || BridgeRuntime.Instance.EffectiveEnableSparringHitbox;
            _sparHitboxGo.SetActive(sparEnabled);
        }

        private void IgnoreCollisionWithHero(HeroController templateHero)
        {
            if (_sparCollider == null || templateHero == null) return;
            try
            {
                var heroCols = templateHero.GetComponentsInChildren<Collider2D>(true);
                for (int i = 0; i < heroCols.Length; i++)
                {
                    if (heroCols[i] != null)
                        Physics2D.IgnoreCollision(_sparCollider, heroCols[i], true);
                }
            }
            catch { }
        }

        private void BuildNativeTmpNameplate(HeroController templateHero)
        {
            try
            {
                if (_nameplateGo != null) return;
                float nameplateY = 1.65f;
                var heroBox = templateHero.GetComponent<BoxCollider2D>();
                if (heroBox != null && heroBox.size.y > 0.2f)
                    nameplateY = heroBox.offset.y + heroBox.size.y * 0.5f + 0.85f;
                _nameplateY = nameplateY;

                ResolveGameTmpFont();
                if (_cachedGameTmpFont != null && _cachedGameTmpMat != null)
                {
                    var npGo = new GameObject("Nameplate_TMP");
                    npGo.transform.SetParent(transform, false);
                    npGo.transform.localPosition = new Vector3(0f, nameplateY, -0.2f);
                    npGo.transform.localScale = new Vector3(0.11f, 0.11f, 1f);

                    var tmp = npGo.AddComponent<TextMeshPro>();
                    tmp.font = _cachedGameTmpFont;

                    // Clone directly from validated font material and assign via fontSharedMaterial
                    // (never call tmp.fontMaterial getter when m_sharedMaterial could be null).
                    _nameplateMatInstance = new Material(_cachedGameTmpMat);
                    tmp.fontSharedMaterial = _nameplateMatInstance;

                    tmp.text = PlayerName;
                    tmp.fontSize = 32f;
                    tmp.alignment = TextAlignmentOptions.Center;
                    tmp.color = new Color(0.96f, 0.88f, 0.64f, 0.96f);
                    tmp.textWrappingMode = TextWrappingModes.NoWrap;

                    if (_nameplateMatInstance != null)
                    {
                        if (_nameplateMatInstance.HasProperty(ShaderUtilities.ID_OutlineWidth))
                            _nameplateMatInstance.SetFloat(ShaderUtilities.ID_OutlineWidth, 0.22f);
                        if (_nameplateMatInstance.HasProperty(ShaderUtilities.ID_OutlineColor))
                            _nameplateMatInstance.SetColor(ShaderUtilities.ID_OutlineColor, new Color32(0, 0, 0, 235));
                    }

                    ApplyNameplateSorting(npGo.GetComponent<MeshRenderer>());
                    _nameplateGo = npGo;
                    return;
                }

                // Fallback: Silksong's UI uses localized UnityEngine.UI.Text (Font) which is ALWAYS loaded
                // with CJK + Latin glyphs from frame 0, even when no TMP_FontAsset material is active yet.
                ResolveGameUiFont();
                if (_cachedGameUiFont != null)
                {
                    var npGo = new GameObject("Nameplate_TextMesh");
                    npGo.transform.SetParent(transform, false);
                    npGo.transform.localPosition = new Vector3(0f, nameplateY, -0.2f);
                    npGo.transform.localScale = new Vector3(0.085f, 0.085f, 1f);

                    var tm = npGo.AddComponent<TextMesh>();
                    tm.font = _cachedGameUiFont;
                    tm.text = PlayerName;
                    tm.fontSize = 42;
                    tm.characterSize = 1f;
                    tm.anchor = TextAnchor.MiddleCenter;
                    tm.alignment = TextAlignment.Center;
                    tm.color = new Color(0.96f, 0.88f, 0.64f, 0.96f);

                    var mr = npGo.GetComponent<MeshRenderer>();
                    if (mr != null)
                    {
                        if (_cachedGameUiFont.material != null)
                            mr.sharedMaterial = _cachedGameUiFont.material;
                        ApplyNameplateSorting(mr);
                    }

                    _nameplateGo = npGo;
                    return;
                }
            }
            catch (Exception ex)
            {
                BridgeRuntime.Instance?.Log?.LogDebug($"BuildNativeTmpNameplate deferred: {ex.Message}");
            }
        }

        private void ApplyNameplateSorting(MeshRenderer? mr)
        {
            if (mr == null) return;
            int hudLayer = SortingLayer.NameToID("HUD");
            if (hudLayer != 0)
            {
                mr.sortingLayerID = hudLayer;
                mr.sortingOrder = 100;
                return;
            }

            var spriteMr = GetComponent<MeshRenderer>();
            if (spriteMr != null)
            {
                mr.sortingLayerID = spriteMr.sortingLayerID;
                mr.sortingOrder = spriteMr.sortingOrder + 50;
            }
            else
            {
                mr.sortingOrder = 500;
            }
        }

        private static void ResolveGameTmpFont()
        {
            if (_cachedGameTmpFont != null && _cachedGameTmpMat != null) return;
            _cachedGameTmpFont = null;
            _cachedGameTmpMat = null;
            try
            {
                // 1. Prefer a localized TMP_Text from Silksong's UIManager (checking both fontSharedMaterial and font.material)
                if (UIManager.instance != null)
                {
                    var uiTexts = UIManager.instance.GetComponentsInChildren<TMP_Text>(true);
                    TMP_FontAsset? fallbackUiFont = null;
                    Material? fallbackUiMat = null;
                    for (int i = 0; i < uiTexts.Length; i++)
                    {
                        var t = uiTexts[i];
                        if (t == null || t.font == null) continue;
                        Material? mat = t.fontSharedMaterial != null ? t.fontSharedMaterial : t.font.material;
                        if (mat == null) continue;
                        if (t.gameObject.activeInHierarchy)
                        {
                            _cachedGameTmpFont = t.font;
                            _cachedGameTmpMat = mat;
                            return;
                        }
                        if (fallbackUiFont == null)
                        {
                            fallbackUiFont = t.font;
                            fallbackUiMat = mat;
                        }
                    }
                    if (fallbackUiFont != null && fallbackUiMat != null)
                    {
                        _cachedGameTmpFont = fallbackUiFont;
                        _cachedGameTmpMat = fallbackUiMat;
                        return;
                    }
                }

                // 2. Fallback: localized TMP_Text anywhere in loaded resources
                var existingTexts = Resources.FindObjectsOfTypeAll<TMP_Text>();
                for (int i = 0; i < existingTexts.Length; i++)
                {
                    var t = existingTexts[i];
                    if (t == null || t.font == null) continue;
                    Material? mat = t.fontSharedMaterial != null ? t.fontSharedMaterial : t.font.material;
                    if (mat == null) continue;
                    string n = t.font.name ?? string.Empty;
                    if (n.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("SC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("ZH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _cachedGameTmpFont = t.font;
                        _cachedGameTmpMat = mat;
                        return;
                    }
                }

                // 3. Last resort: any loaded Silksong TMP_FontAsset with a valid material
                var assets = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                for (int i = 0; i < assets.Length; i++)
                {
                    if (assets[i] != null && assets[i].material != null)
                    {
                        _cachedGameTmpFont = assets[i];
                        _cachedGameTmpMat = assets[i].material;
                        return;
                    }
                }
            }
            catch { }
        }

        public static Font? GetCachedGameUiFont()
        {
            ResolveGameUiFont();
            return _cachedGameUiFont;
        }

        public static Color GetPlayerAccentColor(uint playerId, float cloakHueShift)
        {
            if (Mathf.Abs(cloakHueShift) > 0.005f)
            {
                float h = Mathf.Repeat(cloakHueShift, 1f);
                return Color.HSVToRGB(h, 0.72f, 0.98f);
            }
            // Distinct high-contrast fallback colors when peer uses default crimson cloak
            return (playerId % 5) switch
            {
                0 => new Color(0.30f, 0.85f, 1.00f, 0.98f), // Glacier Cyan
                1 => new Color(0.95f, 0.36f, 0.42f, 0.98f), // Host Crimson
                2 => new Color(0.30f, 0.85f, 1.00f, 0.98f), // Glacier Cyan
                3 => new Color(0.35f, 0.88f, 0.56f, 0.98f), // Moss Emerald
                _ => new Color(0.75f, 0.52f, 1.00f, 0.98f), // Silk Violet
            };
        }

        private static void ResolveGameUiFont()
        {
            if (_cachedGameUiFont != null && _cachedGameUiFont.material != null) return;
            _cachedGameUiFont = null;
            try
            {
                if (UIManager.instance != null)
                {
                    var uiTexts = UIManager.instance.GetComponentsInChildren<Text>(true);
                    for (int i = 0; i < uiTexts.Length; i++)
                    {
                        var t = uiTexts[i];
                        if (t != null && t.font != null && t.font.material != null)
                        {
                            _cachedGameUiFont = t.font;
                            return;
                        }
                    }
                }

                var allFonts = Resources.FindObjectsOfTypeAll<Font>();
                for (int i = 0; i < allFonts.Length; i++)
                {
                    var f = allFonts[i];
                    if (f == null || f.material == null) continue;
                    string n = f.name ?? string.Empty;
                    if (n.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("SC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Perpetua", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _cachedGameUiFont = f;
                        return;
                    }
                }
                for (int i = 0; i < allFonts.Length; i++)
                {
                    if (allFonts[i] != null && allFonts[i].material != null)
                    {
                        _cachedGameUiFont = allFonts[i];
                        return;
                    }
                }
            }
            catch { }
        }

        private void CloneVisualSubtree(Transform heroRoot)
        {
            var anims = heroRoot.GetComponentsInChildren<tk2dSpriteAnimator>(true);
            for (int i = 0; i < anims.Length; i++)
            {
                var src = anims[i];
                if (src == null || src.transform == heroRoot || src.Library == null) continue;

                string relPath = GetRelativePath(heroRoot, src.transform);
                if (string.IsNullOrEmpty(relPath) || _subAnims.ContainsKey(relPath)) continue;

                var mirror = EnsureChildPath(transform, heroRoot, src.transform);
                mirror.layer = src.gameObject.layer;
                var srcSprite = src.GetComponent<tk2dBaseSprite>();
                var srcMesh = src.GetComponent<MeshRenderer>();

                if (srcSprite != null && mirror.GetComponent<tk2dBaseSprite>() == null)
                {
                    var sp = mirror.AddComponent<tk2dSprite>();
                    sp.SetSprite(srcSprite.Collection, srcSprite.spriteId);
                    sp.scale = srcSprite.scale;
                    sp.FlipX = srcSprite.FlipX;
                    sp.FlipY = srcSprite.FlipY;
                    sp.color = srcSprite.color;
                    sp.SortingOrder = srcSprite.SortingOrder;
                }

                var anim = mirror.GetComponent<tk2dSpriteAnimator>() ?? mirror.AddComponent<tk2dSpriteAnimator>();
                anim.Library = src.Library;

                var mr = mirror.GetComponent<MeshRenderer>();
                if (mr != null && srcMesh != null)
                {
                    mr.sortingLayerID = srcMesh.sortingLayerID;
                    mr.sortingOrder = srcMesh.sortingOrder;
                }

                mirror.SetActive(false);
                var entry = new SubAnimEntry { Go = mirror, Animator = anim, Renderer = mr };
                _subAnims[relPath] = entry;
                _subAnimList.Add(entry);
            }

            // Use an inactive staging parent so cloned ParticleSystem objects never run Awake/OnEnable
            // on stripped gameplay scripts (PlayMakerFSM, AudioSource, colliders) during Instantiate.
            var staging = new GameObject("_BT_ParticleStaging");
            staging.SetActive(false);
            try
            {
                var particles = heroRoot.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < particles.Length; i++)
                {
                    var srcPs = particles[i];
                    if (srcPs == null || srcPs.transform == heroRoot) continue;
                    // Skip nested child ParticleSystems whose ancestor already has a ParticleSystem (already cloned with it).
                    if (srcPs.transform.parent != null && srcPs.transform.parent != heroRoot &&
                        srcPs.transform.parent.GetComponentInParent<ParticleSystem>() != null &&
                        srcPs.transform.parent.GetComponentInParent<ParticleSystem>().transform != heroRoot)
                    {
                        continue;
                    }
                    string relPath = GetRelativePath(heroRoot, srcPs.transform);
                    if (string.IsNullOrEmpty(relPath) || _subParticles.ContainsKey(relPath)) continue;

                    var clone = Instantiate(srcPs.gameObject, staging.transform);
                    clone.name = srcPs.gameObject.name;
                    StripNonVisualComponentsImmediate(clone);

                    var parentDst = srcPs.transform.parent == null || srcPs.transform.parent == heroRoot
                        ? transform
                        : EnsureChildPath(transform, heroRoot, srcPs.transform.parent).transform;
                    clone.transform.SetParent(parentDst, false);
                    clone.transform.localPosition = srcPs.transform.localPosition;
                    clone.transform.localRotation = srcPs.transform.localRotation;
                    clone.transform.localScale = srcPs.transform.localScale;
                    clone.SetActive(false);

                    var ps = clone.GetComponent<ParticleSystem>();
                    if (ps != null)
                    {
                        var main = ps.main;
                        main.playOnAwake = false;
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        _subParticles[relPath] = ps;
                    }
                }

                // Mirror toggle-activated SpriteRenderer visual nodes (Silk Spear, Drifter's Cloak, Brolly Spike, NA Charge, etc.)
                var spriteRenderers = heroRoot.GetComponentsInChildren<SpriteRenderer>(true);
                for (int i = 0; i < spriteRenderers.Length; i++)
                {
                    var srcSr = spriteRenderers[i];
                    if (srcSr == null || srcSr.transform == heroRoot) continue;
                    if (srcSr.GetComponent<tk2dSpriteAnimator>() != null) continue;
                    string relPath = GetRelativePath(heroRoot, srcSr.transform);
                    if (string.IsNullOrEmpty(relPath) || _subAnims.ContainsKey(relPath) ||
                        _subParticles.ContainsKey(relPath) || _subToggleVisuals.ContainsKey(relPath))
                    {
                        continue;
                    }

                    var mirror = EnsureChildPath(transform, heroRoot, srcSr.transform);
                    mirror.layer = srcSr.gameObject.layer;
                    var dstSr = mirror.GetComponent<SpriteRenderer>() ?? mirror.AddComponent<SpriteRenderer>();
                    dstSr.sprite = srcSr.sprite;
                    dstSr.color = srcSr.color;
                    dstSr.flipX = srcSr.flipX;
                    dstSr.flipY = srcSr.flipY;
                    dstSr.sortingLayerID = srcSr.sortingLayerID;
                    dstSr.sortingOrder = srcSr.sortingOrder;
                    if (srcSr.sharedMaterial != null)
                        dstSr.sharedMaterial = srcSr.sharedMaterial;
                    dstSr.enabled = false;
                    if (mirror.transform.childCount == 0)
                        mirror.SetActive(false);
                    _subToggleVisuals[relPath] = dstSr;
                }
            }
            finally
            {
                Destroy(staging);
            }
        }

        private static GameObject EnsureChildPath(Transform dstRoot, Transform srcRoot, Transform srcTarget)
        {
            var chain = new List<Transform>(8);
            Transform cur = srcTarget;
            while (cur != null && cur != srcRoot)
            {
                chain.Add(cur);
                cur = cur.parent;
            }
            Transform parent = dstRoot;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                Transform s = chain[i];
                Transform? existing = parent.Find(s.name);
                if (existing == null)
                {
                    var child = new GameObject(s.name);
                    child.transform.SetParent(parent, false);
                    child.transform.localPosition = s.localPosition;
                    child.transform.localRotation = s.localRotation;
                    child.transform.localScale = s.localScale;
                    existing = child.transform;
                }
                parent = existing;
            }
            return parent.gameObject;
        }

        private static void StripNonVisualComponentsImmediate(GameObject root)
        {
            foreach (var col in root.GetComponentsInChildren<Collider2D>(true)) DestroyImmediate(col);
            foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true)) DestroyImmediate(rb);
            foreach (var audio in root.GetComponentsInChildren<AudioSource>(true)) DestroyImmediate(audio);
            foreach (var anim in root.GetComponentsInChildren<Animator>(true)) DestroyImmediate(anim);
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.StartsWith("tk2d", StringComparison.Ordinal)) continue;
                DestroyImmediate(mb);
            }
        }

        private static void CacheCrestLibraries(HeroController templateHero)
        {
            if (_cachedWindyAnimLib == null && templateHero != null && WindyAnimLibField != null)
            {
                try
                {
                    var heroAnimCtrl = templateHero.GetComponent<HeroAnimationController>();
                    if (heroAnimCtrl != null)
                        _cachedWindyAnimLib = WindyAnimLibField.GetValue(heroAnimCtrl) as tk2dSpriteAnimation;
                }
                catch { }
            }

            if (AllDiscoveredCrests.Count > 0) return;
            try
            {
                var crests = ToolItemManager.GetAllCrests();
                if (crests == null) return;
                foreach (var crest in crests)
                {
                    if (crest == null) continue;
                    AllDiscoveredCrests.Add(crest);
                    ToolCrestId mapped = CrestCatalog.FromName(crest.name);
                    if (mapped != ToolCrestId.Unknown && !CrestCache.ContainsKey(mapped))
                        CrestCache[mapped] = crest;
                }
            }
            catch { }
        }

        public static string GetRelativePath(Transform root, Transform target)
        {
            if (target == null || target == root) return string.Empty;
            var parts = new List<string>(6);
            Transform? cur = target;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            if (cur != root) return string.Empty;
            parts.Reverse();
            return string.Join("/", parts);
        }

        public static void SpawnClashSpark(Vector3 pos, float direction)
        {
            var localHero = BridgeRuntime.Instance?.PlayerSync.LocalHero;
            float sparkZ = localHero != null ? localHero.transform.position.z - 0.05f : pos.z - 0.05f;
            var go = new GameObject("BT_SparSpark");
            go.transform.position = new Vector3(pos.x, pos.y, sparkZ);
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration = 0.22f;
            main.loop = false;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.12f, 0.24f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(4f, 11f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.08f, 0.16f);
            main.startColor = new Color(1f, 0.93f, 0.65f, 1f);
            main.stopAction = ParticleSystemStopAction.Destroy;

            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = 0f;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 12) });

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 38f;
            shape.radius = 0.08f;
            go.transform.rotation = Quaternion.Euler(0f, 0f, direction);

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                if (_cachedSparkMat == null)
                {
                    var shader = Shader.Find("Sprites/Default");
                    if (shader != null)
                        _cachedSparkMat = new Material(shader);
                }
                if (_cachedSparkMat != null)
                    rend.sharedMaterial = _cachedSparkMat;
                if (SortingLayer.NameToID("Effects") != 0)
                {
                    rend.sortingLayerName = "Effects";
                    rend.sortingOrder = 50;
                }
                else if (localHero != null)
                {
                    var heroMr = localHero.GetComponent<MeshRenderer>();
                    if (heroMr != null)
                    {
                        rend.sortingLayerID = heroMr.sortingLayerID;
                        rend.sortingOrder = heroMr.sortingOrder + 5;
                    }
                }
            }
            ps.Play();
        }

        public static void PlayClashAudio(Vector3 pos)
        {
            if (_cachedClashClip == null)
            {
                var clips = Resources.FindObjectsOfTypeAll<AudioClip>();
                for (int i = 0; i < clips.Length; i++)
                {
                    var c = clips[i];
                    if (c == null) continue;
                    if (c.name.IndexOf("parry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        c.name.IndexOf("tink", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        c.name.IndexOf("sword_hit", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _cachedClashClip = c;
                        break;
                    }
                }
            }
            if (_cachedClashClip != null)
                AudioSource.PlayClipAtPoint(_cachedClashClip, pos, 0.55f);
        }
    }
}
