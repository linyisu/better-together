use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicU8, Ordering as AtomicOrdering};
use std::sync::{Mutex, OnceLock};

use tracing::field::Visit;
use tracing_subscriber::layer::{Context, SubscriberExt};
use tracing_subscriber::Layer;

use bt_core::{ConnectionState, CoopEngine, EngineConfig, TransportBackendKind};
use bt_protocol::{decode_raw, encode_raw, BridgeEventBatch, NetEntityId, SceneId};

struct BtEngineInner {
    engine: CoopEngine,
    last_error: String,
}

/// Opaque engine handle owned by the C# host process.
/// Internally synchronized via `Mutex` so background Host/Join or Steam callback threads
/// can never create aliased `&mut` references or UB across the FFI boundary.
pub struct BtEngine {
    inner: Mutex<BtEngineInner>,
}

/// Owned byte buffer returned across the FFI boundary.
/// Must be released via `bt_free_buffer` when `ptr` is non-null.
#[repr(C)]
pub struct BtBuffer {
    pub ptr: *mut u8,
    pub len: usize,
    pub cap: usize,
}

impl BtBuffer {
    const fn empty() -> Self {
        Self {
            ptr: ptr::null_mut(),
            len: 0,
            cap: 0,
        }
    }

    fn from_vec(mut vec: Vec<u8>) -> Self {
        if vec.is_empty() {
            return Self::empty();
        }
        let ptr = vec.as_mut_ptr();
        let len = vec.len();
        let cap = vec.capacity();
        std::mem::forget(vec);
        Self { ptr, len, cap }
    }
}

/// Configuration passed when creating a `BtEngine`.
#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct BtEngineConfig {
    /// `0` = iroh QUIC P2P, `1` = Steam Networking Sockets (Phase 2).
    pub backend: u8,
    /// Enable public relay & NAT traversal (`true` for internet play, `false` for offline/LAN-only).
    pub use_relay: bool,
    /// Enable UDP broadcast LAN auto-discovery.
    pub enable_lan_discovery: bool,
    /// Automatically attempt non-blocking reconnection on unexpected network drop.
    pub auto_reconnect: bool,
    /// Base snapshot interpolation buffer delay in milliseconds (floor; recommended 50-80).
    pub interpolation_delay_ms: u32,
    /// Let the interpolation delay grow with measured jitter up to `interpolation_delay_max_ms`
    /// (recommended: hides Wi-Fi rubber-banding at the cost of a slightly later remote avatar).
    pub adaptive_interpolation: bool,
    /// Upper bound of the adaptive interpolation delay in milliseconds.
    pub interpolation_delay_max_ms: u32,
    /// Longest extrapolation past the newest snapshot (ms) before the remote avatar freezes.
    pub max_extrapolation_ms: u32,
    /// Maximum players per room (2..=16).
    pub max_players: u8,
    /// Direct LAN TCP host/connect default port (0 = default 27102).
    pub direct_lan_port: u16,
    /// LAN UDP discovery port (0 = default 27101).
    pub lan_discovery_port: u16,
    /// Peer heartbeat timeout in milliseconds (0 = default 15000).
    pub peer_timeout_ms: u32,
}

/// Lightweight stack-allocated status snapshot for Unity UI polling.
#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct BtStatus {
    /// `0` = Idle, `1` = Hosting, `2` = Connecting, `3` = Connected.
    pub state: u8,
    /// `0` = Unknown, `1` = Direct P2P, `2` = Relay, `3` = Mixed.
    pub path_kind: u8,
    pub local_player_id: u32,
    pub host_player_id: u32,
    pub peer_count: u8,
    pub rtt_ms: u32,
    /// Worst p90 packet lateness over the last ~2 s across remote streams (jitter), ms.
    pub jitter_ms: u32,
    /// Largest interpolation delay currently in use, ms.
    pub interp_delay_ms: u32,
    /// Cumulative ms spent extrapolating past the newest snapshot since connect.
    pub extrapolated_ms: u64,
    pub resyncs: u32,
    pub stale_dropped: u32,
    /// `0` = unknown, `1` = best-effort datagrams confirmed in use, `2` = reliable stream only.
    pub datagram: u8,
    /// Small unreliable packets coalesced into batch datagrams / datagrams emitted.
    pub coalesced_packets: u64,
    pub datagrams_sent: u64,
}

