using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Bridge.Sync;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Tracks when execution is inside local Hornet's `HeroController` update/actions or one of
    /// local Hornet's own `PlayMakerFSM`s (while excluding enemy damage/death/breakable callbacks),
    /// so `ObjectPoolVfxPatch` ONLY replicates Hornet's own thrown tools, silk skills, and movement
    /// VFX — never enemy bullets, boss projectiles, blood splatters, debris, or flung Rosary coins!
    /// </summary>
    internal static class HeroVfxSpawnScope
    {
        public static int HeroContextDepth;
        public static int ExcludedImpactDepth;

        public static bool IsLocalHeroSpawn(Transform? parent)
        {
            if (ExcludedImpactDepth > 0)
                return false;
            if (HeroContextDepth > 0)
                return true;

            var hero = HeroController.SilentInstance;
            return hero != null && parent != null && (parent == hero.transform || parent.IsChildOf(hero.transform));
        }
    }

    [HarmonyPatch]
    internal static class HeroControllerVfxScopePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            string[] names = { "Update", "FixedUpdate", "ThrowTool", "Dash", "DoAttack", "DoDoubleJump" };
            for (int i = 0; i < names.Length; i++)
            {
                MethodInfo? mi = typeof(HeroController).GetMethod(names[i], flags);
                if (mi != null)
                    yield return mi;
            }
        }

        private static void Prefix(HeroController __instance, out bool __state)
        {
            __state = __instance != null && __instance == HeroController.SilentInstance;
            if (__state)
                HeroVfxSpawnScope.HeroContextDepth++;
        }

        private static void Finalizer(bool __state)
        {
            if (__state && HeroVfxSpawnScope.HeroContextDepth > 0)
                HeroVfxSpawnScope.HeroContextDepth--;
        }
    }

    [HarmonyPatch]
    internal static class HeroFsmVfxScopePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo? update = typeof(Fsm).GetMethod("Update", flags, null, System.Type.EmptyTypes, null);
            if (update != null) yield return update;
            MethodInfo? fixedUpdate = typeof(Fsm).GetMethod("FixedUpdate", flags, null, System.Type.EmptyTypes, null);
            if (fixedUpdate != null) yield return fixedUpdate;
            MethodInfo? enterState = typeof(Fsm).GetMethod("EnterState", flags);
            if (enterState != null) yield return enterState;
        }

        private static void Prefix(Fsm __instance, out bool __state)
        {
            __state = false;
            var hero = HeroController.SilentInstance;
            var comp = __instance?.FsmComponent;
            if (hero != null && comp != null && (comp.transform == hero.transform || comp.transform.IsChildOf(hero.transform)))
            {
                __state = true;
                HeroVfxSpawnScope.HeroContextDepth++;
            }
        }

        private static void Finalizer(bool __state)
        {
            if (__state && HeroVfxSpawnScope.HeroContextDepth > 0)
                HeroVfxSpawnScope.HeroContextDepth--;
        }
    }

    [HarmonyPatch]
    internal static class ExcludeEnemyAndDebrisPoolSpawnsPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo? td = typeof(HealthManager).GetMethod("TakeDamage", flags);
            if (td != null) yield return td;
            MethodInfo? brk = typeof(Breakable).GetMethod(nameof(Breakable.Break), new[] { typeof(float), typeof(float), typeof(float) });
            if (brk != null) yield return brk;
        }

        private static void Prefix() => HeroVfxSpawnScope.ExcludedImpactDepth++;

        private static void Finalizer()
        {
            if (HeroVfxSpawnScope.ExcludedImpactDepth > 0)
                HeroVfxSpawnScope.ExcludedImpactDepth--;
        }
    }

    /// <summary>
    /// Observes Silksong's ObjectPool.Spawn strictly within `HeroVfxSpawnScope` to replicate
    /// Hornet's thrown tools, silk projectiles, traps, summons, and movement VFX.
    /// </summary>
    [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn),
        new[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) })]
    internal static class ObjectPoolVfxPatch
    {
        internal static bool Suppress;

        private static void Postfix(GameObject prefab, Transform? parent, GameObject __result)
        {
            if (Suppress || __result == null || prefab == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            if (!HeroVfxSpawnScope.IsLocalHeroSpawn(parent)) return;

            Suppress = true;
            try
            {
                var hero = HeroController.SilentInstance;
                bool attachedToHero = hero != null && parent != null &&
                                      (parent == hero.transform || parent.IsChildOf(hero.transform));
                rt.VfxSync.OnLocalPoolSpawn(prefab, __result, attachedToHero);
            }
            finally
            {
                Suppress = false;
            }
        }
    }
}
