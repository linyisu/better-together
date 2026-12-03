using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Captures Hornet's primary tk2dSpriteAnimator clips and every child attack/slash/skill
    /// tk2dSpriteAnimator played under Hero_Hornet with zero per-frame allocations.
    /// </summary>
    [HarmonyPatch(typeof(tk2dSpriteAnimator), nameof(tk2dSpriteAnimator.Play),
        new[] { typeof(tk2dSpriteAnimationClip), typeof(float), typeof(float) })]
    internal static class HeroAnimatorPatch
    {
        private static void Postfix(tk2dSpriteAnimator __instance, tk2dSpriteAnimationClip clip, float clipStartTime, float overrideFps)
        {
            if (clip == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null) return;

            Transform t = __instance.transform;
            if (t == hero.transform)
            {
                int frame = Mathf.FloorToInt(clipStartTime * (overrideFps > 0f ? overrideFps : clip.fps));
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
}
