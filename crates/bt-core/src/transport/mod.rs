pub mod batching;
pub mod direct;
pub mod iroh;
pub mod lan;
pub mod steam;

pub use batching::BatchingTransport;

use bt_protocol::{ChannelKind, WireEnvelope};

use crate::error::CoreError;

/// Transport backend selector (shared across Rust core & C# UI).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum TransportBackendKind {
    /// Cross-platform QUIC P2P via `iroh` (NAT hole-punching + Relay fallback + LAN).
    IrohP2p = 0,
    /// Steam Networking Sockets (Phase 2: Steam friends & Valve SDR relay).
    SteamSockets = 1,
    /// Explicit Direct LAN / IP TCP transport (zero relay, fixed port 27102).
    DirectLan = 2,
}

/// Active transport path type exposed to UI / telemetry ("Direct 18ms" vs "Relay 65ms").
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
#[repr(u8)]
pub enum ConnectionPathKind {
    #[default]
    Unknown = 0,
    /// Direct IP / LAN / NAT hole-punched P2P path.
    Direct = 1,
    /// Encrypted relay fallback path.
    Relay = 2,
    /// Both direct and relay paths currently open.
    Mixed = 3,
}

/// Transport-layer connection identifier (mapped to `PlayerId` after handshake).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct PeerHandle(pub u64);

impl PeerHandle {
    /// Synthetic handle representing the remote host on a client transport.
    pub const HOST_LINK: Self = Self(1);
}

/// Events emitted asynchronously by any `Transport` implementation toward `CoopEngine`.
#[derive(Debug)]
pub enum TransportEvent {
    PeerConnected {
        handle: PeerHandle,
    },
    PeerDisconnected {
        handle: PeerHandle,
        reason: String,
    },
    PacketReceived {
        from: PeerHandle,
        channel: ChannelKind,
        envelope: WireEnvelope,
    },
    /// Lightweight liveness signal (e.g. Ping answered directly inside Tokio transport).
    PeerActivity {
        handle: PeerHandle,
    },
}

/// Unified abstraction implemented by all P2P transport backends (`iroh`, future `SteamSockets`).
pub trait Transport: Send + Sync {
    /// Send an envelope to a specific connected peer handle over the chosen channel.
    fn send_to(
        &self,
        handle: PeerHandle,
        channel: ChannelKind,
        envelope: &WireEnvelope,
    ) -> Result<(), CoreError>;

    /// Close a specific peer connection (used by Host to kick or reject a peer).
    fn disconnect_peer(&self, handle: PeerHandle, reason: &str);

    /// Non-blocking drain of all pending transport events into `out`.
    fn poll_events(&self, out: &mut Vec<TransportEvent>);

    /// Inspect whether a peer connection is currently direct P2P or relayed.
    fn peer_path_kind(&self, _handle: PeerHandle) -> ConnectionPathKind {
        ConnectionPathKind::Unknown
    }

    /// Inspect transport-level smoothed RTT in milliseconds if available.
    fn peer_rtt_ms(&self, _handle: PeerHandle) -> Option<u32> {
        None
    }

    /// For transports with a best-effort datagram path that may silently fall back to the
    /// reliable stream (Direct LAN UDP -> TCP), reports whether datagrams are confirmed in use.
    /// `None` means the backend has no such distinction.
    fn peer_datagram_confirmed(&self, _handle: PeerHandle) -> Option<bool> {
        None
    }

    /// Emit any per-tick coalesced datagrams. No-op for transports that do not batch.
    fn flush(&self) {}

    /// `(packets coalesced, datagrams emitted)` for batching transports; `(0, 0)` otherwise.
    fn batching_stats(&self) -> (u64, u64) {
        (0, 0)
    }

    /// Gracefully terminate all active connections, background tasks, and sockets.
    fn shutdown(&self);
}
