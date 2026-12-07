use serde::{Deserialize, Serialize};

use crate::ids::{NetEntityId, PlayerId, SceneId, VfxInstanceId};

/// Wire protocol version checked during handshake.
/// v2: `PlayerAnim` carries a `seq` and travels on the unreliable channel (repeated, de-duplicated
/// by the receiver); small unreliable packets are coalesced into `WirePacket::Batch` datagrams.
/// v3: Adds `PeerIdentity` (stable `player_key` + `mod_version`), `RoomRulesSync` (host gameplay
/// rules), and `UploadPlayerProfile` (zstd-compressed per-player persistent save delta).
/// v4: Adds `SceneObjectTrigger` for real-time contraption/breakable sync with late-entry replay.
pub const PROTOCOL_VERSION: u16 = 4;

/// ALPN identifier negotiated over QUIC / iroh.
pub const ALPN: &[u8] = b"better-together/silksong/1";

/// Maximum accepted reliable frame size (8 MiB, sufficient for late-game compressed/uncompressed host saves).
pub const MAX_RELIABLE_FRAME_BYTES: usize = 8 * 1024 * 1024;

/// Maximum safe unreliable QUIC datagram payload size.
pub const MAX_DATAGRAM_BYTES: usize = 1200;

/// LAN auto-discovery UDP broadcast port.
pub const LAN_DISCOVERY_PORT: u16 = 27101;

/// Transport delivery channel classification.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ChannelKind {
    /// Ordered, reliable delivery (QUIC bidirectional stream / Steam reliable).
    Reliable,
    /// Unordered, best-effort low-latency delivery (QUIC datagram / Steam unreliable).
    Unreliable,
}

/// Host routing scope for incoming peer packets.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ForwardScope {
    /// Handled strictly by the room host/coordinator; not relayed directly.
    HostOnly,
    /// Broadcast to all other players in the room.
    Room,
    /// Broadcast to all other players currently in `SceneId`.
    Scene(SceneId),
    /// Forward only to the current authoritative owner of `SceneId`.
    SceneOwner(SceneId),
    /// Forward only to a single target player.
    Targeted(PlayerId),
}

/// Equipped crest identifier for visual synchronization on remote Hornet avatars.
/// Existing discriminants `0..=7` are preserved for wire/golden compatibility.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[repr(u8)]
pub enum ToolCrestId {
    #[default]
    Unknown = 0,
    HunterV3 = 1,
    Reaper = 2,
    Wanderer = 3,
    Warrior = 4,
    Witch = 5,
    Toolmaster = 6,
    Spell = 7,
    Hunter = 8,
    HunterV2 = 9,
    Cursed = 10,
    Cloakless = 11,
}

/// Host save synchronization mode requested by a joining peer.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[repr(u8)]
pub enum HostSaveSyncMode {
    /// Load the host's full save in memory with local disk writes blocked.
    FullHostSave = 0,
    /// Keep the guest's character stats/equipment and only merge world progress flags.
    HostWorldOnly = 1,
}

/// Compact motion snapshot used for both players and enemies.
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct MotionSnapshot {
    pub seq: u32,
    /// Sender monotonic clock in milliseconds.
    pub timestamp_ms: u32,
    pub x: f32,
    pub y: f32,
    pub vx: f32,
    pub vy: f32,
    pub scale_x: f32,
}

/// Authoritative gameplay room rules pushed by the room Host to Guests upon join / settings change.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct RoomRules {
    pub boss_hp_multiplier: f32,
    pub enemy_hp_multiplier: f32,
    pub boss_hp_threshold: i32,
    pub sync_world_progress: bool,
    pub enable_sparring_hitbox: bool,
}

impl Default for RoomRules {
    fn default() -> Self {
        Self {
            boss_hp_multiplier: 1.0,
            enemy_hp_multiplier: 0.5,
            boss_hp_threshold: 160,
            sync_world_progress: true,
            enable_sparring_hitbox: true,
        }
    }
}

/// Summary of a room member sent in `Welcome` and `PlayerJoined`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PeerSummary {
    pub player_id: PlayerId,
    pub name: String,
    pub scene_name: String,
    pub scene_id: SceneId,
}

/// Damage event forwarded from a non-owner player to the SceneOwner for authoritative resolution.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct EnemyDamageInfo {
    pub scene_id: SceneId,
    pub entity_id: NetEntityId,
    pub damage_dealt: i32,
    pub multiplier: f32,
    pub attack_type: u8,
    pub direction: f32,
    pub magnitude_multiplier: f32,
    pub special_type: u8,
}

/// World progression flag update (after passing `WorldFlagFilter`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub enum WorldFlagValue {
    PersistentBool {
        scene_name: String,
        object_id: String,
        value: bool,
    },
    PersistentInt {
        scene_name: String,
        object_id: String,
        value: i32,
    },
    PlayerDataBool {
        field_name: String,
        value: bool,
    },
    PlayerDataInt {
        field_name: String,
        value: i32,
    },
}

