using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Observes Silksong's ObjectPool.Spawn to replicate detached Hornet projectiles, tools, and skill VFX.
    /// Passes the spawned object's WORLD transform position/rotation (not raw `position`, which is a local
    /// offset like Vector3.zero whenever `parent != null`).
    /// </summary>
    [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn),
        new[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) })]
    internal static class ObjectPoolVfxPatch
    {
        internal static bool Suppress;

        private static void Postfix(GameObject prefab, GameObject __result)
        {
            if (Suppress || __result == null || prefab == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            Suppress = true;
            try
            {
                Transform tr = __result.transform;
                rt.VfxSync.OnLocalPoolSpawn(prefab, __result, tr.position, tr.rotation);
            }
            finally
            {
                Suppress = false;
            }
        }
    }
}
