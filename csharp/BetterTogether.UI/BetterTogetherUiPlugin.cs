using System;
using BepInEx;
using BetterTogether.Bridge;
using HarmonyLib;
using UnityEngine;

namespace BetterTogether.UI
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency(Plugin.PluginGuid)]
    public sealed class BetterTogetherUiPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.bettertogether.silksong.ui";
        public const string PluginName = "Better-Together Native UI";
        public const string PluginVersion = "0.1.0";

        private Harmony? _harmony;

        private void Awake()
        {
            var host = new GameObject("BetterTogether_NativeMenuUI");
            DontDestroyOnLoad(host);
            var controller = host.AddComponent<NativeCoopMenuController>();
            controller.Initialize(Logger);

            _harmony = new Harmony(PluginGuid);
            try
            {
                _harmony.PatchAll(typeof(BetterTogetherUiPlugin).Assembly);
            }
            catch (Exception ex)
            {
                Logger.LogError($"UI Harmony patch error: {ex}");
            }

            Logger.LogInfo($"{PluginName} v{PluginVersion} ready (100% native MenuScreen + MenuButtonList + Gamepad/Keyboard nav).");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}
