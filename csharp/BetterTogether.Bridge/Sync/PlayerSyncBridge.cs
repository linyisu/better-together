using System;
using System.Collections.Generic;
using BetterTogether.Bridge.Interop;
using BetterTogether.Native;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Thin C# bridge for local Hornet motion/animation/sub-VFX capture and applying
    /// Rust-interpolated poses, animations, and non-damaging sparring knockback feedback.
    /// Zero per-frame FindObjectOfType calls on the hot path.
    /// </summary>
    public sealed class PlayerSyncBridge
    {
        private const float MaxContinuousMoveSpeed = 80f;
        private const float StopRepeatDurationSec = 0.15f;
        private const float MotionIdleHeartbeatSec = 0.5f;
        private const float AnimLoopReconcileHeartbeatSec = 0.35f;
        private const float MoveEpsilonSq = 0.000025f;
        private const int TrailCapacity = 4;

        private static readonly Dictionary<tk2dSpriteAnimationClip, string> ClipWireSpecCache =
            new Dictionary<tk2dSpriteAnimationClip, string>(128);

        private struct TrailSample
        {
            public Vector2 Pos;
            public float Time;
        }

        private sealed class ActiveSubAnimState
        {
            public tk2dSpriteAnimator? Animator;
            public string LastClip = string.Empty;
            public int LastFrame = -1;
        }

        private readonly BridgeRuntime _runtime;
        private HeroController? _cachedHero;
        private Rigidbody2D? _cachedRb;
        private tk2dSprite? _cachedHeroSprite;
        private tk2dSpriteAnimator? _cachedHeroAnimator;
        private HeroAnimationController? _cachedHeroAnimCtrl;
        private MeshRenderer? _cachedHeroMeshRenderer;
        private Transform? _harpoonNeedleTransform;
        private bool _lastHeroMeshVisible = true;
        private float _heroHiddenSince = -1f;

        private string _lastSceneName = string.Empty;
        private uint _motionSeq;
        private float _lastMotionSentTime;
        private Vector2 _lastSentPos;
        private float _lastSentScaleX;
        private float _lastMotionForceTime = -10f;
        private float _stopRepeatUntil;
        private bool _wasTimeFrozen;
        private bool _wasPausedMenu;
        private float _localFlashTimer;
        private Color _localBaseColor = Color.white;

        private readonly TrailSample[] _trail = new TrailSample[TrailCapacity];
        private int _trailCount;
        private int _trailHead;

        private readonly Dictionary<ParticleSystem, bool> _trackedParticles = new Dictionary<ParticleSystem, bool>(16);
        private readonly List<(ParticleSystem ps, string path)> _trackedParticleList = new List<(ParticleSystem, string)>(16);
        private readonly List<(SpriteRenderer sr, string path)> _trackedToggleSpriteList = new List<(SpriteRenderer, string)>(32);
        private readonly Dictionary<SpriteRenderer, bool> _trackedToggleSprites = new Dictionary<SpriteRenderer, bool>(32);
        private readonly Dictionary<uint, float> _avatarRetryAfter = new Dictionary<uint, float>(8);
        private readonly Dictionary<string, ActiveSubAnimState> _activeSubAnims = new Dictionary<string, ActiveSubAnimState>(16);
        private readonly List<string> _endedSubAnims = new List<string>(8);

        // Same-frame deduplication for PlayMaker actions like Tk2dPlayAnimationWait (Play + PlayFromFrame(0))
        private int _lastMainAnimFrameCount = -1;
        private string _lastMainAnimClip = string.Empty;
        private int _lastMainAnimStartFrame = -1;
        private float _lastMainAnimFps;
        private string _lastObservedClipSpec = string.Empty;
        private float _lastAnimHeartbeatTime = -10f;

        public HeroController? LocalHero => _cachedHero;
        public Transform? LocalHarpoonNeedleTemplate => _harpoonNeedleTransform;

        public PlayerSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _lastSceneName = string.Empty;
            _motionSeq = 0;
            _lastMotionForceTime = -10f;
            _stopRepeatUntil = 0f;
            _wasTimeFrozen = false;
            _wasPausedMenu = false;
            _trailCount = 0;
            _trailHead = 0;
            _cachedHero = null;
            _cachedRb = null;
            _cachedHeroSprite = null;
            _cachedHeroAnimator = null;
            _cachedHeroAnimCtrl = null;
            _cachedHeroMeshRenderer = null;
            _harpoonNeedleTransform = null;
            _lastHeroMeshVisible = true;
            _heroHiddenSince = -1f;
            _trackedParticles.Clear();
            _trackedParticleList.Clear();
            _trackedToggleSprites.Clear();
            _trackedToggleSpriteList.Clear();
            _avatarRetryAfter.Clear();
            _activeSubAnims.Clear();
            _endedSubAnims.Clear();
            _lastMainAnimFrameCount = -1;
            _lastMainAnimClip = string.Empty;
            _lastMainAnimStartFrame = -1;
            _lastMainAnimFps = 0f;
            _lastObservedClipSpec = string.Empty;
            _lastAnimHeartbeatTime = -10f;
        }

        public void ForceSendCurrentScene()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;
            _lastSceneName = sceneName;
            _runtime.Session.CurrentSceneName = sceneName;
            _runtime.Session.CurrentSceneId = NativeEngine.ComputeSceneId(sceneName);
            _lastObservedClipSpec = string.Empty;
            _lastAnimHeartbeatTime = -10f;
            RefreshHeroCache();

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalSceneChanged,
                TextA = sceneName,
            });
        }

        public void BroadcastCurrentMainAnimImmediate()
        {
            _lastObservedClipSpec = string.Empty;
            _lastAnimHeartbeatTime = -10f;
        }

        public void TickCollect()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (!string.IsNullOrEmpty(sceneName) && sceneName != _lastSceneName)
            {
                _lastSceneName = sceneName;
                _runtime.Session.CurrentSceneName = sceneName;
                _runtime.Session.CurrentSceneId = NativeEngine.ComputeSceneId(sceneName);
                _runtime.Contraptions.OnLocalSceneChanged(_runtime.Session.CurrentSceneId);
                _runtime.VfxSync.Reset();
                RefreshHeroCache();
                RefreshAvatarVisibilities();

                if (_runtime.Session.IsActive)
                {
                    _wasPausedMenu = false;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalSceneChanged,
                        TextA = sceneName,
                    });
                }
            }

            if (_cachedHero == null)
                RefreshHeroCache();

            if (!_runtime.Session.IsActive || _cachedHero == null)
                return;

            // 0. Hand over SceneOwner authority immediately when local player pauses while a teammate is active in this room!
            bool isPausedMenu = GameManager.instance != null && GameManager.instance.isPaused;
            if (isPausedMenu != _wasPausedMenu)
            {
                _wasPausedMenu = isPausedMenu;
                if (!string.IsNullOrEmpty(_lastSceneName))
                {
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalSceneChanged,
                        TextA = (isPausedMenu ? "@pause:1:" : "@pause:0:") + _lastSceneName,
                    });
                }
            }

            // 1. Stream motion snapshot at configured Hz (interpolated in Rust!)
            int hz = Mathf.Clamp(_runtime.Config.PlayerSyncHz.Value, 15, 60);
            float interval = 1f / hz;
            float now = Time.unscaledTime;
            bool isTimeFrozen = IsSimulationFrozen();
            if (isTimeFrozen != _wasTimeFrozen)
            {
                _wasTimeFrozen = isTimeFrozen;
                if (isTimeFrozen)
                {
                    // Reset trail and immediately flush zero-velocity stop snapshots on pause entry!
                    _trailCount = 0;
                    _trailHead = 0;
                    _stopRepeatUntil = now + StopRepeatDurationSec;
                    _lastMotionSentTime = -10f;
                }
            }

            if (now - _lastMotionSentTime >= interval)
            {
                _lastMotionSentTime = now;
                Vector3 pos = _cachedHero.transform.position;
                Vector2 pos2 = new Vector2(pos.x, pos.y);

                Vector2 vel;
                if (isTimeFrozen)
                {
                    vel = Vector2.zero;
                }
                else
                {
                    bool hadTrail = _trailCount >= 2;
                    RecordTrailSample(pos2, now);

                    // Compute true world-space velocity from position trail. Only fall back to Rigidbody2D
                    // on the very first frame before 2 trail samples exist — NEVER overwrite a measured (0,0)
                    // displacement with non-zero rb.linearVelocity (e.g. gravity pressing into ground/wall or pause)!
                    vel = SampleVelocityFromTrail();
                    if (!hadTrail && vel.sqrMagnitude <= 0.0001f && _cachedRb != null)
                    {
                        Vector2 rbVel = _cachedRb.linearVelocity;
                        if (rbVel.sqrMagnitude <= MaxContinuousMoveSpeed * MaxContinuousMoveSpeed)
                            vel = rbVel;
                    }
                }

                float scaleX = _cachedHero.transform.localScale.x < 0f ? -1f : 1f;
                float dx = pos2.x - _lastSentPos.x;
                float dy = pos2.y - _lastSentPos.y;
                bool moved = (dx * dx + dy * dy) > MoveEpsilonSq || vel.sqrMagnitude > 0.0001f || scaleX != _lastSentScaleX;

                if (moved)
                {
                    _stopRepeatUntil = now + StopRepeatDurationSec;
                }

                bool shouldSend = moved || now < _stopRepeatUntil || (now - _lastMotionForceTime) >= MotionIdleHeartbeatSec;
                if (shouldSend)
                {
                    _lastSentPos = pos2;
                    _lastSentScaleX = scaleX;
                    _lastMotionForceTime = now;

                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalPlayerMotion,
                        SceneId = _runtime.Session.CurrentSceneId,
                        Snapshot = new MotionSnapshot
                        {
                            Seq = ++_motionSeq,
                            TimestampMs = (uint)(now * 1000f),
                            X = pos2.x,
                            Y = pos2.y,
                            Vx = vel.x,
                            Vy = vel.y,
                            ScaleX = scaleX,
                        },
                    });
                }
            }

            // 1a. Reconcile active main animation clip (catches direct currentClip mutations, missed unreliable edge
            // packets across unfocused stalls, and late peer room entry via an idempotent startFrame=-1 loop heartbeat).
            if (_cachedHeroAnimator != null)
            {
                var curClip = _cachedHeroAnimator.CurrentClip;
                if (curClip != null && !string.IsNullOrEmpty(curClip.name))
                {
                    string curSpec = ResolveClipWireSpec(curClip);
                    float curFps = _cachedHeroAnimator.ClipFps > 0.01f ? _cachedHeroAnimator.ClipFps : curClip.fps;
                    if (!string.Equals(curSpec, _lastObservedClipSpec, StringComparison.Ordinal))
                    {
                        _lastObservedClipSpec = curSpec;
                        _lastAnimHeartbeatTime = now;
                        _runtime.EnqueueEvent(new BridgeEvent
                        {
                            Kind = BridgeEventKind.LocalPlayerAnim,
                            SceneId = _runtime.Session.CurrentSceneId,
                            TextA = curSpec,
                            Crest = DetectCurrentCrest(),
                            IntA = 0,
                            FloatA = curFps,
                        });
                    }
                    else
                    {
                        bool isLoop = curClip.wrapMode == tk2dSpriteAnimationClip.WrapMode.Loop ||
                                      curClip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection;
                        if (isLoop && (now - _lastAnimHeartbeatTime) >= AnimLoopReconcileHeartbeatSec)
                        {
                            _lastAnimHeartbeatTime = now;
                            _runtime.EnqueueEvent(new BridgeEvent
                            {
                                Kind = BridgeEventKind.LocalPlayerAnim,
                                SceneId = _runtime.Session.CurrentSceneId,
                                TextA = curSpec,
                                Crest = DetectCurrentCrest(),
                                IntA = -1,
                                FloatA = curFps,
                            });
                        }
                    }
                }
            }

            // 1b. Emit explicit stop notifications for sub-animations that disabled/finished
            if (_activeSubAnims.Count > 0)
            {
                _endedSubAnims.Clear();
                foreach (var kv in _activeSubAnims)
                {
                    var anim = kv.Value.Animator;
                    if (anim == null || !anim.gameObject.activeInHierarchy || !anim.Playing)
                        _endedSubAnims.Add(kv.Key);
                }
                for (int i = 0; i < _endedSubAnims.Count; i++)
                {
                    string rel = _endedSubAnims[i];
                    _activeSubAnims.Remove(rel);
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalPlayerSubAnim,
                        SceneId = _runtime.Session.CurrentSceneId,
                        TextA = rel,
                        TextB = string.Empty,
                        BoolA = false,
                        FloatA = 0f,
                    });
                }
            }

            // 2. Track sustained HeroHidden state (grabbed by boss, Bellway transit, cutscene bed) + detached Harpoon Needle.
            // Debounce hidden transition by 0.18s so 30Hz damage i-frame mesh blink never emits false-hide packets!
            bool rawMeshVisible = _cachedHeroMeshRenderer == null || _cachedHeroMeshRenderer.enabled;
            bool heroVisible;
            if (rawMeshVisible)
            {
                _heroHiddenSince = -1f;
                heroVisible = true;
            }
            else
            {
                if (_heroHiddenSince < 0f)
                    _heroHiddenSince = now;
                heroVisible = (now - _heroHiddenSince) < 0.18f;
            }

            if (heroVisible != _lastHeroMeshVisible)
            {
                _lastHeroMeshVisible = heroVisible;
                _runtime.EnqueueEvent(new BridgeEvent
                {
                    Kind = BridgeEventKind.LocalPlayerParticle,
                    SceneId = _runtime.Session.CurrentSceneId,
                    TextA = RemotePlayerAvatar.HeroMainVisibleToken,
                    BoolA = heroVisible,
                });
            }

            _runtime.VfxSync.UpdateDetachedHarpoon(_harpoonNeedleTransform, _cachedHero.transform);

            // 3. Track local Hornet child ParticleSystem & toggle-activated SpriteRenderer transitions (Silk Spear, Drifter's Cloak, etc.)
            for (int i = 0; i < _trackedParticleList.Count; i++)
            {
                var (ps, path) = _trackedParticleList[i];
                if (ps == null) continue;
                bool playing = ps.isPlaying && ps.gameObject.activeInHierarchy;
                if (_trackedParticles.TryGetValue(ps, out bool wasPlaying) && wasPlaying != playing)
                {
                    _trackedParticles[ps] = playing;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalPlayerParticle,
                        SceneId = _runtime.Session.CurrentSceneId,
                        TextA = path,
                        BoolA = playing,
                    });
                }
            }

            for (int i = 0; i < _trackedToggleSpriteList.Count; i++)
            {
                var (sr, path) = _trackedToggleSpriteList[i];
                if (sr == null) continue;
                // Skip if currently detached from hero (e.g. Harpoon Needle handled above)
                if (!sr.transform.IsChildOf(_cachedHero.transform)) continue;
                bool active = sr.enabled && sr.gameObject.activeInHierarchy;
                if (_trackedToggleSprites.TryGetValue(sr, out bool wasActive) && wasActive != active)
                {
                    _trackedToggleSprites[sr] = active;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalPlayerParticle,
                        SceneId = _runtime.Session.CurrentSceneId,
                        TextA = path,
                        BoolA = active,
                    });
                }
            }
        }

        public void TickApply()
        {
            if (_localFlashTimer > 0f)
            {
                _localFlashTimer -= Time.deltaTime;
                if (_localFlashTimer <= 0f && _cachedHeroSprite != null)
                    _cachedHeroSprite.color = _localBaseColor;
            }
        }

        public void OnLocalMainAnimPlayed(tk2dSpriteAnimationClip clip, int startFrame, float fps)
        {
            if (!_runtime.Session.IsActive || clip == null || string.IsNullOrEmpty(clip.name)) return;
            string wireSpec = ResolveClipWireSpec(clip);

            int fc = Time.frameCount;
            if (fc == _lastMainAnimFrameCount &&
                wireSpec == _lastMainAnimClip &&
                startFrame == _lastMainAnimStartFrame &&
                Mathf.Approximately(fps, _lastMainAnimFps))
            {
                return;
            }
            _lastMainAnimFrameCount = fc;
            _lastMainAnimClip = wireSpec;
            _lastMainAnimStartFrame = startFrame;
            _lastMainAnimFps = fps;
            _lastObservedClipSpec = wireSpec;
            _lastAnimHeartbeatTime = Time.unscaledTime;

            // Flush facing/position immediately when a burst animation (Dash, Harpoon, Slash) begins
            // after a direction flip so the remote avatar faces the right way on frame 0 of the clip!
            if (_cachedHero != null)
            {
                float scaleX = _cachedHero.transform.localScale.x < 0f ? -1f : 1f;
                if (scaleX != _lastSentScaleX)
                {
                    Vector3 pos = _cachedHero.transform.position;
                    Vector2 vel = IsSimulationFrozen()
                        ? Vector2.zero
                        : (_trailCount >= 2 ? SampleVelocityFromTrail() : (_cachedRb != null ? _cachedRb.linearVelocity : Vector2.zero));
                    _lastSentPos = new Vector2(pos.x, pos.y);
                    _lastSentScaleX = scaleX;
                    _lastMotionSentTime = Time.unscaledTime;
                    _lastMotionForceTime = _lastMotionSentTime;
                    _runtime.EnqueueEvent(new BridgeEvent
                    {
                        Kind = BridgeEventKind.LocalPlayerMotion,
                        SceneId = _runtime.Session.CurrentSceneId,
                        Snapshot = new MotionSnapshot
                        {
                            Seq = ++_motionSeq,
                            TimestampMs = (uint)(Time.unscaledTime * 1000f),
                            X = pos.x,
                            Y = pos.y,
                            Vx = vel.x,
                            Vy = vel.y,
                            ScaleX = scaleX,
                        },
                    });
                }
            }

            ToolCrestId crest = DetectCurrentCrest();

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerAnim,
                SceneId = _runtime.Session.CurrentSceneId,
                TextA = wireSpec,
                Crest = crest,
                IntA = startFrame,
                FloatA = fps,
            });
        }

        private string ResolveClipWireSpec(tk2dSpriteAnimationClip clip)
        {
            if (ClipWireSpecCache.TryGetValue(clip, out string? cached))
                return cached;

            string rawName = clip.name;
            tk2dSpriteAnimation? baseLib = _cachedHeroAnimator != null ? _cachedHeroAnimator.Library : null;
            if (baseLib != null && ReferenceEquals(baseLib.GetClipByName(rawName), clip))
            {
                ClipWireSpecCache[clip] = rawName;
                return rawName;
            }

            // Check active HeroControllerConfig.heroAnimOverrideLib (story weakened / cloakless / cursed / crest overrides)
            if (_cachedHeroAnimCtrl != null)
            {
                HeroControllerConfig? cfg = GameInterop.HeroAnimConfig != null ? GameInterop.HeroAnimConfig(_cachedHeroAnimCtrl) : null;
                tk2dSpriteAnimation? overrideLib = cfg != null && GameInterop.HeroConfigOverrideLib != null
                    ? GameInterop.HeroConfigOverrideLib(cfg)
                    : null;
                if (overrideLib != null && !string.IsNullOrEmpty(overrideLib.name) &&
                    ReferenceEquals(overrideLib.GetClipByName(rawName), clip))
                {
                    string spec = $"{overrideLib.name}|{rawName}";
                    ClipWireSpecCache[clip] = spec;
                    return spec;
                }

                tk2dSpriteAnimation? windyLib = GameInterop.HeroAnimWindyLib != null
                    ? GameInterop.HeroAnimWindyLib(_cachedHeroAnimCtrl)
                    : null;
                if (windyLib != null && !string.IsNullOrEmpty(windyLib.name) &&
                    ReferenceEquals(windyLib.GetClipByName(rawName), clip))
                {
                    string spec = $"{windyLib.name}|{rawName}";
                    ClipWireSpecCache[clip] = spec;
                    return spec;
                }
            }

            // General fallback: discover owning tk2dSpriteAnimation library once and cache forever in O(1)
            try
            {
                var libs = Resources.FindObjectsOfTypeAll<tk2dSpriteAnimation>();
                for (int i = 0; i < libs.Length; i++)
                {
                    var lib = libs[i];
                    if (lib == null || lib == baseLib || string.IsNullOrEmpty(lib.name)) continue;
                    if (ReferenceEquals(lib.GetClipByName(rawName), clip))
                    {
                        string spec = $"{lib.name}|{rawName}";
                        ClipWireSpecCache[clip] = spec;
                        return spec;
                    }
                }
            }
            catch { }

            ClipWireSpecCache[clip] = rawName;
            return rawName;
        }

        public void OnLocalSubAnimPlayed(Transform animTransform, string clipName, float durationSec)
        {
            if (!_runtime.Session.IsActive || _cachedHero == null || string.IsNullOrEmpty(clipName)) return;
            string relPath = RemotePlayerAvatar.GetRelativePath(_cachedHero.transform, animTransform);
            if (string.IsNullOrEmpty(relPath)) return;

            int fc = Time.frameCount;
            if (!_activeSubAnims.TryGetValue(relPath, out var state))
            {
                state = new ActiveSubAnimState
                {
                    Animator = animTransform.GetComponent<tk2dSpriteAnimator>(),
                };
                _activeSubAnims[relPath] = state;
            }

            if (state.LastFrame == fc && state.LastClip == clipName)
                return;
            state.LastFrame = fc;
            state.LastClip = clipName;

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerSubAnim,
                SceneId = _runtime.Session.CurrentSceneId,
                TextA = relPath,
                TextB = clipName,
                BoolA = true,
                FloatA = durationSec,
            });
        }

        private void RecordTrailSample(Vector2 pos, float time)
        {
            _trail[_trailHead] = new TrailSample { Pos = pos, Time = time };
            _trailHead = (_trailHead + 1) % TrailCapacity;
            if (_trailCount < TrailCapacity) _trailCount++;
        }

        private Vector2 SampleVelocityFromTrail()
        {
            if (_trailCount < 2) return Vector2.zero;
            int newestIdx = (_trailHead - 1 + TrailCapacity) % TrailCapacity;
            int oldestIdx = _trailCount == TrailCapacity ? _trailHead : 0;
            TrailSample newest = _trail[newestIdx];
            TrailSample oldest = _trail[oldestIdx];
            float dt = newest.Time - oldest.Time;
            if (dt <= 0.001f) return Vector2.zero;

            Vector2 vel = (newest.Pos - oldest.Pos) / dt;
            if (vel.sqrMagnitude > MaxContinuousMoveSpeed * MaxContinuousMoveSpeed)
                return Vector2.zero; // Teleport: zero velocity so interpolator doesn't overshoot
            return vel;
        }

        public void ApplyLocalCloakHue()
        {
            if (_cachedHeroSprite == null && _cachedHero != null)
                _cachedHeroSprite = _cachedHero.GetComponent<tk2dSprite>();
            RemotePlayerAvatar.ApplyCloakHueToSprite(_cachedHeroSprite, _runtime.Config.CloakHueShift.Value);
        }

        public void BroadcastLocalAppearance()
        {
            if (!_runtime.Session.IsActive) return;
            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.SetLocalAppearance,
                FloatA = Mathf.Clamp(_runtime.Config.CloakHueShift.Value, -1f, 1f),
            });
        }

        public void HandleRemoteAppearance(uint playerId, float cloakHueShift)
        {
            if (_runtime.Session.RemotePeers.TryGetValue(playerId, out var peer))
            {
                peer.CloakHueShift = Mathf.Clamp(cloakHueShift, -1f, 1f);
                peer.Avatar?.ApplyCloakHue(peer.CloakHueShift);
            }
        }

        public void HandleRemotePose(uint playerId, uint sceneId, in InterpolatedPose pose)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            RemotePlayerAvatar? avatar = EnsureAvatar(playerId);
            if (avatar == null) return;
            if (!avatar.IsVisible) avatar.SetVisible(true);
            avatar.ApplyPose(pose);
        }

        public void HandleRemoteAnim(uint playerId, uint sceneId, string clipName, ToolCrestId crest, int startFrame, float fps)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            RemotePlayerAvatar? avatar = EnsureAvatar(playerId);
            avatar?.ApplyAnimation(clipName, crest, startFrame, fps);
        }

        public void HandleRemoteSubAnim(uint playerId, uint sceneId, string relPath, string clipName, bool visible, float durationSec)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            RemotePlayerAvatar? avatar = EnsureAvatar(playerId);
            avatar?.ApplySubAnim(relPath, clipName, visible, durationSec);
        }

        public void HandleRemoteParticle(uint playerId, uint sceneId, string relPath, bool playing)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;
            RemotePlayerAvatar? avatar = EnsureAvatar(playerId);
            avatar?.ApplyParticle(relPath, playing);
        }

        public void HandleRemoteSparHit(uint attackerId, uint targetPlayerId, uint sceneId, float hitX, float hitY, float direction, byte attackType)
        {
            if (sceneId != _runtime.Session.CurrentSceneId) return;

            Vector3 pos = new Vector3(hitX, hitY, 0f);
            RemotePlayerAvatar.SpawnClashSpark(pos, direction);
            RemotePlayerAvatar.PlayClashAudio(pos);

            // If WE are the teammate who got playfully struck: visual flash + gentle zero-damage nudge (STRICTLY NO HP LOSS!)
            if (targetPlayerId == _runtime.Session.LocalPlayerId && _cachedHero != null)
            {
                if (_cachedHeroSprite != null)
                {
                    if (_localFlashTimer <= 0f)
                        _localBaseColor = _cachedHeroSprite.color;
                    _cachedHeroSprite.color = new Color(1.0f, 0.94f, 0.65f, 1.0f);
                    _localFlashTimer = 0.14f;
                }

                bool canNudge = !_cachedHero.controlReqlinquished &&
                                (PlayerData.instance == null || !PlayerData.instance.atBench);
                if (canNudge && _cachedRb != null && _runtime.EffectiveEnableSparringHitbox)
                {
                    float rad = direction * Mathf.Deg2Rad;
                    Vector2 impulse = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad) * 0.4f) * 5.5f;
                    _cachedRb.linearVelocity += impulse;
                }
                return;
            }

            // Otherwise flash the remote avatar who got hit (spark + audio already played once above)
            if (_runtime.Session.RemotePeers.TryGetValue(targetPlayerId, out var peer) && peer.Avatar != null)
            {
                peer.Avatar.FlashSparOnly();
            }
        }

        public void RefreshAvatarVisibilities()
        {
            uint myScene = _runtime.Session.CurrentSceneId;
            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var peer = kv.Value;
                bool sameScene = myScene != 0 && peer.SceneId == myScene;
                if (peer.Avatar != null)
                    peer.Avatar.SetVisible(sameScene);
            }
        }

        private RemotePlayerAvatar? EnsureAvatar(uint playerId)
        {
            if (!_runtime.Session.RemotePeers.TryGetValue(playerId, out RemotePeerState? peer))
                return null;
            if (peer.Avatar != null) return peer.Avatar;

            float now = Time.unscaledTime;
            if (_avatarRetryAfter.TryGetValue(playerId, out float nextTry) && now < nextTry)
                return null;

            if (_cachedHero == null) RefreshHeroCache();
            if (_cachedHero == null) return null;

            try
            {
                peer.Avatar = RemotePlayerAvatar.Create(playerId, peer.Name, _cachedHero);
                peer.Avatar.ApplyCloakHue(peer.CloakHueShift);
                _avatarRetryAfter.Remove(playerId);
                return peer.Avatar;
            }
            catch (Exception ex)
            {
                _avatarRetryAfter[playerId] = now + 3.0f;
                _runtime.Log.LogError($"Failed to create RemotePlayerAvatar for #{playerId} '{peer.Name}': {ex}");
                return null;
            }
        }

        private void RefreshHeroCache()
        {
            // Strictly use SilentInstance (O(1) static field read) — NEVER `HeroController.instance`,
            // which runs FindFirstObjectByType<HeroController>() every frame (~3.5ms) in Menu_Title!
            _cachedHero = HeroController.SilentInstance;
            if (_cachedHero == null)
            {
                _cachedRb = null;
                _cachedHeroSprite = null;
                _cachedHeroAnimator = null;
                _cachedHeroAnimCtrl = null;
                _cachedHeroMeshRenderer = null;
                _harpoonNeedleTransform = null;
                return;
            }

            _cachedRb = _cachedHero.GetComponent<Rigidbody2D>();
            _cachedHeroSprite = _cachedHero.GetComponent<tk2dSprite>();
            _cachedHeroAnimator = _cachedHero.GetComponent<tk2dSpriteAnimator>();
            _cachedHeroAnimCtrl = _cachedHero.GetComponent<HeroAnimationController>();
            _cachedHeroMeshRenderer = _cachedHero.GetComponent<MeshRenderer>();
            _harpoonNeedleTransform = _cachedHero.transform.Find("Effects/Harpoon Needle");
            _lastHeroMeshVisible = _cachedHeroMeshRenderer == null || _cachedHeroMeshRenderer.enabled;
            ApplyLocalCloakHue();

            _trackedParticles.Clear();
            _trackedParticleList.Clear();
            var psAll = _cachedHero.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < psAll.Length; i++)
            {
                var ps = psAll[i];
                if (ps == null || ps.transform == _cachedHero.transform) continue;
                string rel = RemotePlayerAvatar.GetRelativePath(_cachedHero.transform, ps.transform);
                if (string.IsNullOrEmpty(rel) || _trackedParticles.ContainsKey(ps)) continue;
                _trackedParticles[ps] = ps.isPlaying && ps.gameObject.activeInHierarchy;
                _trackedParticleList.Add((ps, rel));
            }

            _trackedToggleSprites.Clear();
            _trackedToggleSpriteList.Clear();
            var srAll = _cachedHero.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < srAll.Length; i++)
            {
                var sr = srAll[i];
                if (sr == null || sr.transform == _cachedHero.transform) continue;
                if (sr.GetComponent<tk2dSpriteAnimator>() != null) continue;
                string rel = RemotePlayerAvatar.GetRelativePath(_cachedHero.transform, sr.transform);
                if (string.IsNullOrEmpty(rel) || _trackedToggleSprites.ContainsKey(sr)) continue;
                _trackedToggleSprites[sr] = sr.enabled && sr.gameObject.activeInHierarchy;
                _trackedToggleSpriteList.Add((sr, rel));
            }
        }

        public void SyncAmbientTintToAvatars(Color tintColor)
        {
            uint myScene = _runtime.Session.CurrentSceneId;
            foreach (var kv in _runtime.Session.RemotePeers)
            {
                var peer = kv.Value;
                if (peer.SceneId == myScene && peer.Avatar != null)
                    peer.Avatar.ApplyAmbientTint(tintColor);
            }
        }

        private static bool IsSimulationFrozen()
        {
            if (Time.timeScale <= 0.001f)
                return true;
            var gm = GameManager.instance;
            return gm != null && gm.isPaused;
        }

        private static ToolCrestId DetectCurrentCrest()
        {
            try
            {
                string id = PlayerData.instance != null ? PlayerData.instance.CurrentCrestID : string.Empty;
                return CrestCatalog.FromName(id);
            }
            catch
            {
                return ToolCrestId.Unknown;
            }
        }
    }
}
