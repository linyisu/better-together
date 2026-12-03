using BepInEx;
using BetterTogether.Bridge;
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

        private void Awake()
        {
            var host = new GameObject("BetterTogether_NativeMenuUI");
            DontDestroyOnLoad(host);
            var controller = host.AddComponent<NativeCoopMenuController>();
            controller.Initialize(Logger);
            Logger.LogInfo($"{PluginName} v{PluginVersion} ready (100% native cloned MenuScreen, zero IMGUI).");
        }
    }
}
