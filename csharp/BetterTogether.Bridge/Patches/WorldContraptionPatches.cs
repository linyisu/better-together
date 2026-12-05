using System;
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
        private static readonly AccessTools.FieldRef<BreakableObject, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<BreakableObject, bool>("activated");

        private static void Prefix(BreakableObject __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(BreakableObject __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Break);
        }
    }

    [HarmonyPatch(typeof(BreakableInfectedVine), "OnTriggerEnter2D")]
    internal static class BreakableInfectedVineSyncPatch
    {
        private static readonly AccessTools.FieldRef<BreakableInfectedVine, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<BreakableInfectedVine, bool>("activated");

        private static void Prefix(BreakableInfectedVine __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(BreakableInfectedVine __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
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
        private static readonly AccessTools.FieldRef<Lever, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<Lever, bool>("activated");

        private static void Prefix(Lever __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(Lever __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(Lever_tk2d), nameof(Lever_tk2d.Hit))]
    internal static class LeverTk2dSyncPatch
    {
        private static readonly AccessTools.FieldRef<Lever_tk2d, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<Lever_tk2d, bool>("activated");

        private static void Prefix(Lever_tk2d __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(Lever_tk2d __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Activate);
        }
    }

    [HarmonyPatch(typeof(Gate), nameof(Gate.Open))]
    internal static class GateOpenSyncPatch
    {
        private static readonly AccessTools.FieldRef<Gate, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<Gate, bool>("activated");

        private static void Prefix(Gate __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(Gate __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.Contraptions.OnLocalContraptionTriggered(__instance, SceneObjectAction.Open);
        }
    }

    [HarmonyPatch(typeof(PersistentActivator), nameof(PersistentActivator.Activate))]
    internal static class PersistentActivatorSyncPatch
    {
        private static readonly AccessTools.FieldRef<PersistentActivator, bool>? ActivatedRef =
            AccessTools.FieldRefAccess<PersistentActivator, bool>("isActivated");

        private static void Prefix(PersistentActivator __instance, out bool __state)
        {
            __state = __instance != null && ActivatedRef != null && !ActivatedRef(__instance);
        }

        private static void Postfix(PersistentActivator __instance, bool __state)
        {
            if (!__state || __instance == null || ActivatedRef == null || !ActivatedRef(__instance)) return;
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
