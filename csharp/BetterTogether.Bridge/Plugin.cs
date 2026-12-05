using System;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace BetterTogether.Bridge
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.bettertogether.silksong";
        public const string PluginName = "Better-Together";
        public const string PluginVersion = "0.1.0";

        private Harmony? _harmony;
        private BridgeRuntime? _runtime;

        private void Awake()
        {
            var cfg = new BridgeConfig(Config);

            var root = new GameObject("BetterTogether_Runtime");
            DontDestroyOnLoad(root);
            _runtime = root.AddComponent<BridgeRuntime>();
            _runtime.Initialize(cfg, Logger);

            _harmony = new Harmony(PluginGuid);
            try
            {
                _harmony.PatchAll(typeof(Plugin).Assembly);
                int patchedCount = 0;
                foreach (var _ in _harmony.GetPatchedMethods()) patchedCount++;
                Logger.LogInfo($"Harmony self-check: {patchedCount} bridge methods patched cleanly.");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Harmony patch error: {ex}");
            }

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded (Rust iroh QUIC + Steam Sockets dual backend, zero-PvP sparring enabled).");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}
