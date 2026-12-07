use std::collections::HashMap;
use std::sync::Arc;
use std::time::{Duration, Instant};

use bt_protocol::{
    compress_bytes, decompress_bounded, BridgeCommand, BridgeCommandBatch, BridgeEvent,
    BridgeEventBatch, ChannelKind, LanAnnouncement, NetEntityId, PeerSummary, PlayerId, SceneId,
    SteamOutboundBatch, WireEnvelope, WirePacket, WorldFlagFilter, WorldFlagValue,
    MAX_RELIABLE_FRAME_BYTES, PROTOCOL_VERSION,
};
use tokio::runtime::{Builder, Runtime};
use tokio::sync::oneshot;
use tracing::{debug, info, warn};

use crate::error::CoreError;
use crate::interpolator::SnapshotInterpolator;
use crate::room::{RoomDispatch, RoomState};
use crate::ticket::RoomTicket;
use crate::transport::direct::{
    looks_like_direct_address, parse_direct_target_with_port, DirectTcpTransport,
    DIRECT_LAN_CONNECT_TIMEOUT, DIRECT_LAN_DEFAULT_PORT,
};
use crate::transport::iroh::{IrohConfig, IrohTransport};
use crate::transport::lan::{LanBroadcaster, LanScanner};
use crate::transport::steam::{SteamBridgeTransport, SteamTransportBridge};
use crate::transport::{
    BatchingTransport, ConnectionPathKind, PeerHandle, Transport, TransportBackendKind,
    TransportEvent,
};

const PING_INTERVAL_MS: u64 = 2_000;
const HELLO_RETRY_INTERVAL_MS: u64 = 1_000;
const HANDSHAKE_TIMEOUT_MS: u64 = 12_000;
const LAN_SCAN_EMIT_INTERVAL_MS: u64 = 1_500;
const RECONNECT_BASE_DELAY_MS: u64 = 1_000;
const RECONNECT_MAX_DELAY_MS: u64 = 15_000;

/// Coarse lifecycle state exposed to the C# UI.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum ConnectionState {
    Idle = 0,
    Hosting = 1,
    Connecting = 2,
    Connected = 3,
}

/// Engine-level runtime configuration.
#[derive(Debug, Clone)]
pub struct EngineConfig {
    pub backend: TransportBackendKind,
    pub use_relay: bool,
    pub enable_lan_discovery: bool,
    pub auto_reconnect: bool,
    pub peer_timeout_ms: u64,
    /// Base interpolation delay (floor). Must cover one send interval on a clean link.
    pub interpolation_delay_ms: u32,
    /// Let the interpolation delay float up to `interpolation_delay_max_ms` with measured jitter
    /// (p90 packet lateness). Rise is immediate, decay is slow (20 ms/s).
    pub adaptive_interpolation: bool,
    pub interpolation_delay_max_ms: u32,
    /// Longest extrapolation past the newest snapshot before the avatar freezes.
    pub max_extrapolation_ms: u32,
    /// Distance in world units between consecutive snapshots treated as a teleport (snap, no blend).
    pub teleport_distance: f32,
    pub max_players: u8,
    pub direct_lan_port: u16,
    pub lan_discovery_port: u16,
}

impl Default for EngineConfig {
    fn default() -> Self {
        Self {
            backend: TransportBackendKind::IrohP2p,
            use_relay: true,
            enable_lan_discovery: true,
            auto_reconnect: true,
            peer_timeout_ms: 15_000,
            interpolation_delay_ms: 60,
            adaptive_interpolation: true,
            interpolation_delay_max_ms: 250,
            max_extrapolation_ms: 120,
            teleport_distance: 16.0,
            max_players: 4,
            direct_lan_port: DIRECT_LAN_DEFAULT_PORT,
            lan_discovery_port: bt_protocol::LAN_DISCOVERY_PORT,
        }
    }
}

/// Remote-stream health aggregated across all interpolators, for the `[PERF]` log line and HUD.
///
/// `jitter_ms`/`delay_ms` are instantaneous worst-case values across streams; the counters are
/// cumulative since connect so the C# side can difference them per reporting window.
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct LinkStats {
    /// Worst p90 packet lateness over the last ~2 s, in milliseconds.
    pub jitter_ms: u32,
    /// Largest effective interpolation delay currently in use, in milliseconds.
    pub delay_ms: u32,
    pub extrapolated_ms: u64,
    pub resyncs: u32,
    pub stale_dropped: u32,
    /// Direct LAN: whether UDP datagrams are confirmed in use (`false` = motion rides TCP).
    /// `None` for backends without a datagram/stream distinction.
    pub datagram: Option<bool>,
    /// Small unreliable packets coalesced into batch datagrams / datagrams emitted.
    pub coalesced_packets: u64,
    pub datagrams_sent: u64,
}

/// Lightweight status snapshot for immediate UI polling.
#[derive(Debug, Clone)]
pub struct EngineStatus {
    pub state: ConnectionState,
    pub path_kind: ConnectionPathKind,
    pub local_player_id: PlayerId,
    pub host_player_id: PlayerId,
    pub peer_count: u8,
    pub rtt_ms: u32,
    pub link: LinkStats,
    pub ticket: String,
}

#[derive(Debug, Clone)]
struct JoinTarget {
    ticket: Option<RoomTicket>,
    direct_addr: Option<String>,
    effective_pin: String,
    player_name: String,
    last_scene_name: String,
}

enum SessionRole {
    Idle,
    Host {
        room: RoomState,
        transport: Box<dyn Transport>,
        handle_to_player: HashMap<PeerHandle, PlayerId>,
        player_to_handle: HashMap<PlayerId, PeerHandle>,
        peer_last_seen_ms: HashMap<PeerHandle, u64>,
        ticket_str: String,
        broadcaster: Option<LanBroadcaster>,
    },
    Connecting {
        join_target: JoinTarget,
        inflight: oneshot::Receiver<Result<Box<dyn Transport>, CoreError>>,
    },
    Client {
        transport: Box<dyn Transport>,
        join_target: JoinTarget,
        local_player_id: PlayerId,
        host_player_id: PlayerId,
        welcomed: bool,
        peers: HashMap<PlayerId, PeerSummary>,
        scene_owners: HashMap<SceneId, PlayerId>,
        local_scene_id: SceneId,
        handshake_started_ms: Option<u64>,
        last_hello_ms: Option<u64>,
        last_ping_ms: u64,
        ping_seq: u32,
        rtt_ms: u32,
    },
    Reconnecting {
        join_target: JoinTarget,
        attempt: u32,
        next_retry_ms: u64,
        inflight: Option<oneshot::Receiver<Result<Box<dyn Transport>, CoreError>>>,
    },
}

/// Top-level Rust engine owned by `bt-ffi` (one instance per game process).
///
/// Owns its internal multi-threaded Tokio runtime, active transport, Host `RoomState`
/// (when hosting), per-entity `SnapshotInterpolator`s, and outbound command queue.
pub struct CoopEngine {
    rt: Runtime,
    config: EngineConfig,
    start_instant: Instant,
    role: SessionRole,
    steam_bridge: Option<Arc<SteamTransportBridge>>,
    lan_scanner: Option<LanScanner>,
    last_lan_emit_ms: u64,
    pending_commands: Vec<BridgeCommand>,
    player_interps: HashMap<PlayerId, (SceneId, SnapshotInterpolator)>,
    enemy_interps: HashMap<(SceneId, NetEntityId), SnapshotInterpolator>,
    scratch_transport_events: Vec<TransportEvent>,
    /// Sequence numbers assigned to locally generated `PlayerAnim` packets.
    local_anim_seq: u32,
    /// Highest `PlayerAnim` sequence applied per sender (unreliable repeats are de-duplicated here).
    anim_seq_seen: HashMap<PlayerId, u32>,
}

impl CoopEngine {
    pub fn new(config: EngineConfig) -> Result<Self, CoreError> {
        let rt = Builder::new_multi_thread()
            .worker_threads(2)
            .thread_name("bt-net")
            .enable_all()
            .build()?;

        let lan_scanner = if config.enable_lan_discovery
            && config.backend != TransportBackendKind::SteamSockets
        {
            Some(LanScanner::start(rt.handle(), config.lan_discovery_port))
        } else {
            None
        };

        Ok(Self {
            rt,
            config,
            start_instant: Instant::now(),
            role: SessionRole::Idle,
            steam_bridge: None,
            lan_scanner,
            last_lan_emit_ms: 0,
            pending_commands: Vec::with_capacity(64),
            player_interps: HashMap::new(),
            enemy_interps: HashMap::new(),
            scratch_transport_events: Vec::with_capacity(64),
            local_anim_seq: 0,
            anim_seq_seen: HashMap::new(),
        })
    }

