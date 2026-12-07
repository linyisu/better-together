using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Captures Hornet's primary tk2dSpriteAnimator clips and every child attack/slash/skill
    /// tk2dSpriteAnimator played under Hero_Hornet with zero per-frame allocations.
    ///
    /// Crucial Prefix guard: Silksong's PlayMaker FSMs (e.g. sprintFSM, harpoonDashFSM,
    /// tk2dPlayAnimationOptionalReset with EveryFrame=true) call Play(clip, 0f, DefaultFps)
    /// every single frame while `clip` is already playing. Locally tk2dSpriteAnimator.Play
    /// returns early as a no-op; without this Prefix guard, Postfix would spam LocalPlayerAnim
    /// every frame and force the remote avatar to restart from frame 0 continuously!
    /// </summary>
    [HarmonyPatch(typeof(tk2dSpriteAnimator), nameof(tk2dSpriteAnimator.Play),
        new[] { typeof(tk2dSpriteAnimationClip), typeof(float), typeof(float) })]
    internal static class HeroAnimatorPatch
    {
        private static void Prefix(
            tk2dSpriteAnimator __instance,
            tk2dSpriteAnimationClip clip,
            float clipStartTime,
            float overrideFps,
            out bool __state)
        {
            __state = false;
            if (clip == null || clip.frames == null || clip.frames.Length == 0)
                return;

            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive)
                return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null)
                return;

            Transform t = __instance.transform;
            if (t != hero.transform && !t.IsChildOf(hero.transform))
                return;

            // Mirror tk2dSpriteAnimator.Play's exact early-return condition:
            // if clipStartTime == 0 and this clip is already playing at the same FPS, it's a no-op.
            if (clipStartTime == 0f && __instance.IsPlaying(clip))
            {
                float targetFps = overrideFps > 0f ? overrideFps : clip.fps;
                if (Mathf.Approximately(targetFps, __instance.ClipFps))
                    return;
            }

            __state = true;
        }

        private static void Postfix(
            tk2dSpriteAnimator __instance,
            tk2dSpriteAnimationClip clip,
            float clipStartTime,
            float overrideFps,
            bool __state)
        {
            if (!__state || clip == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null) return;

            Transform t = __instance.transform;
            if (t == hero.transform)
            {
                float effFps = overrideFps > 0f ? overrideFps : Mathf.Max(1f, clip.fps);
                int frame = clipStartTime > 0f ? Mathf.FloorToInt(clipStartTime * effFps) : 0;
                rt.PlayerSync.OnLocalMainAnimPlayed(clip.name, frame, overrideFps);
            }
            else if (t.IsChildOf(hero.transform))
            {
                float fps = overrideFps > 0f ? overrideFps : Mathf.Max(1f, clip.fps);
                float dur = clip.frames != null ? clip.frames.Length / fps : 0.25f;
                rt.PlayerSync.OnLocalSubAnimPlayed(t, clip.name, dur);
            }
        }
    }

    /// <summary>
    /// Propagates Silksong room darkness/ambient `CharacterTint` updates from local Hornet onto
    /// same-scene `RemotePlayerAvatar`s (whose non-player trigger layers otherwise miss room tint zones).
    /// </summary>
    [HarmonyPatch]
    internal static class HeroCharacterTintSyncPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo? mi = typeof(CharacterTint).GetMethod("UpdateTint", flags);
            if (mi != null)
                yield return mi;
        }

        private static void Postfix(CharacterTint __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null) return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null || __instance.gameObject != hero.gameObject) return;

            var heroSprite = hero.GetComponent<tk2dSprite>();
            if (heroSprite != null)
                rt.PlayerSync.SyncAmbientTintToAvatars(heroSprite.color);
        }
    }
}
