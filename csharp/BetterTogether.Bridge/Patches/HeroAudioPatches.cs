using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    internal static class HeroAudioEmitGate
    {
        private static int _lastFrame = -1;
        private static AudioSource? _lastSource;
        private static AudioClip? _lastClip;

        public static void TryForwardHeroSfx(AudioSource? source, AudioClip? clip, float volumeScale)
        {
            if (clip == null || source == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null) return;

            Transform t = source.transform;
            if (t != hero.transform && !t.IsChildOf(hero.transform))
                return;

            // Deduplicate when Unity's 1-arg PlayOneShot(clip) delegates internally to PlayOneShot(clip, 1f)
            int fc = Time.frameCount;
            if (fc == _lastFrame && ReferenceEquals(source, _lastSource) && ReferenceEquals(clip, _lastClip))
                return;
            _lastFrame = fc;
            _lastSource = source;
            _lastClip = clip;

            rt.AudioAndMap.OnLocalHeroAudio(clip, t.position, volumeScale * source.volume, source.pitch);
        }
    }

    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip), typeof(float) })]
    internal static class HeroAudioPlayOneShotPatch
    {
        private static void Postfix(AudioSource __instance, AudioClip clip, float volumeScale)
        {
            HeroAudioEmitGate.TryForwardHeroSfx(__instance, clip, volumeScale);
        }
    }

    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip) })]
    internal static class HeroAudioPlayOneShotSingleArgPatch
    {
        private static void Postfix(AudioSource __instance, AudioClip clip)
        {
            HeroAudioEmitGate.TryForwardHeroSfx(__instance, clip, 1f);
        }
    }

    /// <summary>
    /// Captures `HeroAudioController.PlaySound` direct `AudioSource.Play()` calls for Hornet's jump,
    /// softLanding, hardLanding, walljump, dash, dashSilk, and takeHit (excluding continuous loop sources).
    /// </summary>
    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.Play), new System.Type[0])]
    internal static class HeroAudioPlayDirectPatch
    {
        private static void Postfix(AudioSource __instance)
        {
            if (__instance == null || __instance.loop || __instance.clip == null)
                return;
            HeroAudioEmitGate.TryForwardHeroSfx(__instance, __instance.clip, 1f);
        }
    }
}
