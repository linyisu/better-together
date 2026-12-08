using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using HutongGames.PlayMaker;
using UnityEngine;

namespace BetterTogether.Bridge.Interop
{
    /// <summary>
    /// Centralized, startup-validated reflection and compiled-expression accessors for
    /// Silksong, PlayMaker, and TK2D internals. Eliminates scattered `FieldRefAccess` in
    /// static patch constructors (which can throw `TypeInitializationException` on game updates)
    /// and avoids per-frame `MethodInfo.Invoke` allocations.
    /// </summary>
    internal static class GameInterop
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        // ---- GameMap ----
        public static readonly AccessTools.FieldRef<GameMap, GameObject?>? GameMapCompassIcon =
            TryFieldRef<GameMap, GameObject?>("compassIcon");
        public static readonly AccessTools.FieldRef<GameMap, GameMapScene?>? GameMapCurrentScene =
            TryFieldRef<GameMap, GameMapScene?>("currentScene");
        public static readonly AccessTools.FieldRef<GameMap, GameObject?>? GameMapCurrentSceneObj =
            TryFieldRef<GameMap, GameObject?>("currentSceneObj");
        public static readonly AccessTools.FieldRef<GameMap, Vector2>? GameMapCurrentScenePos =
            TryFieldRef<GameMap, Vector2>("currentScenePos");
        public static readonly AccessTools.FieldRef<GameMap, Vector2>? GameMapCurrentSceneSize =
            TryFieldRef<GameMap, Vector2>("currentSceneSize");
        public static readonly Func<GameMap, Vector2, GameMapScene?, GameObject?, Vector2, Vector2, Vector2>? GameMapGetMapPosition =
            CompileGetMapPosition();

        // ---- HealthManager & BattleScene ----
        public static readonly AccessTools.FieldRef<HealthManager, float>? HmEvasionByHitRemaining =
            TryFieldRef<HealthManager, float>("evasionByHitRemaining");
        public static readonly AccessTools.FieldRef<HealthManager, HealthManager?>? HmSendDamageTo =
            TryFieldRef<HealthManager, HealthManager?>("sendDamageTo");
        public static readonly AccessTools.FieldRef<BattleScene, bool>? BattleStarted =
            TryFieldRef<BattleScene, bool>("started");
        public static readonly AccessTools.FieldRef<BattleScene, bool>? BattleCompleted =
            TryFieldRef<BattleScene, bool>("completed");

        // ---- ObjectPool ----
        public static readonly AccessTools.FieldRef<ObjectPool, object?>? ObjectPoolPooledObjects =
            TryFieldRef<ObjectPool, object?>("pooledObjects");

        // ---- HeroAnimationController & Override Libraries ----
        public static readonly AccessTools.FieldRef<HeroAnimationController, HeroControllerConfig?>? HeroAnimConfig =
            TryFieldRef<HeroAnimationController, HeroControllerConfig?>("config");
        public static readonly AccessTools.FieldRef<HeroAnimationController, tk2dSpriteAnimation?>? HeroAnimWindyLib =
            TryFieldRef<HeroAnimationController, tk2dSpriteAnimation?>("windyAnimLib");
        public static readonly AccessTools.FieldRef<HeroControllerConfig, tk2dSpriteAnimation?>? HeroConfigOverrideLib =
            TryFieldRef<HeroControllerConfig, tk2dSpriteAnimation?>("heroAnimOverrideLib");