    /// Start hosting a new room using the configured P2P backend.
    /// Returns the shareable `BT1-...` room ticket string.
    pub fn host_room(
        &mut self,
        room_name: String,
        room_pin: String,
        host_name: String,
    ) -> Result<String, CoreError> {
        self.disconnect("starting new host session");

        match self.config.backend {
            TransportBackendKind::IrohP2p => {
                let iroh_cfg = IrohConfig {
                    use_relay: self.config.use_relay,
                    ..IrohConfig::default()
                };
                let rt_handle = self.rt.handle().clone();
                let (transport, ticket) = self.rt.block_on(IrohTransport::host(
                    rt_handle,
                    room_name.clone(),
                    room_pin.clone(),
                    iroh_cfg,
                ))?;
                let ticket_str = ticket.encode()?;
                let room = RoomState::new(
                    room_name.clone(),
                    room_pin.clone(),
                    host_name.clone(),
                    self.config.max_players,
                );

                let broadcaster = if self.config.enable_lan_discovery {
                    Some(LanBroadcaster::start(
                        self.rt.handle(),
                        LanAnnouncement {
                            protocol_version: PROTOCOL_VERSION,
                            room_name,
                            host_name,
                            player_count: 1,
                            max_players: self.config.max_players,
                            has_pin: !room_pin.is_empty(),
                            ticket: ticket_str.clone(),
                        },
                        self.config.lan_discovery_port,
                    ))
                } else {
                    None
                };

                info!(ticket = %ticket_str, "hosting P2P room");
                self.pending_commands.push(BridgeCommand::RoomHosted {
                    local_player_id: PlayerId::HOST,
                    ticket: ticket_str.clone(),
                    room_pin,
                });

                self.role = SessionRole::Host {
                    room,
                    transport: Box::new(BatchingTransport::new(Box::new(transport))),
                    handle_to_player: HashMap::new(),
                    player_to_handle: HashMap::new(),
                    peer_last_seen_ms: HashMap::new(),
                    ticket_str: ticket_str.clone(),
                    broadcaster,
                };

                Ok(ticket_str)
            }
            TransportBackendKind::SteamSockets => {
                let bridge = SteamTransportBridge::new(None);
                let transport = SteamBridgeTransport::new(Arc::clone(&bridge));
                let room = RoomState::new(
                    room_name,
                    room_pin.clone(),
                    host_name,
                    self.config.max_players,
                );
                let ticket_str = "STEAM-HOST".to_string();

                self.steam_bridge = Some(bridge);
                self.pending_commands.push(BridgeCommand::RoomHosted {
                    local_player_id: PlayerId::HOST,
                    ticket: ticket_str.clone(),
                    room_pin,
                });

                self.role = SessionRole::Host {
                    room,
                    transport: Box::new(BatchingTransport::new(Box::new(transport))),
                    handle_to_player: HashMap::new(),
                    player_to_handle: HashMap::new(),
                    peer_last_seen_ms: HashMap::new(),
                    ticket_str: ticket_str.clone(),
                    broadcaster: None,
                };

                Ok(ticket_str)
            }
            TransportBackendKind::DirectLan => {
                let rt_handle = self.rt.handle().clone();
                let direct_port = if self.config.direct_lan_port == 0 {
                    DIRECT_LAN_DEFAULT_PORT
                } else {
                    self.config.direct_lan_port
                };
                let (transport, display_addr) = self
                    .rt
                    .block_on(DirectTcpTransport::host(rt_handle, direct_port))?;
                let room = RoomState::new(
                    room_name.clone(),
                    room_pin.clone(),
                    host_name.clone(),
                    self.config.max_players,
                );

                let broadcaster = if self.config.enable_lan_discovery {
                    Some(LanBroadcaster::start(
                        self.rt.handle(),
                        LanAnnouncement {
                            protocol_version: PROTOCOL_VERSION,
                            room_name,
                            host_name,
                            player_count: 1,
                            max_players: self.config.max_players,
                            has_pin: !room_pin.is_empty(),
                            ticket: format!("LAN:{display_addr}"),
                        },
                        self.config.lan_discovery_port,
                    ))
                } else {
                    None
                };

                info!(addr = %display_addr, "hosting Direct LAN TCP room");
                self.pending_commands.push(BridgeCommand::RoomHosted {
                    local_player_id: PlayerId::HOST,
                    ticket: display_addr.clone(),
                    room_pin,
                });

                self.role = SessionRole::Host {
                    room,
                    transport: Box::new(BatchingTransport::new(Box::new(transport))),
                    handle_to_player: HashMap::new(),
                    player_to_handle: HashMap::new(),
                    peer_last_seen_ms: HashMap::new(),
                    ticket_str: display_addr.clone(),
                    broadcaster,
                };

                Ok(display_addr)
            }
        }
    }

