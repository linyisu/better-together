use std::collections::HashMap;
use std::net::{Ipv4Addr, SocketAddrV4};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use bt_protocol::{decode_raw, encode_raw, LanAnnouncement, LAN_DISCOVERY_PORT, PROTOCOL_VERSION};
use tokio::net::UdpSocket;
use tokio::runtime::Handle;
use tokio::sync::watch;
use tracing::debug;

const LAN_MAGIC: &[u8; 4] = b"BTSK";
const BROADCAST_INTERVAL: Duration = Duration::from_secs(1);
const ROOM_TTL: Duration = Duration::from_secs(5);

/// Broadcasts the hosted room's `LanAnnouncement` (including its `RoomTicket`) on the LAN.
pub struct LanBroadcaster {
    announcement: Arc<Mutex<LanAnnouncement>>,
    shutdown_tx: watch::Sender<bool>,
}

impl LanBroadcaster {
    pub fn start(rt: &Handle, initial: LanAnnouncement, discovery_port: u16) -> Self {
        let port = if discovery_port == 0 {
            LAN_DISCOVERY_PORT
        } else {
            discovery_port
        };
        let announcement = Arc::new(Mutex::new(initial));
        let (shutdown_tx, mut shutdown_rx) = watch::channel(false);
        let shared = Arc::clone(&announcement);

        rt.spawn(async move {
            let Ok(socket) = UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0)).await else {
                return;
            };
            if socket.set_broadcast(true).is_err() {
                return;
            }
            let dest = SocketAddrV4::new(Ipv4Addr::BROADCAST, port);
            let mut ticker = tokio::time::interval(BROADCAST_INTERVAL);

            loop {
                tokio::select! {
                    _ = shutdown_rx.changed() => break,
                    _ = ticker.tick() => {
                        let payload = {
                            let Ok(guard) = shared.lock() else { continue };
                            encode_lan_packet(&guard)
                        };
                        if let Ok(bytes) = payload {
                            let _ = socket.send_to(&bytes, dest).await;
                        }
                    }
                }
            }
        });

        Self {
            announcement,
            shutdown_tx,
        }
    }

    pub fn update_player_count(&self, count: u8) {
        if let Ok(mut guard) = self.announcement.lock() {
            guard.player_count = count;
        }
    }

    pub fn stop(&self) {
        let _ = self.shutdown_tx.send(true);
    }
}

impl Drop for LanBroadcaster {
    fn drop(&mut self) {
        self.stop();
    }
}

/// Passively scans LAN UDP broadcasts for open Better-Together rooms.
pub struct LanScanner {
    rooms: Arc<Mutex<HashMap<String, (LanAnnouncement, Instant)>>>,
    shutdown_tx: watch::Sender<bool>,
}

impl LanScanner {
    pub fn start(rt: &Handle, discovery_port: u16) -> Self {
        let port = if discovery_port == 0 {
            LAN_DISCOVERY_PORT
        } else {
            discovery_port
        };
        let rooms: Arc<Mutex<HashMap<String, (LanAnnouncement, Instant)>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let (shutdown_tx, mut shutdown_rx) = watch::channel(false);
        let shared = Arc::clone(&rooms);

        rt.spawn(async move {
            let bind_addr = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, port);
            let Ok(socket) = UdpSocket::bind(bind_addr).await else {
                debug!("LAN discovery scanner could not bind UDP :{port}");
                return;
            };
            let mut buf = [0u8; 2048];
            loop {
                tokio::select! {
                    _ = shutdown_rx.changed() => break,
                    res = socket.recv_from(&mut buf) => {
                        let Ok((n, _src)) = res else { continue };
                        if let Some(ann) = decode_lan_packet(&buf[..n]) {
                            if ann.protocol_version == PROTOCOL_VERSION {
                                if let Ok(mut guard) = shared.lock() {
                                    guard.insert(ann.ticket.clone(), (ann, Instant::now()));
                                }
                            }
                        }
                    }
                }
            }
        });

        Self { rooms, shutdown_tx }
    }

    pub fn active_rooms(&self) -> Vec<LanAnnouncement> {
        let now = Instant::now();
        let Ok(mut guard) = self.rooms.lock() else {
            return Vec::new();
        };
        guard.retain(|_, (_, seen)| now.duration_since(*seen) <= ROOM_TTL);
        guard.values().map(|(a, _)| a.clone()).collect()
    }

    pub fn stop(&self) {
        let _ = self.shutdown_tx.send(true);
    }
}

impl Drop for LanScanner {
    fn drop(&mut self) {
        self.stop();
    }
}

fn encode_lan_packet(ann: &LanAnnouncement) -> Result<Vec<u8>, bt_protocol::CodecError> {
    let raw = encode_raw(ann)?;
    let mut out = Vec::with_capacity(LAN_MAGIC.len() + raw.len());
    out.extend_from_slice(LAN_MAGIC);
    out.extend_from_slice(&raw);
    Ok(out)
}

fn decode_lan_packet(bytes: &[u8]) -> Option<LanAnnouncement> {
    let payload = bytes.strip_prefix(LAN_MAGIC)?;
    decode_raw(payload).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lan_packet_roundtrip() {
        let ann = LanAnnouncement {
            protocol_version: PROTOCOL_VERSION,
            room_name: "Hallownest".into(),
            host_name: "Hornet".into(),
            player_count: 1,
            max_players: 4,
            has_pin: false,
            ticket: "BT1-TEST".into(),
        };
        let bytes = encode_lan_packet(&ann).unwrap();
        let decoded = decode_lan_packet(&bytes).unwrap();
        assert_eq!(decoded, ann);
    }
}
