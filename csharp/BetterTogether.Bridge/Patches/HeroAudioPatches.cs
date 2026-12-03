using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip), typeof(float) })]
    internal static class HeroAudioPlayOneShotPatch
    {
        private static void Postfix(AudioSource __instance, AudioClip clip, float volumeScale)
        {
            if (clip == null || __instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            var hero = rt.PlayerSync.LocalHero;
            if (hero == null) return;

            Transform t = __instance.transform;
            if (t == hero.transform || t.IsChildOf(hero.transform))
            {
                rt.AudioAndMap.OnLocalHeroAudio(clip, t.position, volumeScale * __instance.volume, __instance.pitch);
            }
        }
    }
}
