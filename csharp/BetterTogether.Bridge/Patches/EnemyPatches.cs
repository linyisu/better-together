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
            var fsm = __instance.Fsm.FsmComponent;
            rt.EnemySync.OnLocalFsmStateActivated(fsm, __instance);
            rt.Contraptions.OnLocalFsmStateActivated(fsm, __instance);
        }
    }

    /// <summary>
    /// Prevents Non-Owner teammates across the room from being yanked/stunned/grabbed when
    /// a remote SceneOwner boss enters a grab/catch state (`HERO GRAB`, `MULTI HIT CONNECT`,
    /// `HORNET CAUGHT`, `GRAB HERO`, etc.) whose `OnEnter` dispatches an event onto local Hornet.
    /// </summary>
    [HarmonyPatch(typeof(PlayMakerFSM), nameof(PlayMakerFSM.SendEvent), new[] { typeof(string) })]
    internal static class SuppressRemoteGrabOnLocalHeroPatch
    {
        private static readonly HashSet<string> HeroGrabOrControlEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "HERO GRAB",
            "HERO GRAB VULNERABLE",
            "MULTI HIT CONNECT",
            "HORNET CAUGHT",
            "GRAB HERO",
            "FSM CANCEL",
        };

        private static bool Prefix(PlayMakerFSM __instance, string eventName)
        {
            if (!EnemySyncBridge.IsApplyingRemoteFsmState || __instance == null || string.IsNullOrEmpty(eventName))
                return true;

            if (!HeroGrabOrControlEvents.Contains(eventName))
                return true;

            var localHero = HeroController.SilentInstance;
            if (localHero != null && __instance.transform.IsChildOf(localHero.transform))
                return false;

            return true;
        }
    }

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
    /// Scales/forwards poison & burn DoT ticks (`HealthManager.ApplyExtraDamage(int)`).
    /// </summary>
    [HarmonyPatch(typeof(HealthManager), nameof(HealthManager.ApplyExtraDamage), new[] { typeof(int) })]
    internal static class EnemyApplyExtraDamagePatch
    {
        private static bool Prefix(
            HealthManager __instance,
            ref int damageAmount,
            out (bool Forward, uint SceneId, uint EntityId, int SavedHp, int RawAmount) __state)
        {
            __state = default;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return true;
            return rt.EnemySync.OnBeforeApplyExtraDamage(__instance, ref damageAmount, out __state);
        }

        private static void Postfix(
            HealthManager __instance,
            (bool Forward, uint SceneId, uint EntityId, int SavedHp, int RawAmount) __state)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.OnAfterApplyExtraDamage(__instance, __state);
        }
    }

    /// <summary>
    /// Divides boss stance/stagger buildup (`HealthManager.ApplyStunDamage(float)`) by the exact
    /// cooperative HP multiplier so multi-player teams don't stagger bosses 2x–4x too frequently.
    /// </summary>
    [HarmonyPatch(typeof(HealthManager), "ApplyStunDamage", new[] { typeof(float) })]
    internal static class EnemyApplyStunDamagePatch
    {
        private static void Prefix(HealthManager __instance, ref float stunDamage)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;
            rt.EnemySync.ScaleStunDamageIfNeeded(__instance, ref stunDamage);
        }
    }

    [HarmonyPatch(typeof(HeroController), nameof(HeroController.NailHitEnemy),
        new[] { typeof(HealthManager), typeof(HitInstance) })]
    internal static class SuppressRemoteHitNailFeedbackPatch
    {
        private static bool Prefix() => !EnemySyncBridge.IsApplyingRemoteDamage;
    }

    [HarmonyPatch(typeof(HeroController), nameof(HeroController.SilkGain),
        new[] { typeof(HitInstance) })]
    internal static class SuppressRemoteHitSilkGainPatch
    {
        private static bool Prefix() => !EnemySyncBridge.IsApplyingRemoteDamage;
    }

    /// <summary>
    /// Prevents forwarded Guest crits/parries/witch-binds from freezing SceneOwner's `Time.timeScale`
    /// mid-jump, while still allowing room-wide boss/arena victory slow-motion (`BossDeathStrike`,
    /// `BossDeathSlow`, `EnemyBattleEndSlow`, `RaceWinSlow`) to play for everyone!
    /// </summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.FreezeMoment),
        new[] { typeof(FreezeMomentTypes), typeof(Action) })]
    internal static class CoOpFreezeMomentGuardPatch
    {
        private static bool Prefix(FreezeMomentTypes type, Action? onFinish)
        {
            if (!EnemySyncBridge.IsApplyingRemoteDamage)
                return true;

            bool isSharedVictoryMoment =
                type == FreezeMomentTypes.BossDeathStrike ||
                type == FreezeMomentTypes.BossDeathSlow ||
                type == FreezeMomentTypes.EnemyBattleEndSlow ||
                type == FreezeMomentTypes.RaceWinSlow;

            if (isSharedVictoryMoment)
                return true;

            onFinish?.Invoke();
            return false;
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
            if (rt == null || !rt.Session.IsActive || __instance == null) return;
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

    [HarmonyPatch(typeof(BattleScene), "EndBattle")]
    internal static class BattleEndPatch
    {
        private static void Prefix(BattleScene __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null) return;
            rt.EnemySync.OnLocalBattleWave(__instance, __instance.currentWave, completed: true);
        }
    }

    /// <summary>
    /// Suppresses independent wave enemy-death counting on Non-Owner so Non-Owner follows
    /// SceneOwner's authoritative wave progressions instead of double-advancing waves.
    /// </summary>
    [HarmonyPatch]
    internal static class BattleSceneNonOwnerProgressGuardPatch
    {
        private static readonly string[] MethodNames = { "DecrementEnemy", "DecrementBigEnemy", "DoCheckEnemiesNew" };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int i = 0; i < MethodNames.Length; i++)
            {
                MethodInfo? mi = typeof(BattleScene).GetMethod(MethodNames[i], flags);
                if (mi != null)
                    yield return mi;
            }
        }

        private static bool Prefix()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return true;
            return rt.Session.IsCurrentSceneOwner();
        }
    }

    /// <summary>
    /// Per-Player One-Way Arena Lock-In: when a BattleScene (Boss arena or gauntlet) starts while
    /// local Hornet is still outside its trigger volume, keep `LockInBattle` (gates + camLocks)
    /// open for local Hornet so they can enter to help — and lock the door behind them the moment
    /// they step inside!
    /// </summary>
    [HarmonyPatch(typeof(BattleScene), "LockInBattle")]
    internal static class ArenaAsymmetricLockInPatch
    {
        private static bool Prefix(BattleScene __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null)
                return true;
            return !rt.EnemySync.ShouldDeferArenaLockIn(__instance);
        }
    }

    /// <summary>
    /// Asymmetric Arena Gate Guard: when an arena starts while local Hornet is still outside
    /// its trigger collider in the same room, keep `Gate.ForceClose` open until local Hornet walks in!
    /// </summary>
    [HarmonyPatch(typeof(Gate), nameof(Gate.ForceClose))]
    internal static class ArenaAsymmetricGateForceClosePatch
    {
        private static bool Prefix(Gate __instance)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance == null)
                return true;
            return !rt.EnemySync.ShouldDeferArenaGateClose(__instance);
        }
    }

    /// <summary>
    /// Per-Player One-Way PlayMaker Boss Gate Guard (`BG CLOSE` / `BG QUICK CLOSE` / `BG OPEN`):
    /// keeps PlayMaker boss doors open for teammates outside the boss arena, then closes the gate
    /// behind them once they cross into the arena so they cannot escape mid-fight.
    /// </summary>
    [HarmonyPatch(typeof(Fsm), nameof(Fsm.ProcessEvent), new[] { typeof(FsmEvent), typeof(FsmEventData) })]
    internal static class BossGateAsymmetricProcessEventPatch
    {
        private static bool Prefix(Fsm __instance, FsmEvent? fsmEvent)
        {
            if (fsmEvent == null || __instance == null) return true;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return true;

            // 1. Suppress autonomous enemy FSM transitions on Non-Owner so enemies never
            //    wake up, roll, or attack differently from SceneOwner.
            if (!EnemySyncBridge.IsApplyingRemoteFsmState &&
                !rt.Session.IsCurrentSceneOwner() &&
                rt.EnemySync.ShouldSuppressNonOwnerEnemyFsmEvent(__instance))
            {
                return false;
            }

            // 2. Per-player one-way Boss Gate Guard (`BG CLOSE` / `BG OPEN`)
            string? ev = fsmEvent.Name;
            if (ev == null || ev.Length < 7 || ev[0] != 'B' || ev[1] != 'G')
                return true;

            return rt.EnemySync.OnBeforeBgGateEvent(__instance, ev);
        }
    }

    /// <summary>
    /// Auto-discovered, zero-reflection-hot-path PlayMaker enemy target redirection.
    /// Automatically reflects `FsmGameObject` fields across all targeting PlayMaker action types once
    /// at startup and compiles strongly-typed Expression getters/setters for `OnEnter` & `OnUpdate`.
    /// </summary>
    [HarmonyPatch]
    internal static class TargetRedirectPatches
    {
        private sealed class CompiledFieldAccessor
        {
            public readonly Func<object, FsmGameObject?> Get;
            public readonly Action<object, FsmGameObject?> Set;

            public CompiledFieldAccessor(Func<object, FsmGameObject?> get, Action<object, FsmGameObject?> set)
            {
                Get = get;
                Set = set;
            }
        }

        private static readonly Dictionary<Type, CompiledFieldAccessor[]> TypeAccessors =
            new Dictionary<Type, CompiledFieldAccessor[]>(48);

        private static readonly string[] TargetedActionClassNames =
        {
            "ChaseObject",
            "ChaseObjectV2",
            "ChaseObjectV3",
            "ChaseObjectGround",
            "ChaseObjectVertical",
            "ChaseObjectWisp",
            "DistanceFly",
            "DistanceFlyV2",
            "DistanceFlyV3",
            "DistanceFlySmooth",
            "DistanceFlyHorizontal",
            "DistanceWalk",
            "DistanceWalkV2",
            "FaceObject",
            "FaceObjectV2",
            "FaceObjectV3",
            "FaceObjectV4",
            "FaceObjectV5",
            "FaceDirection",
            "FireAtTarget",
            "GetDistance",
            "GetDistanceV2",
            "GetXDistance",
            "GetYDistance",
            "GetAngleToTarget2D",
            "DistanceBetweenPoints2D",
            "CheckTargetDirection",
            "CheckFacingTarget",
            "CheckPassedTarget",
            "MovedPastTargetEvent",
            "CheckXPosition",
            "CheckYPosition",
            "GetPosition",
            "GetPosition2D",
            "SetPositionToObject2D",
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            var result = new List<MethodBase>(64);
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            int boundTypes = 0;
            for (int i = 0; i < TargetedActionClassNames.Length; i++)
            {
                string shortName = TargetedActionClassNames[i];
                Type? t = FindActionType(assemblies, shortName);
                if (t == null || !typeof(FsmStateAction).IsAssignableFrom(t))
                    continue;

                var fields = CollectFsmGameObjectFields(t);
                if (fields.Count == 0)
                    continue;

                var methods = new List<MethodInfo>(3);
                AddDeclaredMethodIfPresent(t, "OnEnter", flags, methods);
                AddDeclaredMethodIfPresent(t, "OnUpdate", flags, methods);
                AddDeclaredMethodIfPresent(t, "OnFixedUpdate", flags, methods);
                if (methods.Count == 0)
                    continue;

                var compiled = new CompiledFieldAccessor[fields.Count];
                for (int f = 0; f < fields.Count; f++)
                    compiled[f] = CompileAccessor(t, fields[f]);

                TypeAccessors[t] = compiled;
                boundTypes++;
                for (int m = 0; m < methods.Count; m++)
                    result.Add(methods[m]);
            }

            BridgeRuntime.Instance?.Log?.LogInfo(
                $"TargetRedirectPatches auto-bound {boundTypes} PlayMaker enemy targeting action types ({result.Count} methods).");
            return result;
        }

        private static void Prefix(FsmStateAction __instance, out (int Index, GameObject Original)? __state)
        {
            __state = null;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || __instance?.Owner == null) return;

            if (!TypeAccessors.TryGetValue(__instance.GetType(), out var accessors)) return;
            GameObject? heroGo = rt.PlayerSync.LocalHero != null ? rt.PlayerSync.LocalHero.gameObject : null;
            if (heroGo == null) return;

            for (int i = 0; i < accessors.Length; i++)
            {
                FsmGameObject? fg = accessors[i].Get(__instance);
                if (fg != null && fg.Value == heroGo)
                {
                    GameObject? redirected = rt.EnemySync.ResolveTargetObject(__instance.Owner);
                    if (redirected != null && redirected != heroGo)
                    {
                        __state = (i, heroGo);
                        fg.Value = redirected;
                    }
                    return;
                }
            }
        }

        private static void Postfix(FsmStateAction __instance, (int Index, GameObject Original)? __state)
        {
            if (__state == null || __instance == null) return;
            if (!TypeAccessors.TryGetValue(__instance.GetType(), out var accessors)) return;
            var (idx, orig) = __state.Value;
            if (idx >= 0 && idx < accessors.Length)
            {
                FsmGameObject? fg = accessors[idx].Get(__instance);
                if (fg != null)
                    fg.Value = orig;
            }
        }

        private static List<FieldInfo> CollectFsmGameObjectFields(Type t)
        {
            var list = new List<FieldInfo>(2);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type? cur = t;
            while (cur != null && cur != typeof(FsmStateAction) && cur != typeof(object))
            {
                var fields = cur.GetFields(flags | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].FieldType == typeof(FsmGameObject))
                        list.Add(fields[i]);
                }
                cur = cur.BaseType;
            }
            return list;
        }

        private static void AddDeclaredMethodIfPresent(Type t, string name, BindingFlags flags, List<MethodInfo> dst)
        {
            MethodInfo? mi = t.GetMethod(name, flags, null, Type.EmptyTypes, null);
            if (mi != null)
                dst.Add(mi);
        }

        private static CompiledFieldAccessor CompileAccessor(Type ownerType, FieldInfo field)
        {
            ParameterExpression objParam = Expression.Parameter(typeof(object), "obj");
            UnaryExpression typedObj = Expression.Convert(objParam, ownerType);
            MemberExpression fieldExpr = Expression.Field(typedObj, field);
            Func<object, FsmGameObject?> getter = Expression.Lambda<Func<object, FsmGameObject?>>(fieldExpr, objParam).Compile();

            ParameterExpression valParam = Expression.Parameter(typeof(FsmGameObject), "val");
            BinaryExpression assignExpr = Expression.Assign(fieldExpr, valParam);
            Action<object, FsmGameObject?> setter = Expression.Lambda<Action<object, FsmGameObject?>>(assignExpr, objParam, valParam).Compile();

            return new CompiledFieldAccessor(getter, setter);
        }

        private static Type? FindActionType(Assembly[] assemblies, string shortName)
        {
            string qualified = "HutongGames.PlayMaker.Actions." + shortName;
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type? t = assemblies[i].GetType(qualified, false) ?? assemblies[i].GetType(shortName, false);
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
            if (rt == null || !rt.Session.IsActive || !rt.Session.IsCurrentSceneOwner()) return;

            // Only let enemy aggro/vision AlertRanges see remote teammates — never room/doorway/cutscene
            // triggers, which would otherwise lock gates prematurely on a player standing outside!
            if (__instance.GetComponentInParent<HealthManager>(true) == null)
                return;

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

    /// <summary>
    /// Lets SceneOwner enemy `TrackTriggerObjects.IsInside` (used by wake/aggro triggers) detect
    /// same-scene remote teammates identically to local Hornet.
    /// </summary>
    [HarmonyPatch(typeof(TrackTriggerObjects), nameof(TrackTriggerObjects.IsInside), MethodType.Getter)]
    internal static class TrackTriggerObjectsRemotePeerPatch
    {
        private static void Postfix(TrackTriggerObjects __instance, ref bool __result)
        {
            if (__result || __instance == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive || !rt.Session.IsCurrentSceneOwner()) return;

            if (__instance.GetComponentInParent<HealthManager>(true) == null)
                return;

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
            _terrainMask = mask != 0 ? mask : (1 << (int)PhysLayers.TERRAIN);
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