        // ---- World Contraptions ----
        public static readonly AccessTools.FieldRef<Breakable, PersistentBoolItem?>? BreakablePersistent =
            TryFieldRef<Breakable, PersistentBoolItem?>("persistent");
        public static readonly AccessTools.FieldRef<Breakable, int>? BreakableHitsToBreak =
            TryFieldRef<Breakable, int>("hitsToBreak");
        public static readonly AccessTools.FieldRef<Breakable, int>? BreakableHitsLeft =
            TryFieldRef<Breakable, int>("hitsLeft");
        public static readonly AccessTools.FieldRef<SuspendedPlatformCut, bool>? SuspendedCutActivated =
            TryFieldRef<SuspendedPlatformCut, bool>("activated");
        public static readonly AccessTools.FieldRef<SuspendedPlatformBase, bool>? SuspendedPlatformBaseActivated =
            TryFieldRef<SuspendedPlatformBase, bool>("activated");
        public static readonly AccessTools.FieldRef<SuspendedPlatformBase, PersistentBoolItem?>? SuspendedPlatformBasePersistent =
            TryFieldRef<SuspendedPlatformBase, PersistentBoolItem?>("persistent");
        public static readonly AccessTools.FieldRef<ActivatorPlatform, bool>? ActivatorPlatformIsBroken =
            TryFieldRef<ActivatorPlatform, bool>("isBroken");
        public static readonly AccessTools.FieldRef<RosaryCache, PersistentIntItem?>? RosaryCachePersistent =
            TryFieldRef<RosaryCache, PersistentIntItem?>("persistent");
        public static readonly AccessTools.FieldRef<RosaryCache, int>? RosaryCacheState =
            TryFieldRef<RosaryCache, int>("<State>k__BackingField");
        public static readonly Func<RosaryCache, int>? RosaryCacheGetStateCount =
            CompileIntMethod<RosaryCache>("get_StateCount");
        public static readonly AccessTools.FieldRef<BreakableObject, bool>? BreakableObjectActivated =
            TryFieldRef<BreakableObject, bool>("activated");
        public static readonly AccessTools.FieldRef<BreakableInfectedVine, bool>? BreakableVineActivated =
            TryFieldRef<BreakableInfectedVine, bool>("activated");
        public static readonly AccessTools.FieldRef<Gate, bool>? GateActivated =
            TryFieldRef<Gate, bool>("activated");

        public static readonly AccessTools.FieldRef<Lever, bool>? LeverActivated =
            TryFieldRef<Lever, bool>("activated");
        public static readonly AccessTools.FieldRef<Lever, PersistentBoolItem?>? LeverPersistent =
            TryFieldRef<Lever, PersistentBoolItem?>("persistent");
        public static readonly AccessTools.FieldRef<Lever, string?>? LeverPdBool =
            TryFieldRef<Lever, string?>("playerDataBool");

        public static readonly AccessTools.FieldRef<Lever_tk2d, bool>? LeverTk2dActivated =
            TryFieldRef<Lever_tk2d, bool>("activated");
        public static readonly AccessTools.FieldRef<Lever_tk2d, string?>? LeverTk2dPdBool =
            TryFieldRef<Lever_tk2d, string?>("setPlayerDataBool");
        public static readonly AccessTools.FieldRef<Lever_tk2d, UnlockablePropBase[]?>? LeverTk2dGates =
            TryFieldRef<Lever_tk2d, UnlockablePropBase[]?>("connectedGates");
        public static readonly AccessTools.FieldRef<Lever_tk2d, PlayMakerFSM[]?>? LeverTk2dFsmGates =
            TryFieldRef<Lever_tk2d, PlayMakerFSM[]?>("fsmGates");
        public static readonly AccessTools.FieldRef<Lever_tk2d, string?>? LeverTk2dFsmEvent =
            TryFieldRef<Lever_tk2d, string?>("fsmActivateEvent");
        public static readonly AccessTools.FieldRef<Lever_tk2d, Collider2D?>? LeverTk2dCollider =
            TryFieldRef<Lever_tk2d, Collider2D?>("activeCollider");
        public static readonly AccessTools.FieldRef<Lever_tk2d, GameObject[]?>? LeverTk2dCamLocks =
            TryFieldRef<Lever_tk2d, GameObject[]?>("camLocks");
        public static readonly AccessTools.FieldRef<Lever_tk2d, GameObject?>? LeverTk2dTinker =
            TryFieldRef<Lever_tk2d, GameObject?>("activatedTinker");

        public static readonly AccessTools.FieldRef<PersistentActivator, bool>? ActivatorIsActivated =
            TryFieldRef<PersistentActivator, bool>("isActivated");
        public static readonly AccessTools.FieldRef<PersistentActivator, PersistentBoolItem?>? ActivatorPersistent =
            TryFieldRef<PersistentActivator, PersistentBoolItem?>("persistent");

