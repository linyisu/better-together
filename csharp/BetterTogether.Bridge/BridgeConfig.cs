using BepInEx.Configuration;
using BetterTogether.Native;

namespace BetterTogether.Bridge
{
    public sealed class BridgeConfig
    {
        public ConfigEntry<string> PlayerName { get; }
        public ConfigEntry<string> PersistentPlayerUuid { get; }
        public ConfigEntry<string> DefaultRoomName { get; }
        public ConfigEntry<string> DefaultRoomPin { get; }
        public ConfigEntry<string> LastDirectIp { get; }
        public ConfigEntry<TransportBackend> PreferredBackend { get; }
        public ConfigEntry<int> MaxPlayers { get; }
        public ConfigEntry<int> DirectLanPort { get; }
        public ConfigEntry<int> LanDiscoveryPort { get; }
        public ConfigEntry<int> PeerTimeoutMs { get; }
        public ConfigEntry<bool> UseRelay { get; }
        public ConfigEntry<bool> EnableLanDiscovery { get; }
        public ConfigEntry<bool> AutoReconnect { get; }
        public ConfigEntry<int> InterpolationDelayMs { get; }
        public ConfigEntry<bool> AdaptiveInterpolation { get; }
        public ConfigEntry<int> InterpolationDelayMaxMs { get; }
        public ConfigEntry<RustLogLevel> RustLogVerbosity { get; }
        public ConfigEntry<int> PlayerSyncHz { get; }
        public ConfigEntry<int> EnemySyncHz { get; }
        public ConfigEntry<float> BossHpMultiplier { get; }
        public ConfigEntry<float> EnemyHpMultiplier { get; }
        public ConfigEntry<int> BossHpThreshold { get; }
        public ConfigEntry<bool> SyncWorldProgress { get; }
        public ConfigEntry<bool> EnablePersistentPlayerProfiles { get; }
        public ConfigEntry<bool> EnableRemoteAudio { get; }
        public ConfigEntry<bool> EnableMapIcons { get; }
        public ConfigEntry<bool> ShowNameplates { get; }
        public ConfigEntry<bool> ShowOffscreenIndicators { get; }
        public ConfigEntry<bool> EnableSparringHitbox { get; }
        public ConfigEntry<float> CloakHueShift { get; }

