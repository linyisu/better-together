using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge.Patches
{
    /// <summary>
    /// Observes Silksong's ObjectPool.Spawn to replicate detached Hornet projectiles, tools, and skill VFX.
    /// </summary>
    [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn),
        new[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) })]
    internal static class ObjectPoolVfxPatch
    {
        internal static bool Suppress;

        private static void Postfix(GameObject prefab, Vector3 position, Quaternion rotation, GameObject __result)
        {
            if (Suppress || __result == null || prefab == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            Suppress = true;
            try
            {
                rt.VfxSync.OnLocalPoolSpawn(prefab, __result, position, rotation);
            }
            finally
            {
                Suppress = false;
            }
        }
    }
}