        public static readonly AccessTools.FieldRef<PersistentPressurePlate, PersistentBoolItem?>? PlatePersistent =
            TryFieldRef<PersistentPressurePlate, PersistentBoolItem?>("persistent");
        public static readonly AccessTools.FieldRef<PersistentPressurePlate, string?>? PlatePdBool =
            TryFieldRef<PersistentPressurePlate, string?>("playerDataBool");
        public static readonly AccessTools.FieldRef<PersistentPressurePlate, bool>? PlateActivated =
            TryFieldRef<PersistentPressurePlate, bool>("activated");
        public static readonly Action<PersistentPressurePlate>? PlateActivate =
            CompileVoidMethod<PersistentPressurePlate>("Activate");

        public static readonly AccessTools.FieldRef<TempPressurePlate, bool>? TempPlateIsActivated =
            TryFieldRef<TempPressurePlate, bool>("isActivated");
        public static readonly Action<PressurePlateBase, bool>? PressurePlateStartDrop =
            CompileBoolMethod<PressurePlateBase>("StartDrop");

        public static readonly AccessTools.FieldRef<BridgeLever, bool>? BridgeLeverActivated =
            TryFieldRef<BridgeLever, bool>("activated");
        public static readonly Func<BridgeLever, System.Collections.IEnumerator?>? BridgeLeverOpenBridge =
            CompileEnumeratorMethod<BridgeLever>("OpenBridge");

        public static readonly AccessTools.FieldRef<HarpoonRingSlideLock, bool>? HarpoonRingIsComplete =
            TryFieldRef<HarpoonRingSlideLock, bool>("isComplete");
        public static readonly AccessTools.FieldRef<HarpoonRingSlideLock, PersistentBoolItem?>? HarpoonRingPersistent =
            TryFieldRef<HarpoonRingSlideLock, PersistentBoolItem?>("persistent");

        public static readonly AccessTools.FieldRef<Trapdoor, bool>? TrapdoorIsOpen =
            TryFieldRef<Trapdoor, bool>("isOpen");
        public static readonly AccessTools.FieldRef<Trapdoor, PersistentBoolItem?>? TrapdoorPersistent =
            TryFieldRef<Trapdoor, PersistentBoolItem?>("persistent");

        public static readonly AccessTools.FieldRef<WeaverLiftButton, bool>? WeaverLiftButtonIsActive =
            TryFieldRef<WeaverLiftButton, bool>("isActive");
        public static readonly AccessTools.FieldRef<WeaverLiftButton, PersistentBoolItem?>? WeaverLiftButtonPersistent =
            TryFieldRef<WeaverLiftButton, PersistentBoolItem?>("persistent");
        public static readonly Action<WeaverLiftButton>? WeaverLiftButtonOnHit =
            CompileVoidMethod<WeaverLiftButton>("OnHit");

        public static readonly AccessTools.FieldRef<CollectableItem, Quest?>? CollectableItemUseQuestForCap =
            TryFieldRef<CollectableItem, Quest?>("useQuestForCap");
        public static readonly AccessTools.FieldRef<ItemReceptacle, bool>? ItemReceptacleIsActivated =
            TryFieldRef<ItemReceptacle, bool>("isActivated");
        public static readonly Action<ItemReceptacle>? ItemReceptacleStartedActivated =
            CompileVoidMethod<ItemReceptacle>("StartedActivated");

        public static readonly AccessTools.FieldRef<PersistentItem<bool>, PlayMakerFSM?>? PersistentBoolFsm =
            TryFieldRef<PersistentItem<bool>, PlayMakerFSM?>("fsm");
        public static readonly AccessTools.FieldRef<PersistentItem<bool>, bool>? PersistentBoolStarted =
            TryFieldRef<PersistentItem<bool>, bool>("started");
        public static readonly AccessTools.FieldRef<PersistentItem<bool>, bool>? PersistentBoolDontSave =
            TryFieldRef<PersistentItem<bool>, bool>("dontSave");