/// Log sink registered from the C# host: `level` is 1=error 2=warn 3=info 4=debug 5=trace,
/// `msg` is UTF-8 and only valid for the duration of the call.
pub type BtLogCallback = extern "C" fn(level: u8, msg_ptr: *const u8, msg_len: usize);

static LOG_SINK: Mutex<Option<BtLogCallback>> = Mutex::new(None);
static LOG_LEVEL: AtomicU8 = AtomicU8::new(3);
static LOG_ONCE: OnceLock<()> = OnceLock::new();

fn level_code(level: tracing::Level) -> u8 {
    match level {
        tracing::Level::ERROR => 1,
        tracing::Level::WARN => 2,
        tracing::Level::INFO => 3,
        tracing::Level::DEBUG => 4,
        tracing::Level::TRACE => 5,
    }
}

/// Forwards every `tracing` event from the Rust core into the host's log sink, so transport
/// decisions (UDP bind / confirm / TCP fallback, dispatch failures, reconnects) are visible in
/// the BepInEx log instead of vanishing.
struct HostLogLayer;

impl<S: tracing::Subscriber> Layer<S> for HostLogLayer {
    fn enabled(&self, meta: &tracing::Metadata<'_>, _ctx: Context<'_, S>) -> bool {
        level_code(*meta.level()) <= LOG_LEVEL.load(AtomicOrdering::Relaxed)
    }

    fn event_enabled(&self, event: &tracing::Event<'_>, ctx: Context<'_, S>) -> bool {
        self.enabled(event.metadata(), ctx)
    }

    fn register_callsite(&self, _meta: &tracing::Metadata<'_>) -> tracing::subscriber::Interest {
        // Level is runtime-configurable, so never cache a "never" decision.
        tracing::subscriber::Interest::sometimes()
    }

    fn on_event(&self, event: &tracing::Event<'_>, _ctx: Context<'_, S>) {
        let sink = *LOG_SINK.lock().unwrap_or_else(|e| e.into_inner());
        let Some(cb) = sink else { return };
        struct Recorder<'a> {
            msg: &'a mut String,
            fields: &'a mut String,
        }
        impl<'a> Visit for Recorder<'a> {
            fn record_debug(&mut self, field: &tracing::field::Field, value: &dyn std::fmt::Debug) {
                if field.name() == "message" {
                    // `tracing` records the formatted message as `Debug` of `fmt::Arguments`,
                    // whose `Debug` impl forwards to `Display`, so this yields the plain text.
                    use std::fmt::Write as _;
                    let _ = write!(self.msg, "{value:?}");
                } else {
                    use std::fmt::Write as _;
                    let _ = write!(self.fields, " {}={:?}", field.name(), value);
                }
            }
            fn record_str(&mut self, field: &tracing::field::Field, value: &str) {
                if field.name() == "message" {
                    self.msg.push_str(value);
                } else {
                    use std::fmt::Write as _;
                    let _ = write!(self.fields, " {field}={value}");
                }
            }
        }
        let mut msg = String::with_capacity(96);
        let mut fields = String::with_capacity(64);
        event.record(&mut Recorder {
            msg: &mut msg,
            fields: &mut fields,
        });
        let line = format!("{}: {msg}{}", event.metadata().target(), fields);
        let bytes = line.as_bytes();
        let _ = catch_unwind(AssertUnwindSafe(|| {
            cb(level_code(*event.metadata().level()), bytes.as_ptr(), bytes.len());
        }));
    }
}

/// Install the global `tracing` subscriber exactly once (idempotent).
fn install_log_subscriber_once() {
    LOG_ONCE.get_or_init(|| {
        let _ = tracing::subscriber::set_global_default(tracing_subscriber::registry().with(HostLogLayer));
    });
}

/// Route Rust-side `tracing` logs into the host (BepInEx) log. Pass a callback; call again to
/// replace it. Threads on the Rust side may call it concurrently.
#[no_mangle]
pub extern "C" fn bt_set_log_callback(cb: BtLogCallback) {
    install_log_subscriber_once();
    *LOG_SINK.lock().unwrap_or_else(|e| e.into_inner()) = Some(cb);
}

/// Detach the log callback (e.g. before the C# plugin is unloaded).
#[no_mangle]
pub extern "C" fn bt_clear_log_callback() {
    *LOG_SINK.lock().unwrap_or_else(|e| e.into_inner()) = None;
}

