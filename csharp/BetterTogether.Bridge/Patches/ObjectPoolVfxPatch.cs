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
        private static bool _suppress;

        private static void Postfix(GameObject prefab, Vector3 position, Quaternion rotation, GameObject __result)
        {
            if (_suppress || __result == null || prefab == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || !rt.Session.IsActive) return;

            _suppress = true;
            try
            {
                rt.VfxSync.OnLocalPoolSpawn(prefab, __result, position, rotation);
            }
            finally
            {
                _suppress = false;
            }
        }
    }
}