        // ---- Bench & Semi-Persistent SceneData Reset ----
        public static readonly Action<SceneData>? SceneDataResetSemiPersistent =
            CompileVoidMethod<SceneData>("ResetSemiPersistentItems");

        // ---- BattleScene Internals ----
        public static readonly AccessTools.FieldRef<BattleScene, int>? BattleLoopsUntilDeactivate =
            TryFieldRef<BattleScene, int>("loopsUntilDeactivate");
        public static readonly AccessTools.FieldRef<BattleScene, int>? BattleCurrentEnemies =
            TryFieldRef<BattleScene, int>("currentEnemies");
        public static readonly AccessTools.FieldRef<BattleScene, GameObject[]?>? BattleCamLocks =
            TryFieldRef<BattleScene, GameObject[]?>("camLocks");
        public static readonly AccessTools.FieldRef<BattleScene, PlayMakerFSM[]?>? BattleGates =
            TryFieldRef<BattleScene, PlayMakerFSM[]?>("gateFsms");
        public static readonly AccessTools.FieldRef<BattleScene, BoxCollider2D?>? BattleBoxCollider =
            TryFieldRef<BattleScene, BoxCollider2D?>("boxCollider2D");
        public static readonly AccessTools.FieldRef<BattleScene, PolygonCollider2D?>? BattlePolygonCollider =
            TryFieldRef<BattleScene, PolygonCollider2D?>("polygonCollider2D");
        public static readonly Action<BattleScene>? BattleLockIn =
            CompileVoidMethod<BattleScene>("LockInBattle");
        public static readonly Action<BattleScene>? BattleCompletedCall =
            CompileVoidMethod<BattleScene>("BattleCompleted");
        public static readonly Func<BattleScene, int, System.Collections.IEnumerator?>? BattleStartWave =
            CompileBattleStartWave();
        public static readonly Func<BattleScene, bool, System.Collections.IEnumerator?>? BattleEndBattle =
            CompileBattleEndBattle();

        public static void LogMissingBindings(ManualLogSource? log)
        {
            if (log == null) return;
            var missing = new List<string>();
            if (GameMapGetMapPosition == null) missing.Add("GameMap.GetMapPosition");
            if (HmEvasionByHitRemaining == null) missing.Add("HealthManager.evasionByHitRemaining");
            if (HmSendDamageTo == null) missing.Add("HealthManager.sendDamageTo");
            if (BattleStarted == null) missing.Add("BattleScene.started");
            if (BattleCompleted == null) missing.Add("BattleScene.completed");
            if (ObjectPoolPooledObjects == null) missing.Add("ObjectPool.pooledObjects");
            if (PlateActivate == null) missing.Add("PersistentPressurePlate.Activate");

            if (missing.Count > 0)
                log.LogWarning($"GameInterop missing optional bindings: {string.Join(", ", missing)}");
        }