/// Maximum level forwarded to the host: 1=error 2=warn 3=info 4=debug 5=trace (default 3).
#[no_mangle]
pub extern "C" fn bt_set_log_level(level: u8) {
    LOG_LEVEL.store(level.clamp(1, 5), AtomicOrdering::Relaxed);
}

fn lock_inner(handle: *mut BtEngine) -> Option<std::sync::MutexGuard<'static, BtEngineInner>> {
    let eng = unsafe { handle.as_ref() }?;
    Some(eng.inner.lock().unwrap_or_else(|e| e.into_inner()))
}

/// Create a new Better-Together engine instance. Returns null on fatal initialization failure.
#[no_mangle]
pub extern "C" fn bt_engine_create(config: BtEngineConfig) -> *mut BtEngine {
    let result = catch_unwind(|| {
        let backend = match config.backend {
            1 => TransportBackendKind::SteamSockets,
            2 => TransportBackendKind::DirectLan,
            _ => TransportBackendKind::IrohP2p,
        };
        let defaults = EngineConfig::default();
        let base_delay = if config.interpolation_delay_ms == 0 {
            defaults.interpolation_delay_ms
        } else {
            config.interpolation_delay_ms.clamp(20, 500)
        };
        let max_delay = if config.interpolation_delay_max_ms == 0 {
            defaults.interpolation_delay_max_ms.max(base_delay)
        } else {
            config.interpolation_delay_max_ms.clamp(base_delay, 600)
        };
        let max_extrap = if config.max_extrapolation_ms == 0 {
            defaults.max_extrapolation_ms
        } else {
            config.max_extrapolation_ms.clamp(20, 1000)
        };
        let cfg = EngineConfig {
            backend,
            use_relay: config.use_relay,
            enable_lan_discovery: config.enable_lan_discovery,
            auto_reconnect: config.auto_reconnect,
            peer_timeout_ms: if config.peer_timeout_ms == 0 {
                defaults.peer_timeout_ms
            } else {
                u64::from(config.peer_timeout_ms.clamp(3_000, 120_000))
            },
            interpolation_delay_ms: base_delay,
            adaptive_interpolation: config.adaptive_interpolation,
            interpolation_delay_max_ms: max_delay,
            max_extrapolation_ms: max_extrap,
            teleport_distance: defaults.teleport_distance,
            max_players: config.max_players.clamp(2, 16),
            direct_lan_port: if config.direct_lan_port == 0 {
                defaults.direct_lan_port
            } else {
                config.direct_lan_port
            },
            lan_discovery_port: if config.lan_discovery_port == 0 {
                defaults.lan_discovery_port
            } else {
                config.lan_discovery_port
            },
        };
        CoopEngine::new(cfg).map(|engine| {
            Box::into_raw(Box::new(BtEngine {
                inner: Mutex::new(BtEngineInner {
                    engine,
                    last_error: String::new(),
                }),
            }))
        })
    });

    match result {
        Ok(Ok(ptr)) => ptr,
        _ => ptr::null_mut(),
    }
}

/// Gracefully shut down and free a `BtEngine` instance. Safe to call with null.
#[no_mangle]
pub extern "C" fn bt_engine_destroy(handle: *mut BtEngine) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let boxed = unsafe { Box::from_raw(handle) };
        let inner = boxed.inner.into_inner().unwrap_or_else(|e| e.into_inner());
        inner.engine.shutdown();
    }));
}

/// Start hosting a P2P room. Returns UTF-8 ticket bytes (`BT1-...`) on success,
/// or an empty `BtBuffer` on error (inspect `bt_engine_last_error`).
#[no_mangle]
pub extern "C" fn bt_engine_host_room(
    handle: *mut BtEngine,
    room_name_ptr: *const u8,
    room_name_len: usize,
    room_pin_ptr: *const u8,
    room_pin_len: usize,
    host_name_ptr: *const u8,
    host_name_len: usize,
) -> BtBuffer {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return BtBuffer::empty();
        };
        let room_name = unsafe { read_utf8(room_name_ptr, room_name_len) };
        let room_pin = unsafe { read_utf8(room_pin_ptr, room_pin_len) };
        let host_name = unsafe { read_utf8(host_name_ptr, host_name_len) };

        match state.engine.host_room(room_name, room_pin, host_name) {
            Ok(ticket) => {
                state.last_error.clear();
                BtBuffer::from_vec(ticket.into_bytes())
            }
            Err(e) => {
                state.last_error = e.to_string();
                BtBuffer::empty()
            }
        }
    }));

    res.unwrap_or_else(|_| {
        if let Some(mut state) = lock_inner(handle) {
            state.last_error = "panic in bt_engine_host_room".into();
        }
        BtBuffer::empty()
    })
}

