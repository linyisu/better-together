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
        public const string PluginVersion = "0.2.1";

        private Harmony? _harmony;
        private BridgeRuntime? _runtime;

        private void Awake()
        {
            string? customCfgPath = Environment.GetEnvironmentVariable("BT_CONFIG_FILE");
            var cfgFile = !string.IsNullOrWhiteSpace(customCfgPath)
                ? new BepInEx.Configuration.ConfigFile(customCfgPath, saveOnInit: true)
                : Config;
            var cfg = new BridgeConfig(cfgFile);

            var root = new GameObject("BetterTogether_Runtime");
            DontDestroyOnLoad(root);
            _runtime = root.AddComponent<BridgeRuntime>();
            _runtime.Initialize(cfg, Logger);

            _harmony = new Harmony(PluginGuid);
            int classCount = 0;
            int failCount = 0;
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
            {
                if (type == null) continue;
                var patchAttrs = type.GetCustomAttributes(typeof(HarmonyPatch), inherit: true);
                if (patchAttrs == null || patchAttrs.Length == 0) continue;

                try
                {
                    _harmony.CreateClassProcessor(type).Patch();
                    classCount++;
                }
                catch (Exception ex)
                {
                    failCount++;
                    Logger.LogError($"Harmony patch failed on {type.FullName}: {ex}");
                }
            }

            int patchedCount = 0;
            foreach (var _ in _harmony.GetPatchedMethods()) patchedCount++;
            Logger.LogInfo(
                $"Harmony self-check: {patchedCount} bridge methods across {classCount} patch classes patched cleanly (failures={failCount}).");

            Logger.LogInfo($"{PluginName} v{PluginVersion} (proto=v4) loaded (DirectLAN TCP+UDP, iroh QUIC, Steam SDR, persistent per-player co-op saves, live contraption sync).");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}
