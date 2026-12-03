using System;
using System.Collections.Generic;
using BetterTogether.Native;
using TMPro;
using UnityEngine;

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
            if (rt == null || !rt.Session.IsActive || !rt.Config.EnableSparringHitbox.Value)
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
        private static readonly string[] CrestNames =
        {
            "Hunter_v3", "Reaper", "Wanderer", "Warrior", "Witch", "Toolmaster", "Spell",
        };

        private static readonly Dictionary<ToolCrestId, ToolCrest> CrestCache =
            new Dictionary<ToolCrestId, ToolCrest>();
        private static TMP_FontAsset? _cachedGameTmpFont;
        private static Material? _cachedGameTmpMat;
        private static AudioClip? _cachedClashClip;

        public uint PlayerId { get; private set; }
        public string PlayerName { get; private set; } = string.Empty;
        public bool IsVisible { get; private set; }

        private tk2dSprite? _sprite;
        private tk2dSpriteAnimator? _animator;
        private Vector3 _baseScale = Vector3.one;

        private readonly Dictionary<string, SubAnimEntry> _subAnims = new Dictionary<string, SubAnimEntry>(32);
        private readonly Dictionary<string, ParticleSystem> _subParticles = new Dictionary<string, ParticleSystem>(16);
        private readonly List<SubAnimEntry> _subAnimList = new List<SubAnimEntry>(32);

        private GameObject? _sparHitboxGo;
        private TextMeshPro? _nameplateTmp;
        private float _flashTimer;
        private Color _baseSpriteColor = new Color(0.95f, 0.97f, 1.0f, 0.96f);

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

            var avatar = root.AddComponent<RemotePlayerAvatar>();
            avatar.Initialize(playerId, playerName, templateHero);
            return avatar;
        }

        private void Initialize(uint playerId, string playerName, HeroController templateHero)
        {
            PlayerId = playerId;
            PlayerName = playerName;

            var heroSprite = templateHero.GetComponent<tk2dSprite>();
            var heroAnim = templateHero.GetComponent<tk2dSpriteAnimator>();
            var heroMesh = templateHero.GetComponent<MeshRenderer>();

            if (heroSprite != null)
            {
                _sprite = gameObject.AddComponent<tk2dSprite>();
                _sprite.SetSprite(heroSprite.Collection, heroSprite.spriteId);
                _sprite.color = _baseSpriteColor;
            }

            if (heroMesh != null)
            {
                var mr = gameObject.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    mr.sortingLayerID = heroMesh.sortingLayerID;
                    mr.sortingOrder = heroMesh.sortingOrder - 1;
                }
            }

            if (heroAnim != null)
            {
                _animator = gameObject.AddComponent<tk2dSpriteAnimator>();
                _animator.Library = heroAnim.Library;
                if (_animator.Library != null && _animator.Library.clips.Length > 0)
                    _animator.Play(_animator.Library.clips[0]);
            }

            _baseScale = new Vector3(
                Mathf.Abs(templateHero.transform.localScale.x) > 0.01f ? Mathf.Abs(templateHero.transform.localScale.x) : 1f,
                Mathf.Abs(templateHero.transform.localScale.y) > 0.01f ? Mathf.Abs(templateHero.transform.localScale.y) : 1f,
                1f);
            transform.localScale = _baseScale;

            CacheCrestLibraries();
            CloneVisualSubtree(templateHero.transform);
            BuildSparringHitbox();
            BuildNativeTmpNameplate();
            SetVisible(false);
        }

        public void SetVisible(bool visible)
        {
            IsVisible = visible;
            if (gameObject.activeSelf != visible)
                gameObject.SetActive(visible);
        }

        public void ApplyPose(in InterpolatedPose pose)
        {
            transform.position = new Vector3(pose.X, pose.Y, 0.004f);
            float sign = pose.ScaleX < 0f ? -1f : 1f;
            transform.localScale = new Vector3(_baseScale.x * sign, _baseScale.y, 1f);

            if (_nameplateTmp != null)
            {
                // Keep nameplate unflipped regardless of Hornet facing direction
                var npScale = _nameplateTmp.transform.localScale;
                _nameplateTmp.transform.localScale = new Vector3(Mathf.Abs(npScale.x) * sign, npScale.y, npScale.z);
                bool show = BridgeRuntime.Instance == null || BridgeRuntime.Instance.Config.ShowNameplates.Value;
                if (_nameplateTmp.gameObject.activeSelf != show)
                    _nameplateTmp.gameObject.SetActive(show);
            }
        }

        public void ApplyAnimation(string clipName, ToolCrestId crest, int startFrame, float fps)
        {
            if (_animator == null || string.IsNullOrEmpty(clipName)) return;

            tk2dSpriteAnimationClip? clip = null;
            if (crest != ToolCrestId.Unknown && CrestCache.TryGetValue(crest, out ToolCrest? toolCrest) &&
                toolCrest != null && toolCrest.HeroConfig != null)
            {
                clip = toolCrest.HeroConfig.GetAnimationClip(clipName);
            }

            if (clip == null)
                clip = _animator.GetClipByName(clipName);
            if (clip == null) return;

            if (fps > 0.01f)
                _animator.PlayFromFrame(clip, startFrame >= 0 ? startFrame : 0);
            else
                _animator.Play(clip);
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

            entry.Go.SetActive(true);
            if (entry.Renderer != null) entry.Renderer.enabled = true;
            entry.Animator.PlayFromFrame(clip, 0);
            float dur = durationSec > 0.02f ? durationSec : (clip.frames.Length / Mathf.Max(1f, clip.fps));
            entry.HideAtTime = Time.unscaledTime + Mathf.Clamp(dur, 0.08f, 3.0f);
        }

        public void ApplyParticle(string relativePath, bool playing)
        {
            if (!_subParticles.TryGetValue(relativePath, out ParticleSystem? ps) || ps == null) return;
            if (playing)
            {
                if (!ps.gameObject.activeSelf) ps.gameObject.SetActive(true);
                ps.Play(true);
            }
            else
            {
                ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            }
        }

        public void TriggerSparVisual(Vector3 hitPos, float direction)
        {
            _flashTimer = 0.14f;
            if (_sprite != null)
                _sprite.color = new Color(1.0f, 0.94f, 0.65f, 1.0f);

            SpawnClashSpark(hitPos, direction);
            PlayClashAudio(hitPos);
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
        }

        private void BuildSparringHitbox()
        {
            _sparHitboxGo = new GameObject("SparringHitbox");
            _sparHitboxGo.transform.SetParent(transform, false);
            _sparHitboxGo.transform.localPosition = new Vector3(0f, -0.15f, 0f);
            // Layer 11 = Enemies (attack-hittable by Hornet's NailSlash / Spells, non-blocking trigger)
            _sparHitboxGo.layer = 11;

            var col = _sparHitboxGo.AddComponent<BoxCollider2D>();
            col.isTrigger = true;
            col.size = new Vector2(0.85f, 1.45f);

            var responder = _sparHitboxGo.AddComponent<SparringHitResponder>();
            responder.TargetPlayerId = PlayerId;
            responder.OwnerAvatar = this;
        }

        private void BuildNativeTmpNameplate()
        {
            ResolveGameTmpFont();

            var npGo = new GameObject("Nameplate_TMP");
            npGo.transform.SetParent(transform, false);
            npGo.transform.localPosition = new Vector3(0f, 1.65f, -0.2f);
            npGo.transform.localScale = new Vector3(0.11f, 0.11f, 1f);

            var tmp = npGo.AddComponent<TextMeshPro>();
            if (_cachedGameTmpFont != null)
                tmp.font = _cachedGameTmpFont;
            if (_cachedGameTmpMat != null)
                tmp.fontSharedMaterial = _cachedGameTmpMat;

            tmp.text = PlayerName;
            tmp.fontSize = 32f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = new Color(0.96f, 0.88f, 0.64f, 0.96f);
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            if (tmp.fontSharedMaterial != null)
            {
                tmp.outlineWidth = 0.22f;
                tmp.outlineColor = new Color32(0, 0, 0, 235);
            }

            var mr = npGo.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sortingLayerName = "HUD";
                mr.sortingOrder = 100;
            }

            _nameplateTmp = tmp;
        }

        private static void ResolveGameTmpFont()
        {
            if (_cachedGameTmpFont != null) return;
            try
            {
                // Prefer Silksong's active localized TMP_Text font (matches current game language: ZH/EN/etc.)
                var existingTexts = Resources.FindObjectsOfTypeAll<TMP_Text>();
                for (int i = 0; i < existingTexts.Length; i++)
                {
                    var t = existingTexts[i];
                    if (t == null || t.font == null) continue;
                    string n = t.font.name ?? string.Empty;
                    if (n.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("SC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("ZH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _cachedGameTmpFont = t.font;
                        _cachedGameTmpMat = t.fontSharedMaterial;
                        return;
                    }
                }

                // Fallback: any loaded Silksong TMP_FontAsset
                var assets = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                for (int i = 0; i < assets.Length; i++)
                {
                    if (assets[i] != null)
                    {
                        _cachedGameTmpFont = assets[i];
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
                var srcSprite = src.GetComponent<tk2dSprite>();
                var srcMesh = src.GetComponent<MeshRenderer>();

                if (srcSprite != null && mirror.GetComponent<tk2dSprite>() == null)
                {
                    var sp = mirror.AddComponent<tk2dSprite>();
                    sp.SetSprite(srcSprite.Collection, srcSprite.spriteId);
                    sp.color = srcSprite.color;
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

            var particles = heroRoot.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < particles.Length; i++)
            {
                var srcPs = particles[i];
                if (srcPs == null || srcPs.transform == heroRoot) continue;
                string relPath = GetRelativePath(heroRoot, srcPs.transform);
                if (string.IsNullOrEmpty(relPath) || _subParticles.ContainsKey(relPath)) continue;

                var clone = Instantiate(srcPs.gameObject, transform);
                clone.name = srcPs.gameObject.name;
                clone.transform.localPosition = heroRoot.InverseTransformPoint(srcPs.transform.position);
                clone.transform.localRotation = srcPs.transform.localRotation;
                clone.transform.localScale = srcPs.transform.localScale;
                StripNonVisualComponents(clone);

                var ps = clone.GetComponent<ParticleSystem>();
                if (ps != null)
                {
                    var main = ps.main;
                    main.playOnAwake = false;
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    _subParticles[relPath] = ps;
                }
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

        private static void StripNonVisualComponents(GameObject root)
        {
            foreach (var col in root.GetComponentsInChildren<Collider2D>(true)) Destroy(col);
            foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true)) Destroy(rb);
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.StartsWith("tk2d", StringComparison.Ordinal)) continue;
                Destroy(mb);
            }
        }

        private static void CacheCrestLibraries()
        {
            if (CrestCache.Count >= CrestNames.Length) return;
            for (int i = 0; i < CrestNames.Length; i++)
            {
                ToolCrestId id = (ToolCrestId)(i + 1);
                if (CrestCache.ContainsKey(id)) continue;
                try
                {
                    ToolCrest crest = ToolItemManager.GetCrestByName(CrestNames[i]);
                    if (crest != null)
                        CrestCache[id] = crest;
                }
                catch { }
            }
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
            var go = new GameObject("BT_SparSpark");
            go.transform.position = new Vector3(pos.x, pos.y, -0.1f);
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
                rend.material = new Material(Shader.Find("Sprites/Default"));
                rend.sortingLayerName = "Effects";
                rend.sortingOrder = 50;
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