/// Join a room via a `BT1-...` ticket string.
/// Returns `0` on success, negative error code on failure (inspect `bt_engine_last_error`).
#[no_mangle]
pub extern "C" fn bt_engine_join_room(
    handle: *mut BtEngine,
    ticket_ptr: *const u8,
    ticket_len: usize,
    pin_ptr: *const u8,
    pin_len: usize,
    player_name_ptr: *const u8,
    player_name_len: usize,
) -> i32 {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return -1;
        };
        let ticket = unsafe { read_utf8(ticket_ptr, ticket_len) };
        let pin = unsafe { read_utf8(pin_ptr, pin_len) };
        let player_name = unsafe { read_utf8(player_name_ptr, player_name_len) };
        let pin_opt = if pin.is_empty() { None } else { Some(pin) };

        match state.engine.join_room(&ticket, pin_opt, player_name) {
            Ok(()) => {
                state.last_error.clear();
                0
            }
            Err(e) => {
                state.last_error = e.to_string();
                -2
            }
        }
    }));

    res.unwrap_or_else(|_| {
        if let Some(mut state) = lock_inner(handle) {
            state.last_error = "panic in bt_engine_join_room".into();
        }
        -99
    })
}

/// Disconnect from the active session.
#[no_mangle]
pub extern "C" fn bt_engine_disconnect(
    handle: *mut BtEngine,
    reason_ptr: *const u8,
    reason_len: usize,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return;
        };
        let reason = unsafe { read_utf8(reason_ptr, reason_len) };
        state
            .engine
            .disconnect(if reason.is_empty() { "user disconnect" } else { &reason });
    }));
}

/// Push a postcard-encoded `BridgeEventBatch` from C# into the Rust engine.
/// Returns `0` on success, negative code on decode/state error.
#[no_mangle]
pub extern "C" fn bt_engine_push_events(
    handle: *mut BtEngine,
    batch_ptr: *const u8,
    batch_len: usize,
) -> i32 {
    if batch_ptr.is_null() || batch_len == 0 {
        return 0;
    }

    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return -1;
        };
        let slice = unsafe { std::slice::from_raw_parts(batch_ptr, batch_len) };
        match decode_raw::<BridgeEventBatch>(slice) {
            Ok(batch) => {
                state.engine.push_events(batch);
                0
            }
            Err(e) => {
                state.last_error = format!("invalid event batch: {e}");
                -3
            }
        }
    }));

    res.unwrap_or_else(|_| {
        if let Some(mut state) = lock_inner(handle) {
            state.last_error = "panic in bt_engine_push_events".into();
        }
        -99
    })
}

/// Advance networking, room state, and interpolators once per Unity frame.
/// Returns a postcard-encoded `BridgeCommandBatch` (or empty `BtBuffer` if no commands).
#[no_mangle]
pub extern "C" fn bt_engine_tick(handle: *mut BtEngine, now_ms: u64) -> BtBuffer {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return BtBuffer::empty();
        };
        let batch = state.engine.tick(now_ms);
        if batch.commands.is_empty() {
            return BtBuffer::empty();
        }
        match encode_raw(&batch) {
            Ok(bytes) => BtBuffer::from_vec(bytes),
            Err(e) => {
                state.last_error = format!("failed to encode command batch: {e}");
                BtBuffer::empty()
            }
        }
    }));

    res.unwrap_or_else(|_| {
        if let Some(mut state) = lock_inner(handle) {
            state.last_error = "panic in bt_engine_tick".into();
        }
        BtBuffer::empty()
    })
}

