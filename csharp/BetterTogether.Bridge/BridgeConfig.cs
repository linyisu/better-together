using BepInEx.Configuration;
using BetterTogether.Native;

namespace BetterTogether.Bridge
{
    public sealed class BridgeConfig
    {
        public ConfigEntry<string> PlayerName { get; }
        public ConfigEntry<string> DefaultRoomName { get; }
        public ConfigEntry<string> DefaultRoomPin { get; }
        public ConfigEntry<TransportBackend> PreferredBackend { get; }
        public ConfigEntry<bool> UseRelay { get; }
        public ConfigEntry<bool> EnableLanDiscovery { get; }
        public ConfigEntry<bool> AutoReconnect { get; }
        public ConfigEntry<int> InterpolationDelayMs { get; }
        public ConfigEntry<int> PlayerSyncHz { get; }
        public ConfigEntry<int> EnemySyncHz { get; }
        public ConfigEntry<float> BossHpMultiplier { get; }
        public ConfigEntry<float> EnemyHpMultiplier { get; }
        public ConfigEntry<bool> SyncWorldProgress { get; }
        public ConfigEntry<bool> EnableRemoteAudio { get; }
        public ConfigEntry<bool> EnableMapIcons { get; }
        public ConfigEntry<bool> ShowNameplates { get; }
        public ConfigEntry<bool> EnableSparringHitbox { get; }

        public BridgeConfig(ConfigFile cfg)
        {
            PlayerName = cfg.Bind("General", "PlayerName", System.Environment.UserName,
                "Display name shown to teammates");
            DefaultRoomName = cfg.Bind("General", "DefaultRoomName", "Pharloom",
                "Default room name when hosting");
            DefaultRoomPin = cfg.Bind("General", "DefaultRoomPin", "",
                "Optional short room PIN (leave empty for no PIN)");
            PreferredBackend = cfg.Bind("Network", "PreferredBackend", TransportBackend.IrohP2p,
                "Preferred transport backend: IrohP2p (QUIC P2P + Relay + LAN) or SteamSockets (Steam Friends + SDR)");
            UseRelay = cfg.Bind("Network", "UseRelay", true,
                "Enable encrypted iroh relay fallback for internet NAT traversal");
            EnableLanDiscovery = cfg.Bind("Network", "EnableLanDiscovery", true,
                "Broadcast/scan LAN rooms over UDP for zero-config local play");
            AutoReconnect = cfg.Bind("Network", "AutoReconnect", true,
                "Automatically reconnect on unexpected network drop");
            InterpolationDelayMs = cfg.Bind("Sync", "InterpolationDelayMs", 55,
                "Rust Hermite snapshot interpolation delay in ms (35-60 LAN, 60-95 Internet)");
            PlayerSyncHz = cfg.Bind("Sync", "PlayerSyncHz", 30,
                "Player motion send rate in Hz (20-60)");
            EnemySyncHz = cfg.Bind("Sync", "EnemySyncHz", 20,
                "Authoritative enemy/boss motion send rate in Hz (15-30)");
            BossHpMultiplier = cfg.Bind("Gameplay", "BossHpMultiplier", 1.0f,
                "Extra Boss HP scaling per additional player in the scene");
            EnemyHpMultiplier = cfg.Bind("Gameplay", "EnemyHpMultiplier", 0.5f,
                "Extra regular enemy HP scaling per additional player in the scene");
            SyncWorldProgress = cfg.Bind("Gameplay", "SyncWorldProgress", true,
                "Sync doors, levers, walls, and world flags across players");
            EnableRemoteAudio = cfg.Bind("Audio", "EnableRemoteAudio", true,
                "Play distance-attenuated action and skill SFX from teammates");
            EnableMapIcons = cfg.Bind("UI", "EnableMapIcons", true,
                "Show teammate compass markers on Quick Map and Wide Map");
            ShowNameplates = cfg.Bind("UI", "ShowNameplates", true,
                "Show native TMP overhead nameplates above teammates");
            EnableSparringHitbox = cfg.Bind("Gameplay", "EnableSparringHitbox", true,
                "Allow non-damaging sparring/pogo sword clashes between teammates (strictly zero PvP damage)");
        }
    }
}
