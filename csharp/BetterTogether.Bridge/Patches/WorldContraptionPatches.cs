using System;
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

    [HarmonyPatch(typeof(Gate), nameof(Gate.Open))]
    internal static class GateOpenSyncPatch
    {
        private static void Prefix(Gate __instance, out bool __state)
        {
            __state = __instance != null && GameInterop.GateActivated != null && !GameInterop.GateActivated(__instance);
        }

        private static void Postfix(Gate __instance, bool __state)
        {
            if (!__state || __instance == null || GameInterop.GateActivated == null || !GameInterop.GateActivated(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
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

    [HarmonyPatch(typeof(BellBench), nameof(BellBench.Open))]
    internal static class BellBenchOpenSyncPatch
    {
        private static void Postfix(BellBench __instance)
        {
            if (__instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }
}