/// Top-level network envelope carrying sender attribution and payload.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WireEnvelope {
    pub sender: PlayerId,
    pub packet: WirePacket,
}

/// Strongly typed wire protocol messages.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum WirePacket {
    // --- Session & Health ---
    Hello {
        protocol_version: u16,
        room_pin: String,
        player_name: String,
    },
    Welcome {
        assigned_player_id: PlayerId,
        host_player_id: PlayerId,
        server_tick_ms: u64,
        peers: Vec<PeerSummary>,
        scene_owners: Vec<(SceneId, PlayerId)>,
    },
    Rejected {
        reason: String,
    },
    PlayerJoined {
        peer: PeerSummary,
    },
    PlayerLeft {
        player_id: PlayerId,
        new_host_id: PlayerId,
    },
    Ping {
        seq: u32,
        client_time_ms: u64,
    },
    Pong {
        seq: u32,
        client_time_ms: u64,
        server_time_ms: u64,
    },

    // --- Player & Visuals ---
    SceneChange {
        scene_name: String,
        scene_id: SceneId,
    },
    SceneOwnerChanged {
        scene_id: SceneId,
        owner_id: PlayerId,
        dead_entities: Vec<NetEntityId>,
        battle_waves: Vec<(String, i32)>,
    },
    PlayerMotion {
        scene_id: SceneId,
        snapshot: MotionSnapshot,
    },
    PlayerAnim {
        scene_id: SceneId,
        /// Sender-side monotonically increasing id; receivers drop packets whose seq is not newer
        /// than the last applied one, which makes the unreliable-channel repeats idempotent.
        seq: u32,
        clip_name: String,
        crest: ToolCrestId,
        start_frame: i32,
        fps: f32,
    },
    PlayerSubAnim {
        scene_id: SceneId,
        relative_path: String,
        clip_name: String,
        visible: bool,
        duration_sec: f32,
    },
    PlayerParticle {
        scene_id: SceneId,
        relative_path: String,
        playing: bool,
    },
    VfxSpawn {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        prefab_name: String,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
        scale_y: f32,
    },
    VfxMove {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
    },
    VfxDespawn {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
    },

    // --- Enemy & Boss Authority ---
    EnemyMotion {
        scene_id: SceneId,
        entity_id: NetEntityId,
        snapshot: MotionSnapshot,
    },
    EnemyFsmState {
        scene_id: SceneId,
        entity_id: NetEntityId,
        fsm_name: String,
        state_name: String,
    },
    EnemyTarget {
        scene_id: SceneId,
        entity_id: NetEntityId,
        target_player_id: PlayerId,
    },
    EnemyDamage(EnemyDamageInfo),
    EnemyHp {
        scene_id: SceneId,
        entity_id: NetEntityId,
        hp: i32,
    },
    EnemyDie {
        scene_id: SceneId,
        entity_id: NetEntityId,
    },
    BattleWave {
        scene_id: SceneId,
        battle_object_name: String,
        wave_index: i32,
        completed: bool,
    },

    // --- World Progress, Save & Teleport ---
    WorldFlag(WorldFlagValue),
    HostSaveRequest {
        target_host_id: PlayerId,
        mode: HostSaveSyncMode,
    },
    HostSaveData {
        target_player_id: PlayerId,
        mode: HostSaveSyncMode,
        scene_name: String,
        x: f32,
        y: f32,
        /// Zstd-compressed UTF-8 JSON save payload.
        zstd_save_json: Vec<u8>,
    },
    TeleportRequest {
        target_player_id: PlayerId,
    },
    TeleportResponse {
        target_player_id: PlayerId,
        scene_name: String,
        x: f32,
        y: f32,
    },

    // --- Co-op Sparring (Zero-Damage Hitbox Feedback), Audio & Map ---
    /// Non-damaging sparring hit feedback when teammates clash/pogo each other (strictly NO PvP damage).
    PlayerSparHit {
        scene_id: SceneId,
        target_player_id: PlayerId,
        hit_x: f32,
        hit_y: f32,
        direction: f32,
        attack_type: u8,
    },
    PlayerAudio {
        scene_id: SceneId,
        clip_name: String,
        x: f32,
        y: f32,
        volume: f32,
        pitch: f32,
    },
    PlayerMapPos {
        x: f32,
        y: f32,
    },
    /// Targeted user-facing error/status notice (e.g. host not in gameplay when save/teleport requested).
    PeerNotice {
        target_player_id: PlayerId,
        message: String,
    },

    /// Coalesced container for several small unreliable packets heading to the same peer over the
    /// same tick (player/enemy motion, VFX moves, audio, anim repeats). Built only at the transport
    /// egress by `BatchingTransport`; receivers unwrap it before routing the inner packets.
    Batch(Vec<WirePacket>),

    // --- Protocol v3: Persistent Player Identity, Room Rules & Per-Player Save Profiles ---
    /// Guest reports its stable cross-session player key (`steam:<id>` or persistent `lan:<uuid>`)
    /// and Mod version right after `Welcome` on the ordered Reliable stream.
    PeerIdentity {
        player_key: String,
        mod_version: String,
    },
    /// Host pushes authoritative gameplay room rules to a specific joining peer (or whole room if `NONE`).
    RoomRulesSync {
        target_player_id: PlayerId,
        rules: RoomRules,
    },
    /// Guest uploads its personal save delta (zstd-compressed UTF-8 JSON) to Host for sidecar persistence.
    UploadPlayerProfile {
        player_key: String,
        zstd_profile_json: Vec<u8>,
    },
    /// Broadcasts player's procedural cloak HSV hue shift (`-1.0..1.0`, `0.0` = default crimson).
    PlayerAppearance {
        cloak_hue_shift: f32,
    },
    /// Reliable same-scene contraption / breakable trigger (vine doors, breakable walls,
    /// levers, gates, pressure plates) with Host replay for late scene entrants.
    SceneObjectTrigger {
        scene_id: SceneId,
        object_key: String,
        action: u8,
    },
}

