use serde::{Deserialize, Serialize};

use crate::{
    EnemyDamageInfo, HostSaveSyncMode, LanAnnouncement, MotionSnapshot, NetEntityId, PeerSummary,
    PlayerId, RoomRules, SceneId, ToolCrestId, VfxInstanceId, WorldFlagValue,
};

/// Batch of local game events pushed from C# into Rust once per frame.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct BridgeEventBatch {
    pub events: Vec<BridgeEvent>,
}

/// Individual local game event observed by the C# BepInEx bridge.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum BridgeEvent {
    LocalSceneChanged {
        scene_name: String,
    },
    LocalPlayerMotion {
        scene_id: SceneId,
        snapshot: MotionSnapshot,
    },
    LocalPlayerAnim {
        scene_id: SceneId,
        clip_name: String,
        crest: ToolCrestId,
        start_frame: i32,
        fps: f32,
    },
    LocalPlayerSubAnim {
        scene_id: SceneId,
        relative_path: String,
        clip_name: String,
        visible: bool,
        duration_sec: f32,
    },
    LocalPlayerParticle {
        scene_id: SceneId,
        relative_path: String,
        playing: bool,
    },
    LocalVfxSpawn {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        prefab_name: String,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
        scale_y: f32,
    },
    LocalVfxMove {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
    },
    LocalVfxDespawn {
        scene_id: SceneId,
        instance_id: VfxInstanceId,
    },
    LocalEnemyMotion {
        scene_id: SceneId,
        entity_id: NetEntityId,
        snapshot: MotionSnapshot,
    },
    LocalEnemyFsmState {
        scene_id: SceneId,
        entity_id: NetEntityId,
        fsm_name: String,
        state_name: String,
    },
    LocalEnemyTarget {
        scene_id: SceneId,
        entity_id: NetEntityId,
        target_player_id: PlayerId,
    },
    LocalEnemyDamage(EnemyDamageInfo),
    LocalEnemyHp {
        scene_id: SceneId,
        entity_id: NetEntityId,
        hp: i32,
    },
    LocalEnemyDie {
        scene_id: SceneId,
        entity_id: NetEntityId,
    },
    LocalBattleWave {
        scene_id: SceneId,
        battle_object_name: String,
        wave_index: i32,
        completed: bool,
    },
    LocalWorldFlag(WorldFlagValue),
    RequestHostSave {
        mode: HostSaveSyncMode,
    },
    ProvideHostSave {
        target_player_id: PlayerId,
        mode: HostSaveSyncMode,
        scene_name: String,
        x: f32,
        y: f32,
        raw_save_json: Vec<u8>,
    },
    RequestTeleport {
        target_player_id: PlayerId,
    },
    ProvideTeleport {
        target_player_id: PlayerId,
        scene_name: String,
        x: f32,
        y: f32,
    },
    /// Zero-damage teammate attack clash / pogo sparring event (strictly NO PvP HP loss).
    LocalPlayerSparHit {
        scene_id: SceneId,
        target_player_id: PlayerId,
        hit_x: f32,
        hit_y: f32,
        direction: f32,
        attack_type: u8,
    },
    LocalPlayerAudio {
        scene_id: SceneId,
        clip_name: String,
        x: f32,
        y: f32,
        volume: f32,
        pitch: f32,
    },
    LocalPlayerMapPos {
        x: f32,
        y: f32,
    },
    SendPeerNotice {
        target_player_id: PlayerId,
        message: String,
    },
    /// Report stable cross-session identity (`steam:<id>` / `lan:<uuid>`) & Mod version to Host.
    SetLocalIdentity {
        player_key: String,
        mod_version: String,
    },
    /// Host pushes authoritative gameplay room rules to a specific peer (or whole room if `NONE`).
    SyncRoomRules {
        target_player_id: PlayerId,
        rules: RoomRules,
    },
    /// Guest uploads personal save profile JSON (raw UTF-8; Rust zstd-compresses before sending).
    UploadPlayerProfile {
        player_key: String,
        raw_profile_json: Vec<u8>,
    },
    /// Broadcasts local player's procedural cloak HSV hue shift to all teammates.
    SetLocalAppearance {
        cloak_hue_shift: f32,
    },
    /// Local contraption / breakable triggered in the current scene (vine doors, levers, gates).
    LocalSceneObjectTrigger {
        scene_id: SceneId,
        object_key: String,
        action: u8,
    },
}

/// Interpolated 2D pose output calculated in Rust for a remote player or enemy.
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct InterpolatedPose {
    pub x: f32,
    pub y: f32,
    pub scale_x: f32,
}

/// Batch of commands polled by C# from Rust once per frame.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct BridgeCommandBatch {
    pub commands: Vec<BridgeCommand>,
}