    /// Join an existing room via a `BT1-...` room ticket (Iroh), `STEAM:<steam_id_u64>` (Steam),
    /// or direct LAN `IP[:Port]` (`DirectLan` or auto-detected IP string).
    pub fn join_room(
        &mut self,
        ticket_str: &str,
        room_pin_override: Option<String>,
        player_name: String,
    ) -> Result<(), CoreError> {
        self.disconnect("joining new room");

        if self.config.backend == TransportBackendKind::DirectLan
            || (self.config.backend == TransportBackendKind::IrohP2p
                && looks_like_direct_address(ticket_str))
        {
            let default_port = if self.config.direct_lan_port == 0 {
                DIRECT_LAN_DEFAULT_PORT
            } else {
                self.config.direct_lan_port
            };
            let normalized_addr = parse_direct_target_with_port(ticket_str, default_port)?;
            let effective_pin = room_pin_override.unwrap_or_default();
            let join_target = JoinTarget {
                ticket: None,
                direct_addr: Some(normalized_addr.clone()),
                effective_pin,
                player_name,
                last_scene_name: String::new(),
            };

            let (tx, rx) = oneshot::channel();
            self.rt.spawn(async move {
                let res = DirectTcpTransport::connect(
                    &normalized_addr,
                    default_port,
                    DIRECT_LAN_CONNECT_TIMEOUT,
                )
                .await
                .map(|t| Box::new(BatchingTransport::new(Box::new(t))) as Box<dyn Transport>);
                if let Err(Ok(transport)) = tx.send(res) {
                    transport.shutdown();
                }
            });

            self.role = SessionRole::Connecting {
                join_target,
                inflight: rx,
            };
            return Ok(());
        }

        match self.config.backend {
            TransportBackendKind::IrohP2p => {
                let ticket = RoomTicket::decode(ticket_str)?;
                let effective_pin = room_pin_override
                    .filter(|p| !p.is_empty())
                    .unwrap_or_else(|| ticket.room_pin.clone());

                let iroh_cfg = IrohConfig {
                    use_relay: self.config.use_relay,
                    ..IrohConfig::default()
                };
                let join_target = JoinTarget {
                    ticket: Some(ticket.clone()),
                    direct_addr: None,
                    effective_pin,
                    player_name,
                    last_scene_name: String::new(),
                };

                // Run Iroh QUIC dial asynchronously on the Tokio runtime so Unity's main thread never blocks!
                let (tx, rx) = oneshot::channel();
                let rt_handle = self.rt.handle().clone();
                self.rt.spawn(async move {
                    let res = IrohTransport::connect(rt_handle, &ticket, iroh_cfg)
                        .await
                        .map(|t| Box::new(BatchingTransport::new(Box::new(t))) as Box<dyn Transport>);
                    if let Err(Ok(transport)) = tx.send(res) {
                        transport.shutdown();
                    }
                });

                self.role = SessionRole::Connecting {
                    join_target,
                    inflight: rx,
                };
                Ok(())
            }
            TransportBackendKind::DirectLan => unreachable!("handled above"),
            TransportBackendKind::SteamSockets => {
                let raw = ticket_str
                    .trim()
                    .strip_prefix("STEAM:")
                    .or_else(|| ticket_str.trim().strip_prefix("steam:"))
                    .unwrap_or(ticket_str.trim());
                let host_steam_id: u64 = raw.parse().map_err(|_| {
                    CoreError::InvalidTicket(format!(
                        "expected STEAM:<steam_id64> for SteamSockets backend, got '{ticket_str}'"
                    ))
                })?;

                let effective_pin = room_pin_override.unwrap_or_default();
                let bridge = SteamTransportBridge::new(Some(host_steam_id));
                let transport = SteamBridgeTransport::new(Arc::clone(&bridge));

                let hello = WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::Hello {
                        protocol_version: PROTOCOL_VERSION,
                        room_pin: effective_pin.clone(),
                        player_name: player_name.clone(),
                    },
                };
                transport.send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &hello)?;

                self.steam_bridge = Some(bridge);
                self.role = SessionRole::Client {
                    transport: Box::new(BatchingTransport::new(Box::new(transport))),
                    join_target: JoinTarget {
                        ticket: None,
                        direct_addr: None,
                        effective_pin,
                        player_name,
                        last_scene_name: String::new(),
                    },
                    local_player_id: PlayerId::NONE,
                    host_player_id: PlayerId::HOST,
                    welcomed: false,
                    peers: HashMap::new(),
                    scene_owners: HashMap::new(),
                    local_scene_id: SceneId::NONE,
                    handshake_started_ms: None,
                    last_hello_ms: None,
                    last_ping_ms: 0,
                    ping_seq: 0,
                    rtt_ms: 0,
                };
                Ok(())
            }
        }
    }

    pub fn steam_on_peer_connected(&self, peer_steam_id: u64) {
        if let Some(bridge) = &self.steam_bridge {
            bridge.push_peer_connected(peer_steam_id);
        }
    }

    pub fn steam_on_peer_disconnected(&self, peer_steam_id: u64, reason: String) {
        if let Some(bridge) = &self.steam_bridge {
            bridge.push_peer_disconnected(peer_steam_id, reason);
        }
    }

    pub fn steam_on_packet(
        &self,
        peer_steam_id: u64,
        reliable: bool,
        payload: &[u8],
    ) -> Result<(), CoreError> {
        if let Some(bridge) = &self.steam_bridge {
            bridge.push_raw_packet(peer_steam_id, reliable, payload)?;
        }
        Ok(())
    }

    pub fn steam_poll_outbound(&self) -> SteamOutboundBatch {
        self.steam_bridge
            .as_ref()
            .map(|b| b.drain_outbound())
            .unwrap_or_default()
    }

    /// Disconnect the active Host or Client session without shutting down the engine.
    pub fn disconnect(&mut self, reason: &str) {
        let old = std::mem::replace(&mut self.role, SessionRole::Idle);
        match old {
            SessionRole::Idle => {}
            SessionRole::Host {
                transport,
                broadcaster,
                ..
            } => {
                if let Some(b) = broadcaster {
                    b.stop();
                }
                transport.shutdown();
                self.pending_commands.push(BridgeCommand::Disconnected {
                    reason: reason.to_string(),
                });
            }
            SessionRole::Client { transport, .. } => {
                transport.shutdown();
                self.pending_commands.push(BridgeCommand::Disconnected {
                    reason: reason.to_string(),
                });
            }
            SessionRole::Connecting { .. } | SessionRole::Reconnecting { .. } => {
                self.pending_commands.push(BridgeCommand::Disconnected {
                    reason: reason.to_string(),
                });
            }
        }
        self.steam_bridge = None;
        self.player_interps.clear();
        self.enemy_interps.clear();
        self.anim_seq_seen.clear();
    }

    /// Push a batch of local game events from C# into the engine.
    pub fn push_events(&mut self, batch: BridgeEventBatch) {
        let tick_ms = self.monotonic_ms();
        for ev in batch.events {
            self.handle_local_event(ev, tick_ms);
        }
    }

    /// Advance network I/O, room coordination, and motion interpolators, returning
    /// all commands for C# to apply on this frame.
    pub fn tick(&mut self, now_ms: u64) -> BridgeCommandBatch {
        let now_sec = (now_ms as f64) * 0.001;

        // 1. Drain transport events
        self.scratch_transport_events.clear();
        match &self.role {
            SessionRole::Idle
            | SessionRole::Connecting { .. }
            | SessionRole::Reconnecting { .. } => {}
            SessionRole::Host { transport, .. } | SessionRole::Client { transport, .. } => {
                transport.poll_events(&mut self.scratch_transport_events);
            }
        }
        let events = std::mem::take(&mut self.scratch_transport_events);
        for ev in events {
            self.handle_transport_event(ev, now_ms, now_sec);
        }

        // 1b. Host peer heartbeat timeout eviction
        self.evict_timed_out_peers(now_ms, now_sec);

        // 1c. Client non-blocking initial connect & auto-reconnect state machines
        self.tick_connecting(now_ms);
        self.tick_reconnect(now_ms);

        // 1d. Emit everything queued for this frame (coalesced motion/VFX/anim datagrams)
        if let SessionRole::Host { transport, .. } | SessionRole::Client { transport, .. } =
            &self.role
        {
            transport.flush();
        }

        // 2. Client periodic Hello retry (while SDR/P2P circuit is warming up), handshake timeout & RTT ping
        let mut handshake_timed_out = false;
        if let SessionRole::Client {
            transport,
            join_target,
            local_player_id,
            welcomed,
            handshake_started_ms,
            last_hello_ms,
            last_ping_ms,
            ping_seq,
            ..
        } = &mut self.role
        {
            if !*welcomed {
                let started = *handshake_started_ms.get_or_insert(now_ms);
                if now_ms.saturating_sub(started) >= HANDSHAKE_TIMEOUT_MS {
                    handshake_timed_out = true;
                } else {
                    match *last_hello_ms {
                        None => *last_hello_ms = Some(now_ms),
                        Some(prev) if now_ms.saturating_sub(prev) >= HELLO_RETRY_INTERVAL_MS => {
                            *last_hello_ms = Some(now_ms);
                            let hello = WireEnvelope {
                                sender: PlayerId::NONE,
                                packet: WirePacket::Hello {
                                    protocol_version: PROTOCOL_VERSION,
                                    room_pin: join_target.effective_pin.clone(),
                                    player_name: join_target.player_name.clone(),
                                },
                            };
                            let _ = transport.send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &hello);
                        }
                        _ => {}
                    }
                }
            } else if now_ms.saturating_sub(*last_ping_ms) >= PING_INTERVAL_MS {
                *last_ping_ms = now_ms;
                *ping_seq = ping_seq.wrapping_add(1);
                let env = WireEnvelope {
                    sender: *local_player_id,
                    packet: WirePacket::Ping {
                        seq: *ping_seq,
                        client_time_ms: now_ms,
                    },
                };
                let _ = transport.send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &env);
            }
        }
        if handshake_timed_out {
            self.pending_commands.push(BridgeCommand::ErrorNotice {
                message: "连接房主握手超时，请重试".into(),
            });
            self.disconnect("handshake timed out");
        }

        // 3. Sample all remote player & enemy interpolators
        for (&player_id, (scene_id, interp)) in &mut self.player_interps {
            if let Some(pose) = interp.sample(now_sec) {
                self.pending_commands.push(BridgeCommand::RemotePlayerPose {
                    player_id,
                    scene_id: *scene_id,
                    pose,
                });
            }
        }
        for (&(scene_id, entity_id), interp) in &mut self.enemy_interps {
            if let Some(pose) = interp.sample(now_sec) {
                self.pending_commands.push(BridgeCommand::RemoteEnemyPose {
                    scene_id,
                    entity_id,
                    pose,
                });
            }
        }

        // 4. Periodically emit discovered LAN rooms when idle
        if matches!(self.role, SessionRole::Idle) {
            if let Some(scanner) = &self.lan_scanner {
                if now_ms.saturating_sub(self.last_lan_emit_ms) >= LAN_SCAN_EMIT_INTERVAL_MS {
                    self.last_lan_emit_ms = now_ms;
                    let rooms = scanner.active_rooms();
                    if !rooms.is_empty() {
                        self.pending_commands
                            .push(BridgeCommand::LanRoomsUpdated { rooms });
                    }
                }
            }
        }

        BridgeCommandBatch {
            commands: std::mem::take(&mut self.pending_commands),
        }
    }

    pub fn status(&self) -> EngineStatus {
        match &self.role {
            SessionRole::Idle => EngineStatus {
                state: ConnectionState::Idle,
                path_kind: ConnectionPathKind::Unknown,
                local_player_id: PlayerId::NONE,
                host_player_id: PlayerId::NONE,
                peer_count: 0,
                rtt_ms: 0,
                link: LinkStats::default(),
                ticket: String::new(),
            },
            SessionRole::Host {
                room,
                transport,
                player_to_handle,
                ticket_str,
                ..
            } => {
                // Summarize path kind across connected peers
                let mut has_direct = false;
                let mut has_relay = false;
                let mut max_rtt_ms: u32 = 0;
                let mut datagram: Option<bool> = None;
                for &handle in player_to_handle.values() {
                    if let Some(rtt) = transport.peer_rtt_ms(handle) {
                        max_rtt_ms = max_rtt_ms.max(rtt);
                    }
                    datagram = match (datagram, transport.peer_datagram_confirmed(handle)) {
                        (Some(a), Some(b)) => Some(a && b),
                        (None, b) => b,
                        (a, None) => a,
                    };
                    match transport.peer_path_kind(handle) {
                        ConnectionPathKind::Direct => has_direct = true,
                        ConnectionPathKind::Relay => has_relay = true,
                        ConnectionPathKind::Mixed => {
                            has_direct = true;
                            has_relay = true;
                        }
                        ConnectionPathKind::Unknown => {}
                    }
                }
                let path_kind = match (has_direct, has_relay) {
                    (true, true) => ConnectionPathKind::Mixed,
                    (true, false) => ConnectionPathKind::Direct,
                    (false, true) => ConnectionPathKind::Relay,
                    (false, false) => ConnectionPathKind::Unknown,
                };
                EngineStatus {
                    state: ConnectionState::Hosting,
                    path_kind,
                    local_player_id: PlayerId::HOST,
                    host_player_id: PlayerId::HOST,
                    peer_count: room.player_count().min(u8::MAX as usize) as u8,
                    rtt_ms: max_rtt_ms,
                    link: self.link_stats(datagram, transport.batching_stats()),
                    ticket: ticket_str.clone(),
                }
            }
            SessionRole::Client {
                transport,
                local_player_id,
                host_player_id,
                welcomed,
                peers,
                rtt_ms,
                ..
            } => {
                let path_kind = transport.peer_path_kind(PeerHandle::HOST_LINK);
                let effective_rtt = transport
                    .peer_rtt_ms(PeerHandle::HOST_LINK)
                    .unwrap_or(*rtt_ms);
                let link = self.link_stats(
                    transport.peer_datagram_confirmed(PeerHandle::HOST_LINK),
                    transport.batching_stats(),
                );
                EngineStatus {
                    state: if *welcomed {
                        ConnectionState::Connected
                    } else {
                        ConnectionState::Connecting
                    },
                    path_kind,
                    local_player_id: *local_player_id,
                    host_player_id: *host_player_id,
                    peer_count: peers.len().min(u8::MAX as usize) as u8,
                    rtt_ms: effective_rtt,
                    link,
                    ticket: String::new(),
                }
            }
            SessionRole::Connecting { .. } | SessionRole::Reconnecting { .. } => EngineStatus {
                state: ConnectionState::Connecting,
                path_kind: ConnectionPathKind::Unknown,
                local_player_id: PlayerId::NONE,
                host_player_id: PlayerId::HOST,
                peer_count: 0,
                rtt_ms: 0,
                link: LinkStats::default(),
                ticket: String::new(),
            },
        }
    }

    /// Cleanly shut down all sessions, LAN tasks, and background runtime threads.
    pub fn shutdown(mut self) {
        self.disconnect("engine shutdown");
        if let Some(scanner) = self.lan_scanner.take() {
            scanner.stop();
        }
        self.rt.shutdown_timeout(Duration::from_millis(500));
    }

    fn monotonic_ms(&self) -> u64 {
        self.start_instant.elapsed().as_millis() as u64
    }

    /// Builds an interpolator from config. The base delay is a *floor*: with
    /// `adaptive_interpolation` it floats up to `interpolation_delay_max_ms` with measured
    /// jitter, so no backend-specific clamp is needed any more (Direct LAN on a jittery Wi-Fi
    /// link needs just as much headroom as the internet).
    fn make_interpolator(&self) -> SnapshotInterpolator {
        let cfg = &self.config;
        let min_delay = f64::from(cfg.interpolation_delay_ms) * 0.001;
        let interp = SnapshotInterpolator::new(
            min_delay,
            f64::from(cfg.max_extrapolation_ms.max(20)) * 0.001,
            cfg.teleport_distance.max(1.0) * cfg.teleport_distance.max(1.0),
        );
        if cfg.adaptive_interpolation {
            let max_delay = f64::from(cfg.interpolation_delay_max_ms.max(cfg.interpolation_delay_ms)) * 0.001;
            interp.with_adaptive_delay(min_delay, max_delay)
        } else {
            interp
        }
    }

    /// Aggregates interpolator and batching-layer diagnostics for `status()`.
    fn link_stats(&self, datagram: Option<bool>, batching: (u64, u64)) -> LinkStats {
        let mut stats = LinkStats {
            datagram,
            coalesced_packets: batching.0,
            datagrams_sent: batching.1,
            ..LinkStats::default()
        };
        let mut absorb = |s: crate::interpolator::InterpStats| {
            stats.jitter_ms = stats.jitter_ms.max(s.jitter_ms as u32);
            stats.delay_ms = stats.delay_ms.max(s.delay_ms as u32);
            stats.extrapolated_ms += (s.extrapolated_sec * 1000.0) as u64;
            stats.resyncs += s.resyncs;
            stats.stale_dropped += s.stale_dropped;
        };
        for (_, (_, interp)) in &self.player_interps {
            absorb(interp.stats());
        }
        for interp in self.enemy_interps.values() {
            absorb(interp.stats());
        }
        stats
    }

    fn handle_local_event(&mut self, event: BridgeEvent, now_ms: u64) {
        // Filter personal PlayerData flags centrally in Rust
        if let BridgeEvent::LocalWorldFlag(ref flag) = event {
            let allowed = match flag {
                WorldFlagValue::PlayerDataBool { field_name, .. } => {
                    WorldFlagFilter::should_sync_pd_bool(field_name)
                }
                WorldFlagValue::PlayerDataInt { field_name, .. } => {
                    WorldFlagFilter::should_sync_pd_int(field_name)
                }
                WorldFlagValue::PersistentBool { .. } | WorldFlagValue::PersistentInt { .. } => {
                    true
                }
            };
            if !allowed {
                return;
            }
        }

        let host_id = match &mut self.role {
            SessionRole::Host { .. } => PlayerId::HOST,
            SessionRole::Client { host_player_id, .. } => *host_player_id,
            SessionRole::Connecting { join_target, .. }
            | SessionRole::Reconnecting { join_target, .. } => {
                if let BridgeEvent::LocalSceneChanged { scene_name } = event {
                    if !scene_name.starts_with("@pause:") {
                        join_target.last_scene_name = scene_name;
                    }
                }
                return;
            }
            SessionRole::Idle => return,
        };

        let Some(mut packet) = bridge_event_to_packet(event, host_id) else {
            return;
        };
        if let WirePacket::PlayerAnim { seq, .. } = &mut packet {
            // Anim state rides the unreliable channel and is repeated for ~250 ms; the receiver
            // de-duplicates on this sequence number.
            *seq = self.local_anim_seq;
            self.local_anim_seq = self.local_anim_seq.wrapping_add(1);
        }

        match &mut self.role {
            SessionRole::Idle
            | SessionRole::Connecting { .. }
            | SessionRole::Reconnecting { .. } => {}
            SessionRole::Host {
                room,
                transport,
                player_to_handle,
                ..
            } => {
                if let WirePacket::SceneChange { scene_name, .. } = &packet {
                    if !scene_name.starts_with("@pause:") {
                        self.enemy_interps.clear();
                    }
                }
                let dispatches = room.route_packet(PlayerId::HOST, packet, now_ms);
                let local_deliveries = execute_host_dispatches(
                    dispatches,
                    transport.as_ref(),
                    player_to_handle,
                );
                for env in local_deliveries {
                    self.apply_inbound_envelope(env, now_ms, (now_ms as f64) * 0.001);
                }
            }
            SessionRole::Client {
                transport,
                join_target,
                local_player_id,
                welcomed,
                local_scene_id,
                ..
            } => {
                if let WirePacket::SceneChange {
                    scene_name,
                    scene_id,
                } = &packet
                {
                    if !scene_name.starts_with("@pause:") {
                        join_target.last_scene_name = scene_name.clone();
                        *local_scene_id = *scene_id;
                        self.enemy_interps.clear();
                    }
                }
                if !*welcomed {
                    return;
                }
                let channel = packet.channel();
                let env = WireEnvelope {
                    sender: *local_player_id,
                    packet,
                };
                let _ = transport.send_to(PeerHandle::HOST_LINK, channel, &env);
            }
        }
    }

    fn handle_transport_event(&mut self, event: TransportEvent, now_ms: u64, now_sec: f64) {
        match &mut self.role {
            SessionRole::Idle
            | SessionRole::Connecting { .. }
            | SessionRole::Reconnecting { .. } => {}
            SessionRole::Host { .. } => self.handle_host_transport_event(event, now_ms, now_sec),
            SessionRole::Client { .. } => {
                self.handle_client_transport_event(event, now_ms, now_sec)
            }
        }
    }

    fn evict_timed_out_peers(&mut self, now_ms: u64, now_sec: f64) {
        let timeout_ms = self.config.peer_timeout_ms;
        if timeout_ms == 0 {
            return;
        }
        let timed_out: Vec<PeerHandle> = match &self.role {
            SessionRole::Host {
                peer_last_seen_ms, ..
            } => peer_last_seen_ms
                .iter()
                .filter(|(_, &last)| now_ms.saturating_sub(last) >= timeout_ms)
                .map(|(&h, _)| h)
                .collect(),
            _ => return,
        };

        for handle in timed_out {
            if let SessionRole::Host { transport, .. } = &self.role {
                transport.disconnect_peer(handle, "heartbeat timeout");
            }
            self.handle_host_transport_event(
                TransportEvent::PeerDisconnected {
                    handle,
                    reason: "heartbeat timeout".into(),
                },
                now_ms,
                now_sec,
            );
        }
    }

    fn tick_connecting(&mut self, now_ms: u64) {
        let mut outcome: Option<(Result<Box<dyn Transport>, CoreError>, JoinTarget)> = None;
        if let SessionRole::Connecting {
            join_target,
            inflight,
        } = &mut self.role
        {
            match inflight.try_recv() {
                Ok(res) => outcome = Some((res, join_target.clone())),
                Err(oneshot::error::TryRecvError::Empty) => {}
                Err(oneshot::error::TryRecvError::Closed) => {
                    outcome = Some((
                        Err(CoreError::Transport("连接任务意外中止".into())),
                        join_target.clone(),
                    ));
                }
            }
        }

        let Some((res, join_target)) = outcome else {
            return;
        };

        match res {
            Ok(transport) => {
                let hello = WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::Hello {
                        protocol_version: PROTOCOL_VERSION,
                        room_pin: join_target.effective_pin.clone(),
                        player_name: join_target.player_name.clone(),
                    },
                };
                if let Err(e) = transport.send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &hello)
                {
                    transport.shutdown();
                    let msg = format!("发送握手失败: {e}");
                    self.role = SessionRole::Idle;
                    self.pending_commands.push(BridgeCommand::ErrorNotice {
                        message: msg.clone(),
                    });
                    self.pending_commands
                        .push(BridgeCommand::Disconnected { reason: msg });
                    return;
                }

                let local_scene_id = SceneId::from_name(&join_target.last_scene_name);
                info!("connected to host; awaiting Welcome");
                self.role = SessionRole::Client {
                    transport,
                    join_target,
                    local_player_id: PlayerId::NONE,
                    host_player_id: PlayerId::HOST,
                    welcomed: false,
                    peers: HashMap::new(),
                    scene_owners: HashMap::new(),
                    local_scene_id,
                    handshake_started_ms: Some(now_ms),
                    last_hello_ms: Some(now_ms),
                    last_ping_ms: now_ms,
                    ping_seq: 0,
                    rtt_ms: 0,
                };
            }
            Err(e) => {
                let msg = format!("连接失败: {e}");
                warn!(%msg, "initial connect failed");
                self.role = SessionRole::Idle;
                self.pending_commands.push(BridgeCommand::ErrorNotice {
                    message: msg.clone(),
                });
                self.pending_commands
                    .push(BridgeCommand::Disconnected { reason: msg });
            }
        }
    }

    fn tick_reconnect(&mut self, now_ms: u64) {
        let mut connected_result: Option<(Box<dyn Transport>, JoinTarget)> = None;
        let mut failed_reason: Option<String> = None;

        if let SessionRole::Reconnecting {
            join_target,
            attempt,
            next_retry_ms,
            inflight,
        } = &mut self.role
        {
            if let Some(rx) = inflight.as_mut() {
                match rx.try_recv() {
                    Ok(Ok(transport)) => {
                        *inflight = None;
                        connected_result = Some((transport, join_target.clone()));
                    }
                    Ok(Err(e)) => {
                        *inflight = None;
                        *attempt = attempt.saturating_add(1);
                        let backoff = (RECONNECT_BASE_DELAY_MS
                            .saturating_mul(1u64 << (*attempt).min(4)))
                        .min(RECONNECT_MAX_DELAY_MS);
                        *next_retry_ms = now_ms.saturating_add(backoff);
                        failed_reason = Some(e.to_string());
                    }
                    Err(oneshot::error::TryRecvError::Empty) => {}
                    Err(oneshot::error::TryRecvError::Closed) => {
                        *inflight = None;
                        *attempt = attempt.saturating_add(1);
                        *next_retry_ms = now_ms.saturating_add(RECONNECT_BASE_DELAY_MS);
                    }
                }
            } else if now_ms >= *next_retry_ms {
                if let Some(addr) = join_target.direct_addr.clone() {
                    let (tx, rx) = oneshot::channel();
                    let default_port = self.config.direct_lan_port;
                    self.rt.spawn(async move {
                        let res = DirectTcpTransport::connect(
                            &addr,
                            default_port,
                            DIRECT_LAN_CONNECT_TIMEOUT,
                        )
                        .await
                        .map(|t| Box::new(BatchingTransport::new(Box::new(t))) as Box<dyn Transport>);
                        if let Err(Ok(transport)) = tx.send(res) {
                            transport.shutdown();
                        }
                    });
                    *inflight = Some(rx);
                } else if let Some(ticket) = join_target.ticket.clone() {
                    let (tx, rx) = oneshot::channel();
                    let rt_handle = self.rt.handle().clone();
                    let iroh_cfg = IrohConfig {
                        use_relay: self.config.use_relay,
                        ..IrohConfig::default()
                    };
                    self.rt.spawn(async move {
                        let res = IrohTransport::connect(rt_handle, &ticket, iroh_cfg)
                            .await
                            .map(|t| Box::new(BatchingTransport::new(Box::new(t))) as Box<dyn Transport>);
                        if let Err(Ok(transport)) = tx.send(res) {
                            transport.shutdown();
                        }
                    });
                    *inflight = Some(rx);
                }
            }
        }

        if let Some(err) = failed_reason {
            debug!(%err, "auto-reconnect attempt failed; will retry");
        }

        if let Some((transport, join_target)) = connected_result {
            let hello = WireEnvelope {
                sender: PlayerId::NONE,
                packet: WirePacket::Hello {
                    protocol_version: PROTOCOL_VERSION,
                    room_pin: join_target.effective_pin.clone(),
                    player_name: join_target.player_name.clone(),
                },
            };
            if transport
                .send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &hello)
                .is_ok()
            {
                let local_scene_id = SceneId::from_name(&join_target.last_scene_name);
                info!("reconnected to host; awaiting Welcome");
                self.role = SessionRole::Client {
                    transport,
                    join_target,
                    local_player_id: PlayerId::NONE,
                    host_player_id: PlayerId::HOST,
                    welcomed: false,
                    peers: HashMap::new(),
                    scene_owners: HashMap::new(),
                    local_scene_id,
                    handshake_started_ms: Some(now_ms),
                    last_hello_ms: Some(now_ms),
                    last_ping_ms: now_ms,
                    ping_seq: 0,
                    rtt_ms: 0,
                };
            } else {
                transport.shutdown();
            }
        }
    }

    fn handle_host_transport_event(&mut self, event: TransportEvent, now_ms: u64, now_sec: f64) {
        let mut local_deliveries: Vec<WireEnvelope> = Vec::new();
        let mut removed_player: Option<PlayerId> = None;

        if let SessionRole::Host {
            room,
            transport,
            handle_to_player,
            player_to_handle,
            peer_last_seen_ms,
            broadcaster,
            ..
        } = &mut self.role
        {
            match event {
                TransportEvent::PeerConnected { handle } => {
                    peer_last_seen_ms.insert(handle, now_ms);
                    debug!(?handle, "host awaiting Hello from new peer");
                }
                TransportEvent::PeerActivity { handle } => {
                    peer_last_seen_ms.insert(handle, now_ms);
                }
                TransportEvent::PeerDisconnected { handle, reason } => {
                    peer_last_seen_ms.remove(&handle);
                    debug!(?handle, %reason, "peer disconnected from host");
                    if let Some(pid) = handle_to_player.remove(&handle) {
                        player_to_handle.remove(&pid);
                        removed_player = Some(pid);
                        let dispatches = room.remove_peer(pid);
                        if let Some(b) = broadcaster {
                            b.update_player_count(room.player_count().min(u8::MAX as usize) as u8);
                        }
                        local_deliveries.extend(execute_host_dispatches(
                            dispatches,
                            transport.as_ref(),
                            player_to_handle,
                        ));
                    }
                }
                TransportEvent::PacketReceived { from, envelope, .. } => {
                    peer_last_seen_ms.insert(from, now_ms);
                    if let WirePacket::Hello {
                        protocol_version,
                        room_pin,
                        player_name,
                    } = envelope.packet
                    {
                        if let Some(&existing_pid) = handle_to_player.get(&from) {
                            let welcome = room.build_welcome(existing_pid, now_ms);
                            let _ = transport.send_to(from, ChannelKind::Reliable, &welcome);
                        } else {
                            match room.accept_hello(protocol_version, &room_pin, player_name, now_ms) {
                                Ok((assigned, dispatches)) => {
                                    handle_to_player.insert(from, assigned);
                                    player_to_handle.insert(assigned, from);
                                    if let Some(b) = broadcaster {
                                        b.update_player_count(
                                            room.player_count().min(u8::MAX as usize) as u8,
                                        );
                                    }
                                    local_deliveries.extend(execute_host_dispatches(
                                        dispatches,
                                        transport.as_ref(),
                                        player_to_handle,
                                    ));
                                }
                                Err(reason) => {
                                    peer_last_seen_ms.remove(&from);
                                    let rej = WireEnvelope {
                                        sender: PlayerId::NONE,
                                        packet: WirePacket::Rejected {
                                            reason: reason.clone(),
                                        },
                                    };
                                    let _ = transport.send_to(from, ChannelKind::Reliable, &rej);
                                    transport.disconnect_peer(from, &reason);
                                }
                            }
                        }
                    } else if let Some(&sender_id) = handle_to_player.get(&from) {
                        // Coalesced datagrams are unpacked here; each inner packet is routed on
                        // its own merits exactly as if it had arrived alone.
                        let packets: Vec<WirePacket> = match envelope.packet {
                            WirePacket::Batch(items) => items,
                            single => vec![single],
                        };
                        for packet in packets {
                            let dispatches = room.route_packet(sender_id, packet, now_ms);
                            local_deliveries.extend(execute_host_dispatches(
                                dispatches,
                                transport.as_ref(),
                                player_to_handle,
                            ));
                        }
                    } else {
                        warn!(?from, "dropping pre-handshake packet");
                    }
                }
            }
        }

        if let Some(pid) = removed_player {
            self.player_interps.remove(&pid);
            self.anim_seq_seen.remove(&pid);
        }
        for env in local_deliveries {
            self.apply_inbound_envelope(env, now_ms, now_sec);
        }
    }

    fn handle_client_transport_event(&mut self, event: TransportEvent, now_ms: u64, now_sec: f64) {
        match event {
            TransportEvent::PeerConnected { .. } | TransportEvent::PeerActivity { .. } => {}
            TransportEvent::PeerDisconnected { reason, .. } => {
                let can_reconnect = self.config.auto_reconnect
                    && matches!(
                        self.config.backend,
                        TransportBackendKind::IrohP2p | TransportBackendKind::DirectLan
                    );
                if can_reconnect {
                    let old = std::mem::replace(&mut self.role, SessionRole::Idle);
                    if let SessionRole::Client {
                        transport,
                        join_target,
                        ..
                    } = old
                    {
                        transport.shutdown();
                        self.player_interps.clear();
                        self.enemy_interps.clear();
                        self.pending_commands.push(BridgeCommand::Disconnected {
                            reason: format!("{reason} (reconnecting...)"),
                        });
                        self.role = SessionRole::Reconnecting {
                            join_target,
                            attempt: 0,
                            next_retry_ms: now_ms.saturating_add(RECONNECT_BASE_DELAY_MS),
                            inflight: None,
                        };
                    }
                } else {
                    self.disconnect(&reason);
                }
            }
            TransportEvent::PacketReceived { envelope, .. } => {
                self.apply_inbound_envelope(envelope, now_ms, now_sec);
            }
        }
    }

    fn apply_inbound_envelope(&mut self, env: WireEnvelope, now_ms: u64, now_sec: f64) {
        let sender = env.sender;
        match env.packet {
            WirePacket::Welcome {
                assigned_player_id,
                host_player_id,
                peers,
                scene_owners,
                ..
            } => {
                let mut first_welcome = false;
                if let SessionRole::Client {
                    transport,
                    join_target,
                    local_player_id,
                    host_player_id: host_ref,
                    welcomed,
                    peers: peer_map,
                    scene_owners: owner_map,
                    ..
                } = &mut self.role
                {
                    first_welcome = !*welcomed;
                    *local_player_id = assigned_player_id;
                    *host_ref = host_player_id;
                    *welcomed = true;
                    peer_map.clear();
                    for p in &peers {
                        peer_map.insert(p.player_id, p.clone());
                    }
                    owner_map.clear();
                    for &(sid, oid) in &scene_owners {
                        owner_map.insert(sid, oid);
                    }
                    if first_welcome && !join_target.last_scene_name.is_empty() {
                        let scene_name = join_target.last_scene_name.clone();
                        let scene_id = SceneId::from_name(&scene_name);
                        let env = WireEnvelope {
                            sender: assigned_player_id,
                            packet: WirePacket::SceneChange {
                                scene_name,
                                scene_id,
                            },
                        };
                        let _ = transport.send_to(PeerHandle::HOST_LINK, ChannelKind::Reliable, &env);
                    }
                }
                if first_welcome {
                    self.pending_commands.push(BridgeCommand::Connected {
                        local_player_id: assigned_player_id,
                        host_player_id,
                        peers,
                        scene_owners,
                    });
                }
            }
            WirePacket::Rejected { reason } => {
                self.pending_commands.push(BridgeCommand::ErrorNotice {
                    message: format!("Rejected by host: {reason}"),
                });
                self.disconnect(&reason);
            }
            WirePacket::PlayerJoined { peer } => {
                if let SessionRole::Client { peers, .. } = &mut self.role {
                    peers.insert(peer.player_id, peer.clone());
                }
                self.pending_commands.push(BridgeCommand::PeerJoined(peer));
            }
            WirePacket::PlayerLeft {
                player_id,
                new_host_id,
            } => {
                self.player_interps.remove(&player_id);
                self.anim_seq_seen.remove(&player_id);
                if let SessionRole::Client {
                    peers,
                    host_player_id,
                    ..
                } = &mut self.role
                {
                    peers.remove(&player_id);
                    *host_player_id = new_host_id;
                }
                self.pending_commands.push(BridgeCommand::PeerLeft {
                    player_id,
                    new_host_id,
                });
            }
            WirePacket::Pong { client_time_ms, .. } => {
                let rtt = now_ms.saturating_sub(client_time_ms).min(u32::MAX as u64) as u32;
                if let SessionRole::Client { rtt_ms, .. } = &mut self.role {
                    *rtt_ms = rtt;
                }
                self.pending_commands
                    .push(BridgeCommand::RttUpdated { rtt_ms: rtt });
            }
            WirePacket::SceneChange {
                scene_name,
                scene_id,
            } => {
                if let SessionRole::Client { peers, .. } = &mut self.role {
                    if let Some(p) = peers.get_mut(&sender) {
                        p.scene_name = scene_name.clone();
                        p.scene_id = scene_id;
                    }
                }
                // Only drop buffered motion if it belongs to a different scene;
                // an unreliable datagram for the new scene may legitimately beat the reliable SceneChange.
                if let Some((buffered_scene, _)) = self.player_interps.get(&sender) {
                    if *buffered_scene != scene_id {
                        self.player_interps.remove(&sender);
                    }
                }
                self.pending_commands.push(BridgeCommand::PeerSceneChanged {
                    player_id: sender,
                    scene_name,
                    scene_id,
                });
            }
            WirePacket::SceneOwnerChanged {
                scene_id,
                owner_id,
                dead_entities,
                battle_waves,
            } => {
                // Reset all enemy interpolators in this scene so the new SceneOwner's local
                // sequence counter (`seq = 1..`) is accepted immediately instead of dropped as stale,
                // and a newly promoted local SceneOwner stops extrapolating old snapshots.
                self.enemy_interps.retain(|&(sid, _), _| sid != scene_id);
                if let SessionRole::Client { scene_owners, .. } = &mut self.role {
                    scene_owners.insert(scene_id, owner_id);
                }
                self.pending_commands.push(BridgeCommand::SceneOwnerUpdated {
                    scene_id,
                    owner_id,
                    dead_entities,
                    battle_waves,
                });
            }
            WirePacket::PlayerMotion { scene_id, snapshot } => {
                let interp_template = self.make_interpolator();
                let entry = self
                    .player_interps
                    .entry(sender)
                    .or_insert_with(|| (scene_id, interp_template));
                if entry.0 != scene_id {
                    entry.0 = scene_id;
                    entry.1.reset();
                }
                entry.1.push(snapshot, now_sec);
            }
            WirePacket::PlayerAnim {
                scene_id,
                seq,
                clip_name,
                crest,
                start_frame,
                fps,
            } => {
                // Unreliable channel: packets may arrive late, duplicated or out of order.
                let fresh = self
                    .anim_seq_seen
                    .get(&sender)
                    .is_none_or(|&last| crate::interpolator::is_newer_seq(seq, last));
                if fresh {
                    self.anim_seq_seen.insert(sender, seq);
                    self.pending_commands.push(BridgeCommand::RemotePlayerAnim {
                        player_id: sender,
                        scene_id,
                        clip_name,
                        crest,
                        start_frame,
                        fps,
                    });
                }
            }
            WirePacket::Batch(items) => {
                for item in items {
                    self.apply_inbound_envelope(
                        WireEnvelope {
                            sender,
                            packet: item,
                        },
                        now_ms,
                        now_sec,
                    );
                }
            }
            WirePacket::PlayerSubAnim {
                scene_id,
                relative_path,
                clip_name,
                visible,
                duration_sec,
            } => {
                self.pending_commands
                    .push(BridgeCommand::RemotePlayerSubAnim {
                        player_id: sender,
                        scene_id,
                        relative_path,
                        clip_name,
                        visible,
                        duration_sec,
                    });
            }
            WirePacket::PlayerParticle {
                scene_id,
                relative_path,
                playing,
            } => {
                self.pending_commands
                    .push(BridgeCommand::RemotePlayerParticle {
                        player_id: sender,
                        scene_id,
                        relative_path,
                        playing,
                    });
            }
            WirePacket::VfxSpawn {
                scene_id,
                instance_id,
                prefab_name,
                x,
                y,
                rot_z,
                scale_x,
                scale_y,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteVfxSpawn {
                    player_id: sender,
                    scene_id,
                    instance_id,
                    prefab_name,
                    x,
                    y,
                    rot_z,
                    scale_x,
                    scale_y,
                });
            }
            WirePacket::VfxMove {
                scene_id,
                instance_id,
                x,
                y,
                rot_z,
                scale_x,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteVfxMove {
                    player_id: sender,
                    scene_id,
                    instance_id,
                    x,
                    y,
                    rot_z,
                    scale_x,
                });
            }
            WirePacket::VfxDespawn {
                scene_id,
                instance_id,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteVfxDespawn {
                    player_id: sender,
                    scene_id,
                    instance_id,
                });
            }
            WirePacket::EnemyMotion {
                scene_id,
                entity_id,
                snapshot,
            } => {
                let interp_template = self.make_interpolator();
                let interp = self
                    .enemy_interps
                    .entry((scene_id, entity_id))
                    .or_insert(interp_template);
                interp.push(snapshot, now_sec);
            }
            WirePacket::EnemyFsmState {
                scene_id,
                entity_id,
                fsm_name,
                state_name,
            } => {
                self.pending_commands
                    .push(BridgeCommand::RemoteEnemyFsmState {
                        scene_id,
                        entity_id,
                        fsm_name,
                        state_name,
                    });
            }
            WirePacket::EnemyTarget {
                scene_id,
                entity_id,
                target_player_id,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteEnemyTarget {
                    scene_id,
                    entity_id,
                    target_player_id,
                });
            }
            WirePacket::EnemyDamage(damage) => {
                self.pending_commands.push(BridgeCommand::ApplyEnemyDamage {
                    from_player_id: sender,
                    damage,
                });
            }
            WirePacket::EnemyHp {
                scene_id,
                entity_id,
                hp,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteEnemyHp {
                    scene_id,
                    entity_id,
                    hp,
                });
            }
            WirePacket::EnemyDie {
                scene_id,
                entity_id,
            } => {
                self.enemy_interps.remove(&(scene_id, entity_id));
                self.pending_commands.push(BridgeCommand::RemoteEnemyDie {
                    scene_id,
                    entity_id,
                });
            }
            WirePacket::BattleWave {
                scene_id,
                battle_object_name,
                wave_index,
                completed,
            } => {
                self.pending_commands.push(BridgeCommand::RemoteBattleWave {
                    scene_id,
                    battle_object_name,
                    wave_index,
                    completed,
                });
            }
            WirePacket::WorldFlag(flag) => {
                self.pending_commands
                    .push(BridgeCommand::ApplyWorldFlag(flag));
            }
            WirePacket::HostSaveRequest { mode, .. } => {
                self.pending_commands
                    .push(BridgeCommand::ServeHostSaveRequest {
                        requester_id: sender,
                        mode,
                    });
            }
            WirePacket::HostSaveData {
                mode,
                scene_name,
                x,
                y,
                zstd_save_json,
                ..
            } => match decompress_bounded(&zstd_save_json, MAX_RELIABLE_FRAME_BYTES) {
                Ok(raw_save_json) => {
                    self.pending_commands.push(BridgeCommand::ApplyHostSave {
                        mode,
                        scene_name,
                        x,
                        y,
                        raw_save_json,
                    });
                }
                Err(e) => {
                    self.pending_commands.push(BridgeCommand::ErrorNotice {
                        message: format!("Failed to decompress host save: {e}"),
                    });
                }
            },
            WirePacket::TeleportRequest { .. } => {
                self.pending_commands
                    .push(BridgeCommand::ServeTeleportRequest {
                        requester_id: sender,
                    });
            }
            WirePacket::TeleportResponse {
                scene_name, x, y, ..
            } => {
                self.pending_commands.push(BridgeCommand::ExecuteTeleport {
                    scene_name,
                    x,
                    y,
                });
            }
            WirePacket::PlayerSparHit {
                scene_id,
                target_player_id,
                hit_x,
                hit_y,
                direction,
                attack_type,
            } => {
                self.pending_commands.push(BridgeCommand::RemotePlayerSparHit {
                    attacker_id: sender,
                    target_player_id,
                    scene_id,
                    hit_x,
                    hit_y,
                    direction,
                    attack_type,
                });
            }
            WirePacket::PlayerAudio {
                scene_id,
                clip_name,
                x,
                y,
                volume,
                pitch,
            } => {
                self.pending_commands.push(BridgeCommand::RemotePlayerAudio {
                    player_id: sender,
                    scene_id,
                    clip_name,
                    x,
                    y,
                    volume,
                    pitch,
                });
            }
            WirePacket::PlayerMapPos { x, y } => {
                self.pending_commands.push(BridgeCommand::RemotePlayerMapPos {
                    player_id: sender,
                    x,
                    y,
                });
            }
            WirePacket::PeerNotice { message, .. } => {
                self.pending_commands
                    .push(BridgeCommand::ErrorNotice { message });
            }
            WirePacket::PeerIdentity {
                player_key,
                mod_version,
            } => {
                self.pending_commands
                    .push(BridgeCommand::PeerIdentityUpdated {
                        player_id: sender,
                        player_key,
                        mod_version,
                    });
            }
            WirePacket::RoomRulesSync { rules, .. } => {
                self.pending_commands
                    .push(BridgeCommand::ApplyRoomRules { rules });
            }
            WirePacket::UploadPlayerProfile {
                player_key,
                zstd_profile_json,
            } => match decompress_bounded(&zstd_profile_json, 2 * 1024 * 1024) {
                Ok(raw_profile_json) => {
                    self.pending_commands.push(BridgeCommand::SaveGuestProfile {
                        player_id: sender,
                        player_key,
                        raw_profile_json,
                    });
                }
                Err(e) => {
                    warn!(?sender, %player_key, "Failed to decompress guest player profile: {e}");
                }
            },
            WirePacket::PlayerAppearance { cloak_hue_shift } => {
                self.pending_commands
                    .push(BridgeCommand::PeerAppearanceUpdated {
                        player_id: sender,
                        cloak_hue_shift,
                    });
            }
            WirePacket::SceneObjectTrigger {
                scene_id,
                object_key,
                action,
            } => {
                self.pending_commands
                    .push(BridgeCommand::RemoteSceneObjectTrigger {
                        scene_id,
                        object_key,
                        action,
                    });
            }
            WirePacket::Hello { .. } | WirePacket::Ping { .. } => {}
        }
    }
}