impl WirePacket {
    /// Returns the preferred transport channel for this packet type.
    pub const fn channel(&self) -> ChannelKind {
        match self {
            Self::PlayerMotion { .. }
            | Self::PlayerAnim { .. }
            | Self::EnemyMotion { .. }
            | Self::VfxMove { .. }
            | Self::PlayerAudio { .. }
            | Self::PlayerMapPos { .. }
            | Self::Batch(_) => ChannelKind::Unreliable,
            _ => ChannelKind::Reliable,
        }
    }

    /// Classifies how the room host should forward an inbound peer packet.
    pub fn forward_scope(&self, sender_scene: SceneId) -> ForwardScope {
        match self {
            Self::Hello { .. }
            | Self::Welcome { .. }
            | Self::Rejected { .. }
            | Self::PlayerJoined { .. }
            | Self::PlayerLeft { .. }
            | Self::Ping { .. }
            | Self::Pong { .. }
            | Self::SceneChange { .. }
            | Self::SceneOwnerChanged { .. }
            | Self::Batch(_) => ForwardScope::HostOnly,

            Self::PlayerMotion { scene_id, .. }
            | Self::PlayerAnim { scene_id, .. }
            | Self::PlayerSubAnim { scene_id, .. }
            | Self::PlayerParticle { scene_id, .. }
            | Self::VfxSpawn { scene_id, .. }
            | Self::VfxMove { scene_id, .. }
            | Self::VfxDespawn { scene_id, .. }
            | Self::EnemyMotion { scene_id, .. }
            | Self::EnemyFsmState { scene_id, .. }
            | Self::EnemyTarget { scene_id, .. }
            | Self::EnemyHp { scene_id, .. }
            | Self::EnemyDie { scene_id, .. }
            | Self::BattleWave { scene_id, .. }
            | Self::PlayerSparHit { scene_id, .. }
            | Self::PlayerAudio { scene_id, .. }
            | Self::SceneObjectTrigger { scene_id, .. } => {
                let effective = if *scene_id == SceneId::NONE {
                    sender_scene
                } else {
                    *scene_id
                };
                if effective == SceneId::NONE {
                    ForwardScope::HostOnly
                } else {
                    ForwardScope::Scene(effective)
                }
            }

            Self::EnemyDamage(info) => {
                let effective = if info.scene_id == SceneId::NONE {
                    sender_scene
                } else {
                    info.scene_id
                };
                if effective == SceneId::NONE {
                    ForwardScope::HostOnly
                } else {
                    ForwardScope::SceneOwner(effective)
                }
            }

            Self::WorldFlag(_) | Self::PlayerMapPos { .. } | Self::PlayerAppearance { .. } => {
                ForwardScope::Room
            }

            Self::HostSaveRequest { target_host_id, .. } => ForwardScope::Targeted(*target_host_id),
            Self::HostSaveData { target_player_id, .. }
            | Self::TeleportRequest { target_player_id }
            | Self::TeleportResponse { target_player_id, .. }
            | Self::PeerNotice { target_player_id, .. } => {
                ForwardScope::Targeted(*target_player_id)
            }
            Self::PeerIdentity { .. } | Self::UploadPlayerProfile { .. } => {
                ForwardScope::Targeted(PlayerId::HOST)
            }
            Self::RoomRulesSync { target_player_id, .. } => {
                if *target_player_id == PlayerId::NONE {
                    ForwardScope::Room
                } else {
                    ForwardScope::Targeted(*target_player_id)
                }
            }
        }
    }
}

/// LAN UDP room announcement payload.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LanAnnouncement {
    pub protocol_version: u16,
    pub room_name: String,
    pub host_name: String,
    pub player_count: u8,
    pub max_players: u8,
    pub has_pin: bool,
    /// Encoded `RoomTicket` string allowing direct iroh dialing without internet DNS.
    pub ticket: String,
}