/// Query current connection/session status without heap allocation.
#[no_mangle]
pub extern "C" fn bt_engine_get_status(handle: *mut BtEngine) -> BtStatus {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(state) = lock_inner(handle) else {
            return BtStatus {
                state: ConnectionState::Idle as u8,
                ..BtStatus::default()
            };
        };

        let s = state.engine.status();
        BtStatus {
            state: s.state as u8,
            path_kind: s.path_kind as u8,
            local_player_id: s.local_player_id.0,
            host_player_id: s.host_player_id.0,
            peer_count: s.peer_count,
            rtt_ms: s.rtt_ms,
            jitter_ms: s.link.jitter_ms,
            interp_delay_ms: s.link.delay_ms,
            extrapolated_ms: s.link.extrapolated_ms,
            resyncs: s.link.resyncs,
            stale_dropped: s.link.stale_dropped,
            datagram: match s.link.datagram {
                None => 0,
                Some(true) => 1,
                Some(false) => 2,
            },
            coalesced_packets: s.link.coalesced_packets,
            datagrams_sent: s.link.datagrams_sent,
        }
    }))
    .unwrap_or(BtStatus {
        state: ConnectionState::Idle as u8,
        ..BtStatus::default()
    })
}

/// Fetch the last error message as UTF-8 bytes (caller must free with `bt_free_buffer`).
#[no_mangle]
pub extern "C" fn bt_engine_last_error(handle: *mut BtEngine) -> BtBuffer {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(state) = lock_inner(handle) else {
            return BtBuffer::empty();
        };
        if state.last_error.is_empty() {
            return BtBuffer::empty();
        }
        BtBuffer::from_vec(state.last_error.as_bytes().to_vec())
    }))
    .unwrap_or_else(|_| BtBuffer::empty())
}

/// Compute the deterministic `SceneId` matching `bt_protocol::SceneId::from_name`.
#[no_mangle]
pub extern "C" fn bt_compute_scene_id(scene_ptr: *const u8, scene_len: usize) -> u32 {
    catch_unwind(AssertUnwindSafe(|| {
        let scene = unsafe { read_utf8(scene_ptr, scene_len) };
        SceneId::from_name(&scene).0
    }))
    .unwrap_or(0)
}

/// Compute the deterministic `NetEntityId` matching `bt_protocol::NetEntityId::from_spawn`.
#[no_mangle]
pub extern "C" fn bt_compute_entity_id(
    scene_ptr: *const u8,
    scene_len: usize,
    kind_ptr: *const u8,
    kind_len: usize,
    spawn_x: f32,
    spawn_y: f32,
    ordinal: u16,
) -> u32 {
    catch_unwind(AssertUnwindSafe(|| {
        let scene = unsafe { read_utf8(scene_ptr, scene_len) };
        let kind = unsafe { read_utf8(kind_ptr, kind_len) };
        NetEntityId::from_spawn(&scene, &kind, spawn_x, spawn_y, ordinal).0
    }))
    .unwrap_or(0)
}

/// Free a `BtBuffer` previously returned by any `bt_*` FFI function.
#[no_mangle]
pub extern "C" fn bt_free_buffer(buf: BtBuffer) {
    if !buf.ptr.is_null() && buf.cap > 0 {
        let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
            let _ = Vec::from_raw_parts(buf.ptr, buf.len, buf.cap);
        }));
    }
}

/// Notify the SteamSockets transport bridge that a Steam peer connected.
#[no_mangle]
pub extern "C" fn bt_engine_steam_on_peer_connected(handle: *mut BtEngine, peer_steam_id: u64) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(state) = lock_inner(handle) else {
            return;
        };
        state.engine.steam_on_peer_connected(peer_steam_id);
    }));
}

/// Notify the SteamSockets transport bridge that a Steam peer disconnected.
#[no_mangle]
pub extern "C" fn bt_engine_steam_on_peer_disconnected(
    handle: *mut BtEngine,
    peer_steam_id: u64,
    reason_ptr: *const u8,
    reason_len: usize,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(state) = lock_inner(handle) else {
            return;
        };
        let reason = unsafe { read_utf8(reason_ptr, reason_len) };
        state
            .engine
            .steam_on_peer_disconnected(peer_steam_id, reason);
    }));
}

