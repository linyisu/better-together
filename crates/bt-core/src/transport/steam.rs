use std::sync::{Arc, Mutex};

use bt_protocol::{
    decode_raw, encode_raw, ChannelKind, SteamOutboundBatch, SteamOutboundFrame, WireEnvelope,
};

use crate::error::CoreError;
use crate::transport::{ConnectionPathKind, PeerHandle, Transport, TransportEvent};

/// Shared lock-protected queues bridging Silksong's process-owned `Steamworks.NET`
/// (`SteamNetworkingMessages` / Valve SDR) with `bt-core`'s unified `Transport` trait.
///
/// Using a channel bridge avoids calling `SteamAPI_Init` a second time inside the Rust
/// cdylib (which would conflict with Silksong's own `SteamOnlineSubsystem`).
#[derive(Default)]
pub struct SteamTransportBridge {
    inbound: Mutex<Vec<TransportEvent>>,
    outbound: Mutex<Vec<SteamOutboundFrame>>,
    /// For Client sessions, maps `PeerHandle::HOST_LINK` to the Host's 64-bit SteamID.
    host_steam_id: Mutex<Option<u64>>,
}

impl SteamTransportBridge {
    pub fn new(host_steam_id: Option<u64>) -> Arc<Self> {
        Arc::new(Self {
            inbound: Mutex::new(Vec::with_capacity(64)),
            outbound: Mutex::new(Vec::with_capacity(64)),
            host_steam_id: Mutex::new(host_steam_id),
        })
    }

    fn resolve_inbound_handle(&self, peer_steam_id: u64) -> PeerHandle {
        if let Ok(guard) = self.host_steam_id.lock() {
            if let Some(host_id) = *guard {
                if peer_steam_id == host_id || peer_steam_id == 0 {
                    return PeerHandle::HOST_LINK;
                }
            }
        }
        PeerHandle(peer_steam_id)
    }

    fn resolve_outbound_steam_id(&self, handle: PeerHandle) -> Option<u64> {
        if handle == PeerHandle::HOST_LINK {
            if let Ok(guard) = self.host_steam_id.lock() {
                if let Some(host_id) = *guard {
                    return Some(host_id);
                }
            }
        }
        if handle.0 == 0 {
            None
        } else {
            Some(handle.0)
        }
    }

    pub fn push_peer_connected(&self, peer_steam_id: u64) {
        let handle = self.resolve_inbound_handle(peer_steam_id);
        if let Ok(mut q) = self.inbound.lock() {
            q.push(TransportEvent::PeerConnected { handle });
        }
    }

    pub fn push_peer_disconnected(&self, peer_steam_id: u64, reason: String) {
        let handle = self.resolve_inbound_handle(peer_steam_id);
        if let Ok(mut q) = self.inbound.lock() {
            q.push(TransportEvent::PeerDisconnected { handle, reason });
        }
    }

    pub fn push_raw_packet(
        &self,
        peer_steam_id: u64,
        reliable: bool,
        payload: &[u8],
    ) -> Result<(), CoreError> {
        let envelope: WireEnvelope = decode_raw(payload)?;
        let handle = self.resolve_inbound_handle(peer_steam_id);
        let channel = if reliable {
            ChannelKind::Reliable
        } else {
            ChannelKind::Unreliable
        };
        if let Ok(mut q) = self.inbound.lock() {
            q.push(TransportEvent::PacketReceived {
                from: handle,
                channel,
                envelope,
            });
        }
        Ok(())
    }

    pub fn drain_outbound(&self) -> SteamOutboundBatch {
        let frames = if let Ok(mut q) = self.outbound.lock() {
            std::mem::take(&mut *q)
        } else {
            Vec::new()
        };
        SteamOutboundBatch { frames }
    }
}

/// `Transport` implementation backed by Steam Networking Sockets / Valve SDR via C# Steamworks.NET.
pub struct SteamBridgeTransport {
    bridge: Arc<SteamTransportBridge>,
}

impl SteamBridgeTransport {
    pub fn new(bridge: Arc<SteamTransportBridge>) -> Self {
        Self { bridge }
    }
}

impl Transport for SteamBridgeTransport {
    fn send_to(
        &self,
        handle: PeerHandle,
        channel: ChannelKind,
        envelope: &WireEnvelope,
    ) -> Result<(), CoreError> {
        let Some(peer_steam_id) = self.bridge.resolve_outbound_steam_id(handle) else {
            return Err(CoreError::Transport(
                "steam peer handle has no SteamID mapping".into(),
            ));
        };
        let payload = encode_raw(envelope)?;
        let reliable = matches!(channel, ChannelKind::Reliable);
        if let Ok(mut q) = self.bridge.outbound.lock() {
            q.push(SteamOutboundFrame {
                peer_steam_id,
                reliable,
                payload,
            });
        }
        Ok(())
    }

    fn disconnect_peer(&self, handle: PeerHandle, reason: &str) {
        if let Ok(mut q) = self.bridge.inbound.lock() {
            q.push(TransportEvent::PeerDisconnected {
                handle,
                reason: reason.to_string(),
            });
        }
    }

    fn poll_events(&self, out: &mut Vec<TransportEvent>) {
        if let Ok(mut q) = self.bridge.inbound.lock() {
            out.append(&mut *q);
        }
    }

    fn peer_path_kind(&self, _handle: PeerHandle) -> ConnectionPathKind {
        // Valve SDR relay / Steam P2P
        ConnectionPathKind::Relay
    }

    fn shutdown(&self) {
        if let Ok(mut q) = self.bridge.inbound.lock() {
            q.clear();
        }
        if let Ok(mut q) = self.bridge.outbound.lock() {
            q.clear();
        }
    }
}
