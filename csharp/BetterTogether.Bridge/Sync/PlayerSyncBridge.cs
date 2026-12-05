using System;
using System.Collections.Generic;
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
        private readonly BridgeRuntime _runtime;
        private HeroController? _cachedHero;
        private Rigidbody2D? _cachedRb;
        private tk2dSprite? _cachedHeroSprite;

        private string _lastSceneName = string.Empty;
        private uint _motionSeq;
        private float _lastMotionSentTime;
        private Vector2 _lastSentPos;
        private float _lastSentScaleX;
        private float _lastMotionForceTime = -10f;
        private float _localFlashTimer;
        private Color _localBaseColor = Color.white;

        private readonly Dictionary<ParticleSystem, bool> _trackedParticles = new Dictionary<ParticleSystem, bool>(16);
        private readonly List<(ParticleSystem ps, string path)> _trackedParticleList = new List<(ParticleSystem, string)>(16);
        private readonly Dictionary<uint, float> _avatarRetryAfter = new Dictionary<uint, float>(8);

        // Same-frame deduplication for PlayMaker actions like Tk2dPlayAnimationWait (Play + PlayFromFrame(0))
        private int _lastMainAnimFrameCount = -1;
        private string _lastMainAnimClip = string.Empty;
        private int _lastMainAnimStartFrame = -1;
        private float _lastMainAnimFps;
        private int _lastSubAnimFrameCount = -1;
        private string _lastSubAnimKey = string.Empty;

        public HeroController? LocalHero => _cachedHero;

        public PlayerSyncBridge(BridgeRuntime runtime)
        {
            _runtime = runtime;
        }

        public void Reset()
        {
            _lastSceneName = string.Empty;
            _motionSeq = 0;
            _lastMotionForceTime = -10f;
            _cachedHero = null;
            _cachedRb = null;
            _cachedHeroSprite = null;
            _trackedParticles.Clear();
            _trackedParticleList.Clear();
            _avatarRetryAfter.Clear();
            _lastMainAnimFrameCount = -1;
            _lastMainAnimClip = string.Empty;
            _lastMainAnimStartFrame = -1;
            _lastMainAnimFps = 0f;
            _lastSubAnimFrameCount = -1;
            _lastSubAnimKey = string.Empty;
        }

        public void ForceSendCurrentScene()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) return;
            _lastSceneName = sceneName;
            _runtime.Session.CurrentSceneName = sceneName;
            _runtime.Session.CurrentSceneId = NativeEngine.ComputeSceneId(sceneName);
            RefreshHeroCache();

            _runtime.EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.LocalSceneChanged,
                TextA = sceneName,
            });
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
                RefreshHeroCache();
                RefreshAvatarVisibilities();

                if (_runtime.Session.IsActive)
                {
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

            // 1. Stream motion snapshot at configured Hz (interpolated in Rust!)
            int hz = Mathf.Clamp(_runtime.Config.PlayerSyncHz.Value, 15, 60);
            float interval = 1f / hz;
            float now = Time.unscaledTime;
            if (now - _lastMotionSentTime >= interval)
            {
                _lastMotionSentTime = now;
                Vector3 pos = _cachedHero.transform.position;
                Vector2 vel = _cachedRb != null ? _cachedRb.linearVelocity : Vector2.zero;
                float scaleX = _cachedHero.transform.localScale.x < 0f ? -1f : 1f;

                float dx = pos.x - _lastSentPos.x;
                float dy = pos.y - _lastSentPos.y;
                bool moved = (dx * dx + dy * dy) > 0.000025f || vel.sqrMagnitude > 0.0001f || scaleX != _lastSentScaleX;
                if (moved || (now - _lastMotionForceTime) >= 0.5f)
                {
                    _lastSentPos = new Vector2(pos.x, pos.y);
                    _lastSentScaleX = scaleX;
                    _lastMotionForceTime = now;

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

            // 2. Track local Hornet child ParticleSystem transitions (zero allocations)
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

        public void OnLocalMainAnimPlayed(string clipName, int startFrame, float fps)
        {
            if (!_runtime.Session.IsActive || string.IsNullOrEmpty(clipName)) return;

            int fc = Time.frameCount;
            if (fc == _lastMainAnimFrameCount &&
                clipName == _lastMainAnimClip &&
                startFrame == _lastMainAnimStartFrame &&
                Mathf.Approximately(fps, _lastMainAnimFps))
            {
                return;
            }
            _lastMainAnimFrameCount = fc;
            _lastMainAnimClip = clipName;
            _lastMainAnimStartFrame = startFrame;
            _lastMainAnimFps = fps;

            // Flush facing/position immediately when a burst animation (Dash, Harpoon, Slash) begins
            // after a direction flip so the remote avatar faces the right way on frame 0 of the clip!
            if (_cachedHero != null)
            {
                float scaleX = _cachedHero.transform.localScale.x < 0f ? -1f : 1f;
                if (scaleX != _lastSentScaleX)
                {
                    Vector3 pos = _cachedHero.transform.position;
                    Vector2 vel = _cachedRb != null ? _cachedRb.linearVelocity : Vector2.zero;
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
                TextA = clipName,
                Crest = crest,
                IntA = startFrame,
                FloatA = fps,
            });
        }

        public void OnLocalSubAnimPlayed(Transform animTransform, string clipName, float durationSec)
        {
            if (!_runtime.Session.IsActive || _cachedHero == null || string.IsNullOrEmpty(clipName)) return;
            string relPath = RemotePlayerAvatar.GetRelativePath(_cachedHero.transform, animTransform);
            if (string.IsNullOrEmpty(relPath)) return;

            int fc = Time.frameCount;
            string dedupeKey = relPath + "|" + clipName;
            if (fc == _lastSubAnimFrameCount && dedupeKey == _lastSubAnimKey)
                return;
            _lastSubAnimFrameCount = fc;
            _lastSubAnimKey = dedupeKey;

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
                return;
            }

            _cachedRb = _cachedHero.GetComponent<Rigidbody2D>();
            _cachedHeroSprite = _cachedHero.GetComponent<tk2dSprite>();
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
        }

        private static ToolCrestId DetectCurrentCrest()
        {
            try
            {
                string id = PlayerData.instance != null ? PlayerData.instance.CurrentCrestID : string.Empty;
                return id switch
                {
                    "Hunter_v3" or "Hunter_v2" or "Hunter" => ToolCrestId.HunterV3,
                    "Reaper" => ToolCrestId.Reaper,
                    "Wanderer" => ToolCrestId.Wanderer,
                    "Warrior" => ToolCrestId.Warrior,
                    "Witch" => ToolCrestId.Witch,
                    "Toolmaster" => ToolCrestId.Toolmaster,
                    "Spell" => ToolCrestId.Spell,
                    _ => ToolCrestId.Unknown,
                };
            }
            catch
            {
                return ToolCrestId.Unknown;
            }
        }
    }
}
