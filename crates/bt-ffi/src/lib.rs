use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::Mutex;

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
    /// Snapshot interpolation buffer delay in milliseconds (recommended 40-80).
    pub interpolation_delay_ms: u32,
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
            interpolation_delay_ms: config.interpolation_delay_ms.clamp(10, 500),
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