        public BridgeConfig(ConfigFile cfg)
        {
            string defaultName = string.IsNullOrWhiteSpace(System.Environment.UserName)
                ? "Hornet"
                : System.Environment.UserName;
            PlayerName = cfg.Bind("General", "PlayerName", defaultName,
                "Display name shown to teammates");
            PersistentPlayerUuid = cfg.Bind("General", "PersistentPlayerUuid", System.Guid.NewGuid().ToString("N"),
                "Stable local UUID used to persist your co-op character profile when Steam is unavailable");
            if (string.IsNullOrWhiteSpace(PersistentPlayerUuid.Value))
                PersistentPlayerUuid.Value = System.Guid.NewGuid().ToString("N");
            DefaultRoomName = cfg.Bind("General", "DefaultRoomName", "Pharloom",
                "Default room name when hosting");
            DefaultRoomPin = cfg.Bind("General", "DefaultRoomPin", "",
                "Optional short room PIN (leave empty for no PIN)");
            LastDirectIp = cfg.Bind("Network", "LastDirectIp", "",
                "Last manually entered Direct LAN host IP or IP:Port");
            PreferredBackend = cfg.Bind("Network", "PreferredBackend", TransportBackend.IrohP2p,
                "Preferred transport backend: IrohP2p, SteamSockets, or DirectLan");
            MaxPlayers = cfg.Bind("Network", "MaxPlayers", 4,
                "Maximum players allowed in a hosted room (2-16)");
            DirectLanPort = cfg.Bind("Network", "DirectLanPort", 27102,
                "Default TCP port used for Direct LAN hosting and connecting (1024-65535)");
            LanDiscoveryPort = cfg.Bind("Network", "LanDiscoveryPort", 27101,
                "UDP port used for LAN broadcast discovery (1024-65535)");
            PeerTimeoutMs = cfg.Bind("Network", "PeerTimeoutMs", 15000,
                "Heartbeat timeout in ms before disconnecting an unresponsive peer (3000-120000)");
            UseRelay = cfg.Bind("Network", "UseRelay", true,
                "Enable encrypted iroh relay fallback for internet NAT traversal");
            EnableLanDiscovery = cfg.Bind("Network", "EnableLanDiscovery", true,
                "Broadcast/scan LAN rooms over UDP for zero-config local play");
            AutoReconnect = cfg.Bind("Network", "AutoReconnect", true,
                "Automatically reconnect on unexpected network drop");
            InterpolationDelayMs = cfg.Bind("Sync", "InterpolationDelayMs", 60,
                "Base interpolation delay in ms (floor). Must exceed one send interval (33 ms at 30 Hz). " +
                "Remote avatars are rendered this far in the past so two snapshots always bracket the render time");
            AdaptiveInterpolation = cfg.Bind("Sync", "AdaptiveInterpolation", true,
                "Grow the interpolation delay with measured jitter (p90 packet lateness) so remote avatars " +
                "stop rubber-banding on Wi-Fi; falls back slowly (20 ms/s) when the link cleans up");
            InterpolationDelayMaxMs = cfg.Bind("Sync", "InterpolationDelayMaxMs", 250,
                "Upper bound of the adaptive interpolation delay in ms (60-600). Higher = smoother but the " +
                "remote avatar is drawn further in the past");
            RustLogVerbosity = cfg.Bind("Sync", "RustLogLevel", BetterTogether.Native.RustLogLevel.Info,
                "Maximum severity of Rust core (transport/interpolator) log lines forwarded to the BepInEx log");
            PlayerSyncHz = cfg.Bind("Sync", "PlayerSyncHz", 30,
                "Player motion send rate in Hz (15-60)");
            EnemySyncHz = cfg.Bind("Sync", "EnemySyncHz", 20,
                "Authoritative enemy/boss motion send rate in Hz (10-30)");
            BossHpMultiplier = cfg.Bind("Gameplay", "BossHpMultiplier", 1.0f,
                "Extra Boss HP scaling per additional player in the scene");
            EnemyHpMultiplier = cfg.Bind("Gameplay", "EnemyHpMultiplier", 0.5f,
                "Extra regular enemy HP scaling per additional player in the scene");
            BossHpThreshold = cfg.Bind("Gameplay", "BossHpThreshold", 160,
                "Fallback HP threshold to classify an enemy as a Boss when no BossSceneController is present");
            SyncWorldProgress = cfg.Bind("Gameplay", "SyncWorldProgress", true,
                "Sync doors, levers, walls, and world flags across players");
            EnablePersistentPlayerProfiles = cfg.Bind("Gameplay", "EnablePersistentPlayerProfiles", true,
                "Persist each Guest's crests, tools, rosaries, shards, and upgrades in Host sidecar files (MC-style co-op saves)");
            EnableRemoteAudio = cfg.Bind("Audio", "EnableRemoteAudio", true,
                "Play distance-attenuated action and skill SFX from teammates");
            EnableMapIcons = cfg.Bind("UI", "EnableMapIcons", true,
                "Show teammate compass markers on Quick Map and Wide Map");
            ShowNameplates = cfg.Bind("UI", "ShowNameplates", true,
                "Show native overhead nameplates above teammates");
            ShowOffscreenIndicators = cfg.Bind("UI", "ShowOffscreenIndicators", true,
                "Show screen-edge directional arrow + distance when a same-scene teammate is off-screen");
            EnableSparringHitbox = cfg.Bind("Gameplay", "EnableSparringHitbox", true,
                "Allow non-damaging sparring/pogo sword clashes between teammates (strictly zero PvP damage)");
            CloakHueShift = cfg.Bind("UI", "CloakHueShift", 0f,
                "Procedural GPU HSV hue shift for Hornet's cloak (-1.0..1.0; 0 = default crimson, synced to teammates)");
        }
    }
}