fn execute_host_dispatches(
    dispatches: Vec<RoomDispatch>,
    transport: &dyn Transport,
    player_to_handle: &HashMap<PlayerId, PeerHandle>,
) -> Vec<WireEnvelope> {
    let mut local_for_host = Vec::new();
    for dispatch in dispatches {
        let channel = dispatch.envelope.packet.channel();
        for target in dispatch.targets {
            if target == PlayerId::HOST {
                local_for_host.push(dispatch.envelope.clone());
            } else if let Some(&handle) = player_to_handle.get(&target) {
                if let Err(e) = transport.send_to(handle, channel, &dispatch.envelope) {
                    if channel == ChannelKind::Reliable {
                        warn!(?target, ?handle, "reliable host dispatch failed: {e}");
                    }
                }
            }
        }
    }
    local_for_host
}

fn bridge_event_to_packet(event: BridgeEvent, host_id: PlayerId) -> Option<WirePacket> {
    Some(match event {
        BridgeEvent::LocalSceneChanged { scene_name } => {
            let raw_name = scene_name
                .strip_prefix("@pause:1:")
                .or_else(|| scene_name.strip_prefix("@pause:0:"))
                .unwrap_or(&scene_name);
            let scene_id = SceneId::from_name(raw_name);
            WirePacket::SceneChange {
                scene_name,
                scene_id,
            }
        }
        BridgeEvent::LocalPlayerMotion { scene_id, snapshot } => {
            WirePacket::PlayerMotion { scene_id, snapshot }
        }
        BridgeEvent::LocalPlayerAnim {
            scene_id,
            clip_name,
            crest,
            start_frame,
            fps,
        } => WirePacket::PlayerAnim {
            scene_id,
            seq: 0,
            clip_name,
            crest,
            start_frame,
            fps,
        },
        BridgeEvent::LocalPlayerSubAnim {
            scene_id,
            relative_path,
            clip_name,
            visible,
            duration_sec,
        } => WirePacket::PlayerSubAnim {
            scene_id,
            relative_path,
            clip_name,
            visible,
            duration_sec,
        },
        BridgeEvent::LocalPlayerParticle {
            scene_id,
            relative_path,
            playing,
        } => WirePacket::PlayerParticle {
            scene_id,
            relative_path,
            playing,
        },
        BridgeEvent::LocalVfxSpawn {
            scene_id,
            instance_id,
            prefab_name,
            x,
            y,
            rot_z,
            scale_x,
            scale_y,
        } => WirePacket::VfxSpawn {
            scene_id,
            instance_id,
            prefab_name,
            x,
            y,
            rot_z,
            scale_x,
            scale_y,
        },
        BridgeEvent::LocalVfxMove {
            scene_id,
            instance_id,
            x,
            y,
            rot_z,
            scale_x,
        } => WirePacket::VfxMove {
            scene_id,
            instance_id,
            x,
            y,
            rot_z,
            scale_x,
        },
        BridgeEvent::LocalVfxDespawn {
            scene_id,
            instance_id,
        } => WirePacket::VfxDespawn {
            scene_id,
            instance_id,
        },
        BridgeEvent::LocalEnemyMotion {
            scene_id,
            entity_id,
            snapshot,
        } => WirePacket::EnemyMotion {
            scene_id,
            entity_id,
            snapshot,
        },
        BridgeEvent::LocalEnemyFsmState {
            scene_id,
            entity_id,
            fsm_name,
            state_name,
        } => WirePacket::EnemyFsmState {
            scene_id,
            entity_id,
            fsm_name,
            state_name,
        },
        BridgeEvent::LocalEnemyTarget {
            scene_id,
            entity_id,
            target_player_id,
        } => WirePacket::EnemyTarget {
            scene_id,
            entity_id,
            target_player_id,
        },
        BridgeEvent::LocalEnemyDamage(info) => WirePacket::EnemyDamage(info),
        BridgeEvent::LocalEnemyHp {
            scene_id,
            entity_id,
            hp,
        } => WirePacket::EnemyHp {
            scene_id,
            entity_id,
            hp,
        },
        BridgeEvent::LocalEnemyDie {
            scene_id,
            entity_id,
        } => WirePacket::EnemyDie {
            scene_id,
            entity_id,
        },
        BridgeEvent::LocalBattleWave {
            scene_id,
            battle_object_name,
            wave_index,
            completed,
        } => WirePacket::BattleWave {
            scene_id,
            battle_object_name,
            wave_index,
            completed,
        },
        BridgeEvent::LocalWorldFlag(flag) => WirePacket::WorldFlag(flag),
        BridgeEvent::RequestHostSave { mode } => WirePacket::HostSaveRequest {
            target_host_id: host_id,
            mode,
        },
        BridgeEvent::ProvideHostSave {
            target_player_id,
            mode,
            scene_name,
            x,
            y,
            raw_save_json,
        } => {
            let zstd_save_json = compress_bytes(&raw_save_json).ok()?;
            WirePacket::HostSaveData {
                target_player_id,
                mode,
                scene_name,
                x,
                y,
                zstd_save_json,
            }
        }
        BridgeEvent::RequestTeleport { target_player_id } => {
            WirePacket::TeleportRequest { target_player_id }
        }
        BridgeEvent::ProvideTeleport {
            target_player_id,
            scene_name,
            x,
            y,
        } => WirePacket::TeleportResponse {
            target_player_id,
            scene_name,
            x,
            y,
        },
        BridgeEvent::LocalPlayerSparHit {
            scene_id,
            target_player_id,
            hit_x,
            hit_y,
            direction,
            attack_type,
        } => WirePacket::PlayerSparHit {
            scene_id,
            target_player_id,
            hit_x,
            hit_y,
            direction,
            attack_type,
        },
        BridgeEvent::LocalPlayerAudio {
            scene_id,
            clip_name,
            x,
            y,
            volume,
            pitch,
        } => WirePacket::PlayerAudio {
            scene_id,
            clip_name,
            x,
            y,
            volume,
            pitch,
        },
        BridgeEvent::LocalPlayerMapPos { x, y } => WirePacket::PlayerMapPos { x, y },
        BridgeEvent::SendPeerNotice {
            target_player_id,
            message,
        } => WirePacket::PeerNotice {
            target_player_id,
            message,
        },
        BridgeEvent::SetLocalIdentity {
            player_key,
            mod_version,
        } => WirePacket::PeerIdentity {
            player_key,
            mod_version,
        },
        BridgeEvent::SyncRoomRules {
            target_player_id,
            rules,
        } => WirePacket::RoomRulesSync {
            target_player_id,
            rules,
        },
        BridgeEvent::UploadPlayerProfile {
            player_key,
            raw_profile_json,
        } => {
            let zstd_profile_json = compress_bytes(&raw_profile_json).ok()?;
            WirePacket::UploadPlayerProfile {
                player_key,
                zstd_profile_json,
            }
        }
        BridgeEvent::SetLocalAppearance { cloak_hue_shift } => {
            WirePacket::PlayerAppearance { cloak_hue_shift }
        }
        BridgeEvent::LocalSceneObjectTrigger {
            scene_id,
            object_key,
            action,
        } => WirePacket::SceneObjectTrigger {
            scene_id,
            object_key,
            action,
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use bt_protocol::{EnemyDamageInfo, MotionSnapshot};

    #[test]
    fn iroh_p2p_end_to_end_host_and_client_sync() {
        let local_cfg = EngineConfig {
            backend: TransportBackendKind::IrohP2p,
            use_relay: false,
            enable_lan_discovery: false,
            auto_reconnect: false,
            peer_timeout_ms: 15_000,
            interpolation_delay_ms: 20,
            max_players: 4,
            ..EngineConfig::default()
        };

        let mut host = CoopEngine::new(local_cfg.clone()).unwrap();
        let mut client = CoopEngine::new(local_cfg).unwrap();

        let ticket = host
            .host_room("SilksongTest".into(), "4242".into(), "HostHornet".into())
            .unwrap();
        assert!(ticket.starts_with("BT1-"));

        client
            .join_room(&ticket, None, "GuestHornet".into())
            .unwrap();

        // Pump both engines until handshake completes
        let mut host_saw_join = false;
        let mut client_connected = false;
        for step in 0..100u64 {
            let now = step * 16;
            let hc = host.tick(now);
            let cc = client.tick(now);
            if hc
                .commands
                .iter()
                .any(|c| matches!(c, BridgeCommand::PeerJoined(_)))
            {
                host_saw_join = true;
            }
            if cc
                .commands
                .iter()
                .any(|c| matches!(c, BridgeCommand::Connected { .. }))
            {
                client_connected = true;
            }
            if host_saw_join && client_connected {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert!(host_saw_join, "host should observe PeerJoined");
        assert!(client_connected, "client should receive Welcome/Connected");
        assert_eq!(host.status().peer_count, 2);

        // Both enter the same scene
        let scene_name = "MossGrotto_01".to_string();
        let scene_id = SceneId::from_name(&scene_name);
        host.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged {
                scene_name: scene_name.clone(),
            }],
        });
        client.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged {
                scene_name: scene_name.clone(),
            }],
        });

        // Client pushes a motion snapshot (sent via QUIC datagram) and an EnemyDamage (reliable)
        client.push_events(BridgeEventBatch {
            events: vec![
                BridgeEvent::LocalPlayerMotion {
                    scene_id,
                    snapshot: MotionSnapshot {
                        seq: 1,
                        timestamp_ms: 1000,
                        x: 12.5,
                        y: 3.25,
                        vx: 1.0,
                        vy: 0.0,
                        scale_x: -1.0,
                    },
                },
                BridgeEvent::LocalEnemyDamage(EnemyDamageInfo {
                    scene_id,
                    entity_id: NetEntityId::from_spawn(&scene_name, "MossGrub", 5.0, 2.0, 0),
                    damage_dealt: 10,
                    multiplier: 1.0,
                    attack_type: 0,
                    direction: 0.0,
                    magnitude_multiplier: 1.0,
                    special_type: 0,
                }),
            ],
        });

        let mut host_got_pose = false;
        let mut host_got_damage = false;
        let mut client_saw_owner = false;

        for step in 100..200u64 {
            let now = step * 16;
            let hc = host.tick(now);
            let cc = client.tick(now);

            for cmd in hc.commands {
                match cmd {
                    BridgeCommand::RemotePlayerPose { pose, .. }
                        if (pose.x - 12.5).abs() < 0.01 =>
                    {
                        host_got_pose = true;
                    }
                    BridgeCommand::ApplyEnemyDamage { damage, .. } if damage.damage_dealt == 10 => {
                        host_got_damage = true;
                    }
                    _ => {}
                }
            }
            for cmd in cc.commands {
                if matches!(
                    cmd,
                    BridgeCommand::SceneOwnerUpdated {
                        owner_id: PlayerId::HOST,
                        ..
                    }
                ) {
                    client_saw_owner = true;
                }
            }

            if host_got_pose && host_got_damage && client_saw_owner {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }

        assert!(host_got_pose, "host should receive interpolated remote pose over QUIC datagram");
        assert!(host_got_damage, "host (SceneOwner) should receive EnemyDamage over reliable stream");
        assert!(client_saw_owner, "client should be informed Host is SceneOwner");

        client.shutdown();
        host.shutdown();
    }

    #[test]
    fn steam_sockets_bridge_end_to_end_and_zero_damage_spar_hit() {
        let steam_cfg = EngineConfig {
            backend: TransportBackendKind::SteamSockets,
            use_relay: false,
            enable_lan_discovery: false,
            auto_reconnect: false,
            peer_timeout_ms: 15_000,
            interpolation_delay_ms: 20,
            max_players: 4,
            ..EngineConfig::default()
        };

        let mut host = CoopEngine::new(steam_cfg.clone()).unwrap();
        let mut client = CoopEngine::new(steam_cfg).unwrap();

        const HOST_STEAM_ID: u64 = 76561198000000001;
        const GUEST_STEAM_ID: u64 = 76561198000000002;

        let ticket = host
            .host_room("SteamCoop".into(), "8888".into(), "HostHornet".into())
            .unwrap();
        assert_eq!(ticket, "STEAM-HOST");

        client
            .join_room(
                &format!("STEAM:{HOST_STEAM_ID}"),
                Some("8888".into()),
                "GuestHornet".into(),
            )
            .unwrap();
        host.steam_on_peer_connected(GUEST_STEAM_ID);

        let pump = |h: &mut CoopEngine, c: &mut CoopEngine, now_ms: u64| {
            for f in c.steam_poll_outbound().frames {
                assert_eq!(f.peer_steam_id, HOST_STEAM_ID);
                h.steam_on_packet(GUEST_STEAM_ID, f.reliable, &f.payload)
                    .unwrap();
            }
            for f in h.steam_poll_outbound().frames {
                assert_eq!(f.peer_steam_id, GUEST_STEAM_ID);
                c.steam_on_packet(HOST_STEAM_ID, f.reliable, &f.payload)
                    .unwrap();
            }
            (h.tick(now_ms), c.tick(now_ms))
        };

        let mut connected = false;
        for step in 0..10u64 {
            let (_, cc) = pump(&mut host, &mut client, step * 16);
            if cc
                .commands
                .iter()
                .any(|cmd| matches!(cmd, BridgeCommand::Connected { .. }))
            {
                connected = true;
                break;
            }
        }
        assert!(connected, "Steam bridge client should receive Welcome");

        let scene_name = "BoneBottom_01".to_string();
        let scene_id = SceneId::from_name(&scene_name);
        host.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged {
                scene_name: scene_name.clone(),
            }],
        });
        client.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged {
                scene_name,
            }],
        });
        let _ = pump(&mut host, &mut client, 200);

        // Client slashes Host for zero-damage sparring hitbox feedback
        client.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalPlayerSparHit {
                scene_id,
                target_player_id: PlayerId::HOST,
                hit_x: 4.5,
                hit_y: 2.0,
                direction: 270.0,
                attack_type: 0,
            }],
        });

        let mut host_got_spar = false;
        for step in 15..25u64 {
            let (hc, _) = pump(&mut host, &mut client, step * 16);
            if hc.commands.iter().any(|cmd| {
                matches!(
                    cmd,
                    BridgeCommand::RemotePlayerSparHit {
                        target_player_id: PlayerId::HOST,
                        direction,
                        ..
                    } if (*direction - 270.0).abs() < 0.01
                )
            }) {
                host_got_spar = true;
                break;
            }
        }
        assert!(host_got_spar, "host should receive non-damaging spar hit over Steam bridge");

        client.shutdown();
        host.shutdown();
    }

    #[test]
    fn direct_lan_tcp_end_to_end_host_and_client_sync() {
        let cfg = EngineConfig {
            backend: TransportBackendKind::DirectLan,
            use_relay: false,
            enable_lan_discovery: false,
            auto_reconnect: false,
            interpolation_delay_ms: 20,
            max_players: 4,
            ..EngineConfig::default()
        };

        let mut host = CoopEngine::new(cfg.clone()).unwrap();
        let mut client = CoopEngine::new(cfg).unwrap();

        let addr = host
            .host_room("LanRoom".into(), "4321".into(), "HostHornet".into())
            .unwrap();
        assert!(addr.contains(':'), "direct LAN host should return ip:port, got {addr}");
        let port = addr.rsplit_once(':').unwrap().1;

        client
            .join_room(&format!("127.0.0.1:{port}"), Some("4321".into()), "GuestHornet".into())
            .unwrap();

        let mut connected = false;
        for step in 0..80u64 {
            let now = step * 16;
            let _ = host.tick(now);
            let c_batch = client.tick(now);
            if c_batch
                .commands
                .iter()
                .any(|c| matches!(c, BridgeCommand::Connected { .. }))
            {
                connected = true;
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }

        assert!(connected, "DirectLan client should connect to DirectLan host");
        assert_eq!(client.status().state, ConnectionState::Connected);
        assert_eq!(client.status().path_kind, ConnectionPathKind::Direct);
        assert_eq!(host.status().peer_count, 2);

        client.shutdown();
        host.shutdown();
    }
}