/// Feed a raw wire envelope received from Steamworks.NET into the SteamSockets transport bridge.
#[no_mangle]
pub extern "C" fn bt_engine_steam_on_packet(
    handle: *mut BtEngine,
    peer_steam_id: u64,
    reliable: bool,
    payload_ptr: *const u8,
    payload_len: usize,
) -> i32 {
    if payload_ptr.is_null() || payload_len == 0 {
        return 0;
    }
    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return -1;
        };
        let slice = unsafe { std::slice::from_raw_parts(payload_ptr, payload_len) };
        match state
            .engine
            .steam_on_packet(peer_steam_id, reliable, slice)
        {
            Ok(()) => 0,
            Err(e) => {
                state.last_error = format!("invalid steam packet: {e}");
                -4
            }
        }
    }));
    res.unwrap_or(-99)
}

/// Drain outbound frames queued for Steamworks.NET (`SteamOutboundBatch` postcard-encoded).
#[no_mangle]
pub extern "C" fn bt_engine_steam_poll_outbound(handle: *mut BtEngine) -> BtBuffer {
    let res = catch_unwind(AssertUnwindSafe(|| {
        let Some(mut state) = lock_inner(handle) else {
            return BtBuffer::empty();
        };
        let batch = state.engine.steam_poll_outbound();
        if batch.frames.is_empty() {
            return BtBuffer::empty();
        }
        match encode_raw(&batch) {
            Ok(bytes) => BtBuffer::from_vec(bytes),
            Err(e) => {
                state.last_error = format!("failed to encode steam outbound batch: {e}");
                BtBuffer::empty()
            }
        }
    }));
    res.unwrap_or_else(|_| BtBuffer::empty())
}

unsafe fn read_utf8(ptr: *const u8, len: usize) -> String {
    if ptr.is_null() || len == 0 {
        return String::new();
    }
    let slice = std::slice::from_raw_parts(ptr, len);
    String::from_utf8_lossy(slice).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use bt_protocol::{BridgeCommand, BridgeCommandBatch};

    #[test]
    fn ffi_host_and_join_roundtrip() {
        let cfg = BtEngineConfig {
            backend: 0,
            use_relay: false,
            enable_lan_discovery: false,
            auto_reconnect: false,
            interpolation_delay_ms: 20,
            adaptive_interpolation: true,
            interpolation_delay_max_ms: 250,
            max_extrapolation_ms: 120,
            max_players: 4,
            direct_lan_port: 0,
            lan_discovery_port: 0,
            peer_timeout_ms: 0,
        };

        let host = bt_engine_create(cfg);
        let client = bt_engine_create(cfg);
        assert!(!host.is_null());
        assert!(!client.is_null());

        let room_name = b"FfiRoom";
        let pin = b"7777";
        let host_name = b"Host";
        let ticket_buf = bt_engine_host_room(
            host,
            room_name.as_ptr(),
            room_name.len(),
            pin.as_ptr(),
            pin.len(),
            host_name.as_ptr(),
            host_name.len(),
        );
        assert!(!ticket_buf.ptr.is_null());
        let ticket = unsafe {
            std::str::from_utf8(std::slice::from_raw_parts(ticket_buf.ptr, ticket_buf.len))
                .unwrap()
                .to_string()
        };
        bt_free_buffer(ticket_buf);
        assert!(ticket.starts_with("BT1-"));

        let guest_name = b"Guest";
        let join_rc = bt_engine_join_room(
            client,
            ticket.as_ptr(),
            ticket.len(),
            ptr::null(),
            0,
            guest_name.as_ptr(),
            guest_name.len(),
        );
        assert_eq!(join_rc, 0);

        let mut connected = false;
        for step in 0..100u64 {
            let now = step * 16;
            let hb = bt_engine_tick(host, now);
            bt_free_buffer(hb);

            let cb = bt_engine_tick(client, now);
            if !cb.ptr.is_null() {
                let slice = unsafe { std::slice::from_raw_parts(cb.ptr, cb.len) };
                let batch: BridgeCommandBatch = decode_raw(slice).unwrap();
                if batch
                    .commands
                    .iter()
                    .any(|c| matches!(c, BridgeCommand::Connected { .. }))
                {
                    connected = true;
                }
                bt_free_buffer(cb);
            }
            if connected {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }

        assert!(connected, "client should connect via FFI");
        let st = bt_engine_get_status(client);
        assert_eq!(st.state, ConnectionState::Connected as u8);
        assert_eq!(st.local_player_id, 2);

        bt_engine_destroy(client);
        bt_engine_destroy(host);
    }
}
