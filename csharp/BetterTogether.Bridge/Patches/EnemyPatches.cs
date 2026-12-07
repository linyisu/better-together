using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using BetterTogether.Bridge.Interop;
using BetterTogether.Bridge.Sync;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    [HarmonyPatch(typeof(FsmState), "ActivateActions")]
    internal static class EnemyFsmActivatePatch
    {
        private static void Postfix(FsmState __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance?.Fsm?.FsmComponent == null) return;
            rt.EnemySync.OnLocalFsmStateActivated(__instance.Fsm.FsmComponent, __instance);
        }
    }

    /// <summary>
    /// Always captures every HealthManager's immutable spawn position and hierarchy path at Awake()
    /// (even before a co-op session begins), so Host and Guest always compute identical EntityIds
    /// regardless of enemy movement or room entry order.
    /// </summary>
    [HarmonyPatch(typeof(HealthManager), "Awake")]
    internal static class EnemyAwakeCapturePatch
    {
        private static void Postfix(HealthManager __instance)
        {
            if (__instance == null) return;
            EnemySyncBridge.CaptureSpawnInfo(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthManager), "OnEnable")]
    internal static class EnemyOnEnableRegisterPatch
    {
        private static void Postfix(HealthManager __instance)
        {
            if (__instance == null) return;
            EnemySyncBridge.CaptureSpawnInfo(__instance);
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.RegisterEnemy(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthManager), "Start")]
    internal static class EnemyStartRegisterPatch
    {
        private static void Postfix(HealthManager __instance)
        {
            if (__instance == null) return;
            EnemySyncBridge.CaptureSpawnInfo(__instance);
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.RegisterEnemy(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthManager), "TakeDamage")]
    internal static class EnemyTakeDamagePatch
    {
        private static bool Prefix(HealthManager __instance, ref HitInstance hitInstance, out EnemyTakeDamageState __state)
        {
            __state = default;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return true;
            return rt.EnemySync.OnBeforeTakeDamage(__instance, ref hitInstance, out __state);
        }

        private static void Postfix(HealthManager __instance, EnemyTakeDamageState __state)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.OnAfterTakeDamage(__instance, __state);
        }
    }

    /// <summary>
    /// Prevents SceneOwner's local Hornet from receiving phantom silk, recoil, or pogo bounce
    /// when applying a remote teammate's forwarded hit to an enemy.
    /// </summary>
    [HarmonyPatch(typeof(HeroController), nameof(HeroController.NailHitEnemy),
        new[] { typeof(HealthManager), typeof(HitInstance) })]
    internal static class SuppressRemoteHitNailFeedbackPatch
    {
        private static bool Prefix()
        {
            return !EnemySyncBridge.IsApplyingRemoteDamage;
        }
    }

    [HarmonyPatch(typeof(HeroController), nameof(HeroController.SilkGain),
        new[] { typeof(HitInstance) })]
    internal static class SuppressRemoteHitSilkGainPatch
    {
        private static bool Prefix()
        {
            return !EnemySyncBridge.IsApplyingRemoteDamage;
        }
    }

    [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.Die), new[]
    {
        typeof(float?),
        typeof(AttackTypes),
        typeof(NailElements),
        typeof(GameObject),
        typeof(bool),
        typeof(float),
        typeof(bool),
        typeof(bool),
    })]
    internal static class EnemyDiePatch
    {
        private static void Postfix(HealthManager __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.OnLocalEnemyDied(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.SendDeathEvent))]
    internal static class EnemySendDeathEventPatch
    {
        private static void Postfix(HealthManager __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.OnLocalEnemyDied(__instance);
        }
    }

    [HarmonyPatch(typeof(BattleScene), nameof(BattleScene.StartBattle))]
    internal static class BattleStartPatch
    {
        private static void Postfix(BattleScene __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.OnLocalBattleWave(__instance, __instance.currentWave, completed: false);
        }
    }

    [HarmonyPatch(typeof(BattleScene), nameof(BattleScene.WaveEnd))]
    internal static class BattleWaveEndPatch
    {
        private static void Postfix(BattleScene __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null) return;
            bool completed = GameInterop.BattleCompleted != null && GameInterop.BattleCompleted(__instance);
            rt.EnemySync.OnLocalBattleWave(__instance, __instance.currentWave, completed);
        }
    }

    /// <summary>
    /// ZERO-REFLECTION HOT-PATH PlayMaker target redirection.
    /// Compiles strongly-typed Expression field getter/setter delegates ONCE per PlayMaker action type
    /// during startup patching so per-frame OnEnter/OnUpdate executes direct field access with 0 reflection.
    /// </summary>
    [HarmonyPatch]
    internal static class TargetRedirectPatches
    {
        private sealed class CompiledTargetAccessor
        {
            public readonly Func<object, FsmGameObject?> GetTarget;
            public readonly Action<object, FsmGameObject?> SetTarget;

            public CompiledTargetAccessor(Func<object, FsmGameObject?> get, Action<object, FsmGameObject?> set)
            {
                GetTarget = get;
                SetTarget = set;
            }
        }

        private static readonly Dictionary<Type, CompiledTargetAccessor> Accessors =
            new Dictionary<Type, CompiledTargetAccessor>(32);

        private static readonly (string typeName, string fieldName, string methodName)[] Targets =
        {
            ("HutongGames.PlayMaker.Actions.ChaseObject", "target", "DoBuzz"),
            ("HutongGames.PlayMaker.Actions.ChaseObjectV2", "target", "DoChase"),
            ("HutongGames.PlayMaker.Actions.ChaseObjectV3", "target", "DoChase"),
            ("HutongGames.PlayMaker.Actions.ChaseObjectGround", "target", "DoChase"),
            ("HutongGames.PlayMaker.Actions.ChaseObjectVertical", "target", "DoChase"),
            ("HutongGames.PlayMaker.Actions.FaceObject", "objectB", "DoFace"),
            ("HutongGames.PlayMaker.Actions.FaceObjectV2", "objectB", "DoFace"),
            ("HutongGames.PlayMaker.Actions.FaceObjectV3", "ObjectB", "DoFace"),
            ("HutongGames.PlayMaker.Actions.FaceObjectV4", "ObjectB", "DoFace"),
            ("HutongGames.PlayMaker.Actions.GetDistance", "target", "DoGetDistance"),
            ("HutongGames.PlayMaker.Actions.GetXDistance", "target", "DoGetDistance"),
            ("HutongGames.PlayMaker.Actions.CheckTargetDirection", "target", "DoCheckDirection"),
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            var result = new List<MethodBase>();
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();

            for (int i = 0; i < Targets.Length; i++)
            {
                var (typeName, fieldName, methodName) = Targets[i];
                Type? t = FindType(assemblies, typeName);
                if (t == null) continue;

                FieldInfo? field = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo? method = t.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null || method == null || field.FieldType != typeof(FsmGameObject))
                {
                    BridgeRuntime.Instance?.Log?.LogWarning(
                        $"TargetRedirectPatches skipped {typeName}.{methodName} (field={field != null}, method={method != null})");
                    continue;
                }

                Accessors[t] = CompileAccessor(t, field);
                result.Add(method);
            }

            BridgeRuntime.Instance?.Log?.LogInfo(
                $"TargetRedirectPatches bound {result.Count}/{Targets.Length} PlayMaker enemy targeting actions.");
            return result;
        }

        private static void Prefix(FsmStateAction __instance, out GameObject? __state)
        {
            __state = null;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance?.Owner == null) return;

            if (!Accessors.TryGetValue(__instance.GetType(), out var acc)) return;
            FsmGameObject? fsmTarget = acc.GetTarget(__instance);
            if (fsmTarget == null) return;

            GameObject? heroGo = rt.PlayerSync.LocalHero != null ? rt.PlayerSync.LocalHero.gameObject : null;
            if (heroGo == null || fsmTarget.Value != heroGo) return;

            GameObject? redirected = rt.EnemySync.ResolveTargetObject(__instance.Owner);
            if (redirected != null && redirected != heroGo)
            {
                __state = heroGo;
                fsmTarget.Value = redirected;
            }
        }

        private static void Postfix(FsmStateAction __instance, GameObject? __state)
        {
            if (__state == null || __instance == null) return;
            if (!Accessors.TryGetValue(__instance.GetType(), out var acc)) return;
            FsmGameObject? fsmTarget = acc.GetTarget(__instance);
            if (fsmTarget != null)
                fsmTarget.Value = __state;
        }

        private static CompiledTargetAccessor CompileAccessor(Type ownerType, FieldInfo field)
        {
            ParameterExpression objParam = Expression.Parameter(typeof(object), "obj");
            UnaryExpression typedObj = Expression.Convert(objParam, ownerType);
            MemberExpression fieldExpr = Expression.Field(typedObj, field);
            Func<object, FsmGameObject?> getter = Expression.Lambda<Func<object, FsmGameObject?>>(fieldExpr, objParam).Compile();

            ParameterExpression valParam = Expression.Parameter(typeof(FsmGameObject), "val");
            BinaryExpression assignExpr = Expression.Assign(fieldExpr, valParam);
            Action<object, FsmGameObject?> setter = Expression.Lambda<Action<object, FsmGameObject?>>(assignExpr, objParam, valParam).Compile();

            return new CompiledTargetAccessor(getter, setter);
        }

        private static Type? FindType(Assembly[] assemblies, string fullName)
        {
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type? t = assemblies[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }

    [HarmonyPatch(typeof(AlertRange), nameof(AlertRange.IsHeroInRange))]
    internal static class AlertRangeRemotePeerPatch
    {
        private static void Postfix(AlertRange __instance, ref bool __result)
        {
            if (__result) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            var col = __instance.GetComponent<Collider2D>();
            if (col == null) return;
            uint myScene = rt.Session.CurrentSceneId;

            foreach (var kv in rt.Session.RemotePeers)
            {
                var p = kv.Value;
                if (p.SceneId != myScene || p.Avatar == null || !p.Avatar.IsVisible) continue;
                if (col.OverlapPoint(p.Avatar.transform.position))
                {
                    __result = true;
                    return;
                }
            }
        }
    }

    [HarmonyPatch(typeof(LineOfSightDetector), nameof(LineOfSightDetector.CanSeeHero), MethodType.Getter)]
    internal static class LineOfSightRemotePeerPatch
    {
        private const float MaxLosDistanceSq = 400f;
        private static int _terrainMask;

        private static int GetTerrainMask()
        {
            if (_terrainMask != 0) return _terrainMask;
            int mask = LayerMask.GetMask("Terrain");
            _terrainMask = mask != 0 ? mask : (1 << (int)GlobalEnums.PhysLayers.TERRAIN);
            return _terrainMask;
        }

        private static void Postfix(LineOfSightDetector __instance, ref bool __result)
        {
            if (__result) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || !rt.Session.IsCurrentSceneOwner()) return;

            Vector2 origin = __instance.transform.position;
            uint myScene = rt.Session.CurrentSceneId;
            int terrainMask = GetTerrainMask();
            foreach (var kv in rt.Session.RemotePeers)
            {
                var p = kv.Value;
                if (p.SceneId != myScene || p.Avatar == null || !p.Avatar.IsVisible) continue;
                Vector2 target = p.Avatar.transform.position;
                Vector2 diff = target - origin;
                float sqrDist = diff.sqrMagnitude;
                if (sqrDist > MaxLosDistanceSq || sqrDist < 0.0001f) continue;
                float dist = Mathf.Sqrt(sqrDist);
                RaycastHit2D hit = Physics2D.Raycast(origin, diff / dist, dist, terrainMask);
                if (hit.collider == null)
                {
                    __result = true;
                    return;
                }
            }
        }
    }
}