/// High-level commands applied by the thin C# bridge onto Unity objects / UI.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum BridgeCommand {
    /// Connection lifecycle & room metadata updates.
    RoomHosted {
        local_player_id: PlayerId,
        ticket: String,
        room_pin: String,
    },
    Connected {
        local_player_id: PlayerId,
        host_player_id: PlayerId,
        peers: Vec<PeerSummary>,
        scene_owners: Vec<(SceneId, PlayerId)>,
    },
    Disconnected {
        reason: String,
    },
    ErrorNotice {
        message: String,
    },
    PeerJoined(PeerSummary),
    PeerLeft {
        player_id: PlayerId,
        new_host_id: PlayerId,
    },
    PeerSceneChanged {
        player_id: PlayerId,
        scene_name: String,
        scene_id: SceneId,
    },
    SceneOwnerUpdated {
        scene_id: SceneId,
        owner_id: PlayerId,
        dead_entities: Vec<NetEntityId>,
        battle_waves: Vec<(String, i32)>,
    },
    LanRoomsUpdated {
        rooms: Vec<LanAnnouncement>,
    },
    RttUpdated {
        rtt_ms: u32,
    },

    /// Pre-interpolated remote poses (computed in Rust so C# only sets Transform.position).
    RemotePlayerPose {
        player_id: PlayerId,
        scene_id: SceneId,
        pose: InterpolatedPose,
    },
    RemotePlayerAnim {
        player_id: PlayerId,
        scene_id: SceneId,
        clip_name: String,
        crest: ToolCrestId,
        start_frame: i32,
        fps: f32,
    },
    RemotePlayerSubAnim {
        player_id: PlayerId,
        scene_id: SceneId,
        relative_path: String,
        clip_name: String,
        visible: bool,
        duration_sec: f32,
    },
    RemotePlayerParticle {
        player_id: PlayerId,
        scene_id: SceneId,
        relative_path: String,
        playing: bool,
    },
    RemoteVfxSpawn {
        player_id: PlayerId,
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        prefab_name: String,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
        scale_y: f32,
    },
    RemoteVfxMove {
        player_id: PlayerId,
        scene_id: SceneId,
        instance_id: VfxInstanceId,
        x: f32,
        y: f32,
        rot_z: f32,
        scale_x: f32,
    },
    RemoteVfxDespawn {
        player_id: PlayerId,
        scene_id: SceneId,
        instance_id: VfxInstanceId,
    },

    /// Enemy commands.
    RemoteEnemyPose {
        scene_id: SceneId,
        entity_id: NetEntityId,
        pose: InterpolatedPose,
    },
    RemoteEnemyFsmState {
        scene_id: SceneId,
        entity_id: NetEntityId,
        fsm_name: String,
        state_name: String,
    },
    RemoteEnemyTarget {
        scene_id: SceneId,
        entity_id: NetEntityId,
        target_player_id: PlayerId,
    },
    ApplyEnemyDamage {
        from_player_id: PlayerId,
        damage: EnemyDamageInfo,
    },
    RemoteEnemyHp {
        scene_id: SceneId,
        entity_id: NetEntityId,
        hp: i32,
    },
    RemoteEnemyDie {
        scene_id: SceneId,
        entity_id: NetEntityId,
    },
    RemoteBattleWave {
        scene_id: SceneId,
        battle_object_name: String,
        wave_index: i32,
        completed: bool,
    },

    /// World & Save commands.
    ApplyWorldFlag(WorldFlagValue),
    ServeHostSaveRequest {
        requester_id: PlayerId,
        mode: HostSaveSyncMode,
    },
    ApplyHostSave {
        mode: HostSaveSyncMode,
        scene_name: String,
        x: f32,
        y: f32,
        raw_save_json: Vec<u8>,
    },
    ServeTeleportRequest {
        requester_id: PlayerId,
    },
    ExecuteTeleport {
        scene_name: String,
        x: f32,
        y: f32,
    },
    /// Non-damaging sparring hit feedback (VFX/SFX/recoil, zero damage).
    RemotePlayerSparHit {
        attacker_id: PlayerId,
        target_player_id: PlayerId,
        scene_id: SceneId,
        hit_x: f32,
        hit_y: f32,
        direction: f32,
        attack_type: u8,
    },
    RemotePlayerAudio {
        player_id: PlayerId,
        scene_id: SceneId,
        clip_name: String,
        x: f32,
        y: f32,
        volume: f32,
        pitch: f32,
    },
    RemotePlayerMapPos {
        player_id: PlayerId,
        x: f32,
        y: f32,
    },
    /// Host receives a peer's stable player_key and Mod version for version check & save persistence.
    PeerIdentityUpdated {
        player_id: PlayerId,
        player_key: String,
        mod_version: String,
    },
    /// Guest receives authoritative Host room rules to apply in-memory for the active session.
    ApplyRoomRules {
        rules: RoomRules,
    },
    /// Host receives a Guest's decompressed personal save profile JSON to persist in sidecar storage.
    SaveGuestProfile {
        player_id: PlayerId,
        player_key: String,
        raw_profile_json: Vec<u8>,
    },
    /// Updates a remote teammate's procedural cloak HSV hue shift (`-1.0..1.0`).
    PeerAppearanceUpdated {
        player_id: PlayerId,
        cloak_hue_shift: f32,
    },
    /// Apply a remote contraption / breakable trigger in the current scene.
    RemoteSceneObjectTrigger {
        scene_id: SceneId,
        object_key: String,
        action: u8,
    },
}

/// Outbound Steam Networking Sockets frame drained by C# bridge to send via Steamworks.NET.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SteamOutboundFrame {
    pub peer_steam_id: u64,
    pub reliable: bool,
    pub payload: Vec<u8>,
}

/// Batch of outbound Steam frames polled once per frame when using `SteamSockets` backend.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SteamOutboundBatch {
    pub frames: Vec<SteamOutboundFrame>,
}
