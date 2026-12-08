using System;
using System.Collections.Generic;
using System.Reflection;
using BetterTogether.Bridge.Interop;
using BetterTogether.Bridge.Sync;
using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    [HarmonyPatch(typeof(Breakable), nameof(Breakable.Break),
        new[] { typeof(float), typeof(float), typeof(float) })]
    internal static class BreakableSyncPatch
    {
        private static void Prefix(Breakable __instance, out bool __state)
        {
            __state = __instance != null && !__instance.IsBroken;
        }

        private static void Postfix(Breakable __instance, bool __state)
        {
            if (!__state || __instance == null || !__instance.IsBroken) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(Breakable), nameof(Breakable.Hit))]
    internal static class BreakableHitProgressSyncPatch
    {
        private static void Prefix(Breakable __instance, out (bool Valid, int PrevHitsLeft, int HitsToBreak) __state)
        {
            if (__instance == null || __instance.IsBroken ||
                GameInterop.BreakableHitsLeft == null || GameInterop.BreakableHitsToBreak == null)
            {
                __state = default;
                return;
            }
            int toBreak = GameInterop.BreakableHitsToBreak(__instance);
            int left = GameInterop.BreakableHitsLeft(__instance);
            __state = (toBreak > 1 && left > 0, left, toBreak);
        }

        private static void Postfix(Breakable __instance, (bool Valid, int PrevHitsLeft, int HitsToBreak) __state)
        {
            if (!__state.Valid || __instance == null || __instance.IsBroken || GameInterop.BreakableHitsLeft == null)
                return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            int newLeft = GameInterop.BreakableHitsLeft(__instance);
            if (newLeft < __state.PrevHitsLeft && newLeft > 0)
            {
                int hitsDone = Mathf.Clamp(__state.HitsToBreak - newLeft, 1, 60);
                rt.Contraptions.OnLocalContraptionTriggered(
                    __instance, (byte)(SceneObjectAction.HitProgressBase + hitsDone));
            }
        }
    }

    [HarmonyPatch(typeof(BreakableObject), "OnTriggerEnter2D")]
    internal static class BreakableObjectSyncPatch
    {
        private static void Prefix(BreakableObject __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.BreakableObjectActivated != null && !GameInterop.BreakableObjectActivated(__instance);
        }

        private static void Postfix(BreakableObject __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.BreakableObjectActivated == null || !GameInterop.BreakableObjectActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(BreakableInfectedVine), "OnTriggerEnter2D")]
    internal static class BreakableInfectedVineSyncPatch
    {
        private static void Prefix(BreakableInfectedVine __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.BreakableVineActivated != null && !GameInterop.BreakableVineActivated(__instance);
        }

        private static void Postfix(BreakableInfectedVine __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.BreakableVineActivated == null || !GameInterop.BreakableVineActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(BreakablePole), nameof(BreakablePole.Hit))]
    internal static class BreakablePoleSyncPatch
    {
        private static void Postfix(BreakablePole __instance, IHitResponder.HitResponse __result)
        {
            if (__instance == null || __result.response == IHitResponder.Response.None) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(BreakablePoleSimple), nameof(BreakablePoleSimple.Hit))]
    internal static class BreakablePoleSimpleSyncPatch
    {
        private static void Postfix(BreakablePoleSimple __instance, IHitResponder.HitResponse __result)
        {
            if (__instance == null || __result.response == IHitResponder.Response.None) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(SuspendedPlatformCut), nameof(SuspendedPlatformCut.Cut))]
    internal static class SuspendedPlatformCutSyncPatch
    {
        private static void Prefix(SuspendedPlatformCut __instance, out bool __state)
        {
            __state = __instance != null &&
                      GameInterop.SuspendedCutActivated != null &&
                      !GameInterop.SuspendedCutActivated(__instance);
        }

        private static void Postfix(SuspendedPlatformCut __instance, bool __state)
        {
            if (!__state || __instance == null ||
                GameInterop.SuspendedCutActivated == null ||
                !GameInterop.SuspendedCutActivated(__instance))
            {
                return;
            }
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    /// <summary>
    /// Hooks `CutDown()` across `SuspendedPlatformBase` and its subclasses (`VinePlatform` in `Tut_02`,
    /// `SuspendedPlatform`) so cutting down any hanging mossy stone platform drops it on all peers!
    /// </summary>
    [HarmonyPatch]
    internal static class SuspendedPlatformCutDownSyncPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Assembly asm = typeof(SuspendedPlatformBase).Assembly;
            foreach (Type t in asm.GetTypes())
            {
                if (t == null || !typeof(SuspendedPlatformBase).IsAssignableFrom(t))
                    continue;
                MethodInfo? mi = t.GetMethod(nameof(SuspendedPlatformBase.CutDown), flags, null, Type.EmptyTypes, null);
                if (mi != null)
                    yield return mi;
            }
        }

        private static void Prefix(SuspendedPlatformBase __instance, out bool __state)
        {
            __state = __instance != null &&
                      (GameInterop.SuspendedPlatformBaseActivated == null || !GameInterop.SuspendedPlatformBaseActivated(__instance));
        }

        private static void Postfix(SuspendedPlatformBase __instance, bool __state)
        {
            if (!__state || __instance == null) return;
            if (GameInterop.SuspendedPlatformBaseActivated != null && !GameInterop.SuspendedPlatformBaseActivated(__instance))
                return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            PersistentBoolItem? pbi = GameInterop.SuspendedPlatformBasePersistent != null
                ? GameInterop.SuspendedPlatformBasePersistent(__instance)
                : null;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break, pbi);
        }
    }

    /// <summary>
    /// Synchronizes hanging Rosary Bead Strings (`RosaryCacheString`), hanging caches (`RosaryCacheHanging`),
    /// and Rosary Shrines (`RosaryCache`): swaying/flinging beads on BOTH players' screens so world visuals
    /// stay identical AND both players receive their own dropped rosary pickups on the floor!
    /// </summary>
    [HarmonyPatch(typeof(RosaryCache), nameof(RosaryCache.Hit))]
    internal static class RosaryCacheHitSyncPatch
    {
        private static void Prefix(RosaryCache __instance, out int __state)
        {
            __state = (__instance != null && GameInterop.RosaryCacheState != null)
                ? GameInterop.RosaryCacheState(__instance)
                : -1;
        }

        private static void Postfix(RosaryCache __instance, int __state)
        {
            if (__instance == null || __state < 0 || GameInterop.RosaryCacheState == null) return;
            int newState = GameInterop.RosaryCacheState(__instance);
            if (newState <= __state) return;

            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            int stateCount = GameInterop.RosaryCacheGetStateCount != null
                ? GameInterop.RosaryCacheGetStateCount(__instance)
                : 0;
            byte action = (stateCount > 0 && newState >= stateCount)
                ? SceneObjectAction.Break
                : (byte)(SceneObjectAction.HitProgressBase + Mathf.Clamp(newState, 1, SceneObjectAction.HitProgressMaxCount));
            rt.Contraptions.OnLocalContraptionTriggered(__instance, action);
        }
    }

    [HarmonyPatch(typeof(ActivatorPlatform), nameof(ActivatorPlatform.Hit))]
    internal static class ActivatorPlatformHitSyncPatch
    {
        private static void Prefix(ActivatorPlatform __instance, out bool __state)
        {
            __state = __instance != null &&
                      GameInterop.ActivatorPlatformIsBroken != null &&
                      !GameInterop.ActivatorPlatformIsBroken(__instance);
        }

        private static void Postfix(ActivatorPlatform __instance, bool __state)
        {
            if (!__state || __instance == null ||
                GameInterop.ActivatorPlatformIsBroken == null ||
                !GameInterop.ActivatorPlatformIsBroken(__instance))
            {
                return;
            }
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(Lever), nameof(Lever.Hit))]
    internal static class LeverSyncPatch
    {
        private static void Prefix(Lever __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.LeverActivated != null && !GameInterop.LeverActivated(__instance);
        }

        private static void Postfix(Lever __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.LeverActivated == null || !GameInterop.LeverActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(Lever_tk2d), nameof(Lever_tk2d.Hit))]
    internal static class LeverTk2dSyncPatch
    {
        private static void Prefix(Lever_tk2d __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.LeverTk2dActivated != null && !GameInterop.LeverTk2dActivated(__instance);
        }

        private static void Postfix(Lever_tk2d __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.LeverTk2dActivated == null || !GameInterop.LeverTk2dActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(BridgeLever), "OnTriggerEnter2D")]
    internal static class BridgeLeverSyncPatch
    {
        private static void Prefix(BridgeLever __instance, out bool __state)
        {
            __state = __instance != null &&
                      GameInterop.BridgeLeverActivated != null &&
                      !GameInterop.BridgeLeverActivated(__instance);
        }

        private static void Postfix(BridgeLever __instance, bool __state)
        {
            if (!__state || __instance == null ||
                GameInterop.BridgeLeverActivated == null ||
                !GameInterop.BridgeLeverActivated(__instance))
            {
                return;
            }
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }

    [HarmonyPatch(typeof(HarpoonRingSlideLock), nameof(HarpoonRingSlideLock.HeroOnRing))]
    internal static class HarpoonRingSlideLockSyncPatch
    {
        private static void Prefix(HarpoonRingSlideLock __instance, out bool __state)
        {
            __state = __instance != null &&
                      (GameInterop.HarpoonRingIsComplete == null || !GameInterop.HarpoonRingIsComplete(__instance));
        }

        private static void Postfix(HarpoonRingSlideLock __instance, bool __state)
        {
            if (!__state || __instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }

    /// <summary>
    /// Automatically hooks `Open()` across all shared `UnlockablePropBase` door/gate/platform/crane/bench
    /// subclasses (`Gate`, `TimelineGate`, `MovePlatform`, `ExtenderPlatsController`, `CogEnergyTimeline`,
    /// `BounceBalloonCrane`, `BellBench`) while excluding personal pogo `BounceBalloon`.
    /// </summary>
    [HarmonyPatch]
    internal static class UnlockablePropOpenSyncPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Assembly asm = typeof(UnlockablePropBase).Assembly;
            foreach (Type t in asm.GetTypes())
            {
                if (t == null || t.IsAbstract || !typeof(UnlockablePropBase).IsAssignableFrom(t))
                    continue;
                if (t == typeof(BounceBalloon))
                    continue;
                MethodInfo? mi = t.GetMethod(nameof(UnlockablePropBase.Open), flags, null, Type.EmptyTypes, null);
                if (mi != null)
                    yield return mi;
            }
        }

        private static void Prefix(UnlockablePropBase __instance, out bool __state)
        {
            if (__instance == null)
            {
                __state = false;
                return;
            }
            if (__instance is Gate gate && GameInterop.GateActivated != null)
            {
                __state = !GameInterop.GateActivated(gate);
                return;
            }
            __state = true;
        }

        private static void Postfix(UnlockablePropBase __instance, bool __state)
        {
            if (!__state || __instance == null) return;
            if (__instance is Gate gate && GameInterop.GateActivated != null && !GameInterop.GateActivated(gate))
                return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }

    [HarmonyPatch(typeof(Trapdoor), "InternalOpenDoor", new[] { typeof(int), typeof(bool) })]
    internal static class TrapdoorOpenSyncPatch
    {
        private static void Prefix(Trapdoor __instance, out bool __state)
        {
            __state = __instance != null &&
                      (GameInterop.TrapdoorIsOpen == null || !GameInterop.TrapdoorIsOpen(__instance));
        }

        private static void Postfix(Trapdoor __instance, int direction, bool __state)
        {
            if (!__state || __instance == null) return;
            if (GameInterop.TrapdoorIsOpen != null && !GameInterop.TrapdoorIsOpen(__instance))
                return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            byte act = direction < 0 ? SceneObjectAction.OpenNegative : SceneObjectAction.Open;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, act);
        }
    }

    [HarmonyPatch(typeof(PersistentActivator), nameof(PersistentActivator.Activate))]
    internal static class PersistentActivatorSyncPatch
    {
        private static void Prefix(PersistentActivator __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.ActivatorIsActivated != null && !GameInterop.ActivatorIsActivated(__instance);
        }

        private static void Postfix(PersistentActivator __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.ActivatorIsActivated == null || !GameInterop.ActivatorIsActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(PersistentPressurePlate), "Activate")]
    internal static class PersistentPressurePlateSyncPatch
    {
        private static void Postfix(PersistentPressurePlate __instance)
        {
            if (__instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(TempPressurePlate), "Activate")]
    internal static class TempPressurePlateSyncPatch
    {
        private static void Postfix(TempPressurePlate __instance)
        {
            if (__instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(WeaverLiftButton), "OnHit")]
    internal static class WeaverLiftButtonSyncPatch
    {
        private static void Prefix(WeaverLiftButton __instance, out bool __state)
        {
            __state = __instance != null &&
                      (GameInterop.WeaverLiftButtonIsActive == null || !GameInterop.WeaverLiftButtonIsActive(__instance));
        }

        private static void Postfix(WeaverLiftButton __instance, bool __state)
        {
            if (!__state || __instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(ItemReceptacle), "AcceptedPrompt")]
    internal static class ItemReceptacleSyncPatch
    {
        private static void Postfix(ItemReceptacle __instance)
        {
            if (__instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }
}