        private static AccessTools.FieldRef<T, TField>? TryFieldRef<T, TField>(string fieldName) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, TField>(fieldName);
            }
            catch
            {
                return null;
            }
        }

        private static Action<T>? CompileVoidMethod<T>(string methodName) where T : class
        {
            try
            {
                MethodInfo? mi = typeof(T).GetMethod(methodName, AnyInstance, null, Type.EmptyTypes, null);
                if (mi == null) return null;
                var inst = Expression.Parameter(typeof(T), "inst");
                var call = Expression.Call(inst, mi);
                return Expression.Lambda<Action<T>>(call, inst).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<T, int>? CompileIntMethod<T>(string methodName) where T : class
        {
            try
            {
                MethodInfo? mi = typeof(T).GetMethod(methodName, AnyInstance, null, Type.EmptyTypes, null);
                if (mi == null || mi.ReturnType != typeof(int)) return null;
                var inst = Expression.Parameter(typeof(T), "inst");
                var call = Expression.Call(inst, mi);
                return Expression.Lambda<Func<T, int>>(call, inst).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Action<T, bool>? CompileBoolMethod<T>(string methodName) where T : class
        {
            try
            {
                MethodInfo? mi = typeof(T).GetMethod(methodName, AnyInstance, null, new[] { typeof(bool) }, null);
                if (mi == null) return null;
                var inst = Expression.Parameter(typeof(T), "inst");
                var arg = Expression.Parameter(typeof(bool), "arg");
                var call = Expression.Call(inst, mi, arg);
                return Expression.Lambda<Action<T, bool>>(call, inst, arg).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<T, System.Collections.IEnumerator?>? CompileEnumeratorMethod<T>(string methodName) where T : class
        {
            try
            {
                MethodInfo? mi = typeof(T).GetMethod(methodName, AnyInstance, null, Type.EmptyTypes, null);
                if (mi == null || !typeof(System.Collections.IEnumerator).IsAssignableFrom(mi.ReturnType)) return null;
                var inst = Expression.Parameter(typeof(T), "inst");
                var call = Expression.Convert(Expression.Call(inst, mi), typeof(System.Collections.IEnumerator));
                return Expression.Lambda<Func<T, System.Collections.IEnumerator?>>(call, inst).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<GameMap, Vector2, GameMapScene?, GameObject?, Vector2, Vector2, Vector2>? CompileGetMapPosition()
        {
            try
            {
                MethodInfo? mi = typeof(GameMap).GetMethod(
                    "GetMapPosition",
                    AnyInstance,
                    null,
                    new[] { typeof(Vector2), typeof(GameMapScene), typeof(GameObject), typeof(Vector2), typeof(Vector2) },
                    null);
                if (mi == null || mi.ReturnType != typeof(Vector2)) return null;

                var pMap = Expression.Parameter(typeof(GameMap), "map");
                var pPos = Expression.Parameter(typeof(Vector2), "pos");
                var pScene = Expression.Parameter(typeof(GameMapScene), "scene");
                var pObj = Expression.Parameter(typeof(GameObject), "obj");
                var pScenePos = Expression.Parameter(typeof(Vector2), "scenePos");
                var pSceneSize = Expression.Parameter(typeof(Vector2), "sceneSize");

                var call = Expression.Call(pMap, mi, pPos, pScene, pObj, pScenePos, pSceneSize);
                return Expression.Lambda<Func<GameMap, Vector2, GameMapScene?, GameObject?, Vector2, Vector2, Vector2>>(
                    call, pMap, pPos, pScene, pObj, pScenePos, pSceneSize).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<BattleScene, int, System.Collections.IEnumerator?>? CompileBattleStartWave()
        {
            try
            {
                MethodInfo? mi = typeof(BattleScene).GetMethod("StartWave", AnyInstance, null, new[] { typeof(int) }, null);
                if (mi == null || !typeof(System.Collections.IEnumerator).IsAssignableFrom(mi.ReturnType)) return null;
                var pInst = Expression.Parameter(typeof(BattleScene), "inst");
                var pWave = Expression.Parameter(typeof(int), "wave");
                var call = Expression.Convert(Expression.Call(pInst, mi, pWave), typeof(System.Collections.IEnumerator));
                return Expression.Lambda<Func<BattleScene, int, System.Collections.IEnumerator?>>(call, pInst, pWave).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<BattleScene, bool, System.Collections.IEnumerator?>? CompileBattleEndBattle()
        {
            try
            {
                MethodInfo? mi = typeof(BattleScene).GetMethod("EndBattle", AnyInstance, null, new[] { typeof(bool) }, null);
                if (mi == null || !typeof(System.Collections.IEnumerator).IsAssignableFrom(mi.ReturnType)) return null;
                var pInst = Expression.Parameter(typeof(BattleScene), "inst");
                var pWait = Expression.Parameter(typeof(bool), "waitExtra");
                var call = Expression.Convert(Expression.Call(pInst, mi, pWait), typeof(System.Collections.IEnumerator));
                return Expression.Lambda<Func<BattleScene, bool, System.Collections.IEnumerator?>>(call, pInst, pWait).Compile();
            }
            catch
            {
                return null;
            }
        }
    }
}
