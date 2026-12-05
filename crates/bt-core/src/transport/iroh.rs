use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use bt_protocol::{
    decode_datagram, decode_reliable_body, encode_datagram, encode_reliable_frame, ChannelKind,
    WireEnvelope, ALPN, MAX_RELIABLE_FRAME_BYTES,
};
use bytes::Bytes;
use iroh::endpoint::{presets, Connection};
use iroh::Endpoint;
use tokio::runtime::Handle;
use tokio::sync::{mpsc, watch};
use tracing::{debug, info, warn};

use crate::error::CoreError;
use crate::ticket::RoomTicket;
use crate::transport::{ConnectionPathKind, PeerHandle, Transport, TransportEvent};

/// Configuration for the `iroh` QUIC P2P transport.
#[derive(Debug, Clone)]
pub struct IrohConfig {
    /// Enable n0 relay + DNS/Pkarr discovery for internet NAT traversal (`presets::N0`).
    /// Set to `false` for pure local/LAN/offline testing (`presets::Minimal`).
    pub use_relay: bool,
    /// Maximum time to wait for the endpoint to obtain a home relay URL before returning the ticket.
    pub online_wait_timeout: Duration,
    /// Maximum time to wait for QUIC connection establishment when dialing a Host.
    pub connect_timeout: Duration,
}

impl Default for IrohConfig {
    fn default() -> Self {
        Self {
            use_relay: true,
            online_wait_timeout: Duration::from_secs(2),
            connect_timeout: Duration::from_secs(12),
        }
    }
}

struct PeerLink {
    conn: Connection,
    reliable_tx: mpsc::UnboundedSender<Vec<u8>>,
}

/// Production `iroh` 1.6 QUIC P2P transport supporting both Host (accepting N peers)
/// and Client (dialing the Host via `RoomTicket`).
pub struct IrohTransport {
    rt: Handle,
    endpoint: Endpoint,
    peers: Arc<Mutex<HashMap<PeerHandle, PeerLink>>>,
    events_rx: Mutex<mpsc::UnboundedReceiver<TransportEvent>>,
    shutdown_tx: watch::Sender<bool>,
    closed: AtomicBool,
}

impl IrohTransport {
    /// Start hosting a P2P room and return `(transport, room_ticket)`.
    pub async fn host(
        rt: Handle,
        room_name: String,
        room_pin: String,
        config: IrohConfig,
    ) -> Result<(Self, RoomTicket), CoreError> {
        let endpoint = bind_endpoint(config.use_relay, true).await?;
        if config.use_relay {
            let _ = tokio::time::timeout(config.online_wait_timeout, endpoint.online()).await;
        }

        let addr = endpoint.addr();
        let ticket = RoomTicket::new(addr, room_name, room_pin);

        let (events_tx, events_rx) = mpsc::unbounded_channel();
        let (shutdown_tx, mut shutdown_rx) = watch::channel(false);
        let peers: Arc<Mutex<HashMap<PeerHandle, PeerLink>>> = Arc::new(Mutex::new(HashMap::new()));
        let next_handle = Arc::new(AtomicU64::new(1));

        let accept_ep = endpoint.clone();
        let accept_peers = Arc::clone(&peers);
        let accept_events = events_tx.clone();
        let accept_shutdown = shutdown_tx.clone();

        rt.spawn(async move {
            loop {
                tokio::select! {
                    _ = shutdown_rx.changed() => {
                        break;
                    }
                    incoming = accept_ep.accept() => {
                        let Some(incoming) = incoming else {
                            break;
                        };
                        let peers_map = Arc::clone(&accept_peers);
                        let ev_tx = accept_events.clone();
                        let peer_shutdown = accept_shutdown.subscribe();
                        let handle = PeerHandle(next_handle.fetch_add(1, Ordering::Relaxed));

                        tokio::spawn(async move {
                            match incoming.await {
                                Ok(conn) => {
                                    debug!(?handle, remote = %conn.remote_id(), "accepted QUIC connection");
                                    match conn.accept_bi().await {
                                        Ok((send, recv)) => {
                                            spawn_peer_io(
                                                handle,
                                                conn,
                                                send,
                                                recv,
                                                peers_map,
                                                ev_tx,
                                                peer_shutdown,
                                            );
                                        }
                                        Err(e) => {
                                            warn!(?handle, "failed to accept reliable bi-stream: {e}");
                                            conn.close(1u32.into(), b"bi-stream-error");
                                        }
                                    }
                                }
                                Err(e) => {
                                    warn!(?handle, "incoming QUIC handshake failed: {e}");
                                }
                            }
                        });
                    }
                }
            }
            info!("iroh host accept loop exited");
        });

        Ok((
            Self {
                rt,
                endpoint,
                peers,
                events_rx: Mutex::new(events_rx),
                shutdown_tx,
                closed: AtomicBool::new(false),
            },
            ticket,
        ))
    }

    /// Connect as a joining client to the Host identified by `ticket`.
    pub async fn connect(
        rt: Handle,
        ticket: &RoomTicket,
        config: IrohConfig,
    ) -> Result<Self, CoreError> {
        let endpoint = bind_endpoint(config.use_relay, false).await?;
        if config.use_relay {
            let _ = tokio::time::timeout(config.online_wait_timeout, endpoint.online()).await;
        }

        let conn = match tokio::time::timeout(
            config.connect_timeout,
            endpoint.connect(ticket.addr.clone(), ALPN),
        )
        .await
        {
            Ok(Ok(conn)) => conn,
            Ok(Err(e)) => {
                endpoint.close().await;
                return Err(CoreError::Transport(format!("iroh connect failed: {e}")));
            }
            Err(_) => {
                endpoint.close().await;
                return Err(CoreError::Transport(format!(
                    "连接超时 ({}s)，请检查房码是否有效或网络/中继状态",
                    config.connect_timeout.as_secs()
                )));
            }
        };

        let (send, recv) = match tokio::time::timeout(Duration::from_secs(5), conn.open_bi()).await
        {
            Ok(Ok(pair)) => pair,
            Ok(Err(e)) => {
                conn.close(1u32.into(), b"open-bi-failed");
                endpoint.close().await;
                return Err(CoreError::Transport(format!(
                    "open reliable stream failed: {e}"
                )));
            }
            Err(_) => {
                conn.close(1u32.into(), b"open-bi-timeout");
                endpoint.close().await;
                return Err(CoreError::Transport("reliable stream open timed out".into()));
            }
        };

        let (events_tx, events_rx) = mpsc::unbounded_channel();
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let peers: Arc<Mutex<HashMap<PeerHandle, PeerLink>>> = Arc::new(Mutex::new(HashMap::new()));

        spawn_peer_io(
            PeerHandle::HOST_LINK,
            conn,
            send,
            recv,
            Arc::clone(&peers),
            events_tx,
            shutdown_rx,
        );

        Ok(Self {
            rt,
            endpoint,
            peers,
            events_rx: Mutex::new(events_rx),
            shutdown_tx,
            closed: AtomicBool::new(false),
        })
    }

    pub fn endpoint_id(&self) -> iroh::EndpointId {
        self.endpoint.id()
    }
}

impl Transport for IrohTransport {
    fn send_to(
        &self,
        handle: PeerHandle,
        channel: ChannelKind,
        envelope: &WireEnvelope,
    ) -> Result<(), CoreError> {
        // Encode/compress outside the peers lock so large frames (e.g. HostSaveData) don't block other peers.
        match channel {
            ChannelKind::Reliable => {
                let frame = encode_reliable_frame(envelope)?;
                let guard = self
                    .peers
                    .lock()
                    .map_err(|_| CoreError::InvalidState("peers lock poisoned".into()))?;
                let Some(link) = guard.get(&handle) else {
                    return Err(CoreError::Transport(format!("peer {handle:?} not connected")));
                };
                link.reliable_tx
                    .send(frame)
                    .map_err(|_| CoreError::Transport("reliable writer channel closed".into()))?;
            }
            ChannelKind::Unreliable => {
                let datagram = encode_datagram(envelope)?;
                let guard = self
                    .peers
                    .lock()
                    .map_err(|_| CoreError::InvalidState("peers lock poisoned".into()))?;
                let Some(link) = guard.get(&handle) else {
                    return Err(CoreError::Transport(format!("peer {handle:?} not connected")));
                };
                if let Err(e) = link.conn.send_datagram(Bytes::from(datagram)) {
                    debug!(?handle, "datagram drop/error: {e}");
                }
            }
        }
        Ok(())
    }

    fn disconnect_peer(&self, handle: PeerHandle, reason: &str) {
        if let Ok(mut guard) = self.peers.lock() {
            if let Some(link) = guard.remove(&handle) {
                link.conn.close(0u32.into(), reason.as_bytes());
            }
        }
    }

    fn poll_events(&self, out: &mut Vec<TransportEvent>) {
        if let Ok(mut rx) = self.events_rx.lock() {
            while let Ok(ev) = rx.try_recv() {
                out.push(ev);
            }
        }
    }

    fn peer_path_kind(&self, handle: PeerHandle) -> ConnectionPathKind {
        let Ok(guard) = self.peers.lock() else {
            return ConnectionPathKind::Unknown;
        };
        let Some(link) = guard.get(&handle) else {
            return ConnectionPathKind::Unknown;
        };
        let paths = link.conn.paths();
        if let Some(selected) = paths.iter().find(|p| p.is_selected()) {
            return if selected.is_ip() {
                ConnectionPathKind::Direct
            } else if selected.is_relay() {
                ConnectionPathKind::Relay
            } else {
                ConnectionPathKind::Unknown
            };
        }
        let has_ip = paths.iter().any(|p| p.is_ip());
        let has_relay = paths.iter().any(|p| p.is_relay());
        match (has_ip, has_relay) {
            (true, true) => ConnectionPathKind::Mixed,
            (true, false) => ConnectionPathKind::Direct,
            (false, true) => ConnectionPathKind::Relay,
            (false, false) => ConnectionPathKind::Unknown,
        }
    }

    fn peer_rtt_ms(&self, handle: PeerHandle) -> Option<u32> {
        let guard = self.peers.lock().ok()?;
        let link = guard.get(&handle)?;
        let paths = link.conn.paths();
        let selected = paths
            .iter()
            .find(|p| p.is_selected())
            .or_else(|| paths.iter().next())?;
        Some(selected.rtt().as_millis().min(u32::MAX as u128) as u32)
    }

    fn shutdown(&self) {
        if self.closed.swap(true, Ordering::AcqRel) {
            return;
        }
        let _ = self.shutdown_tx.send(true);
        if let Ok(mut guard) = self.peers.lock() {
            for (_, link) in guard.drain() {
                link.conn.close(0u32.into(), b"shutdown");
            }
        }
        let ep = self.endpoint.clone();
        self.rt.spawn(async move {
            ep.close().await;
        });
    }
}

impl Drop for IrohTransport {
    fn drop(&mut self) {
        self.shutdown();
    }
}

async fn bind_endpoint(use_relay: bool, accept_alpn: bool) -> Result<Endpoint, CoreError> {
    let alpns = if accept_alpn {
        vec![ALPN.to_vec()]
    } else {
        Vec::new()
    };

    let ep = if use_relay {
        Endpoint::builder(presets::N0)
            .alpns(alpns)
            .bind()
            .await
            .map_err(|e| CoreError::Transport(format!("iroh N0 bind failed: {e}")))?
    } else {
        Endpoint::builder(presets::Minimal)
            .alpns(alpns)
            .bind()
            .await
            .map_err(|e| CoreError::Transport(format!("iroh Minimal bind failed: {e}")))?
    };

    Ok(ep)
}

fn spawn_peer_io(
    handle: PeerHandle,
    conn: Connection,
    mut send_stream: iroh::endpoint::SendStream,
    mut recv_stream: iroh::endpoint::RecvStream,
    peers: Arc<Mutex<HashMap<PeerHandle, PeerLink>>>,
    events_tx: mpsc::UnboundedSender<TransportEvent>,
    shutdown_rx: watch::Receiver<bool>,
) {
    let (reliable_tx, mut reliable_rx) = mpsc::unbounded_channel::<Vec<u8>>();

    if let Ok(mut guard) = peers.lock() {
        guard.insert(
            handle,
            PeerLink {
                conn: conn.clone(),
                reliable_tx,
            },
        );
    }

    let _ = events_tx.send(TransportEvent::PeerConnected { handle });

    // 1. Reliable writer task
    let mut writer_shutdown = shutdown_rx.clone();
    tokio::spawn(async move {
        loop {
            tokio::select! {
                _ = writer_shutdown.changed() => break,
                maybe_frame = reliable_rx.recv() => {
                    let Some(frame) = maybe_frame else { break };
                    if let Err(e) = send_stream.write_all(&frame).await {
                        debug!(?handle, "reliable write failed: {e}");
                        break;
                    }
                }
            }
        }
        let _ = send_stream.finish();
    });

    // 2. Datagram reader task (unreliable high-frequency motion/vfx)
    let dgram_conn = conn.clone();
    let dgram_events = events_tx.clone();
    let mut dgram_shutdown = shutdown_rx.clone();
    tokio::spawn(async move {
        loop {
            tokio::select! {
                _ = dgram_shutdown.changed() => break,
                res = dgram_conn.read_datagram() => {
                    match res {
                        Ok(bytes) => {
                            match decode_datagram::<WireEnvelope>(&bytes) {
                                Ok(envelope) => {
                                    let _ = dgram_events.send(TransportEvent::PacketReceived {
                                        from: handle,
                                        channel: ChannelKind::Unreliable,
                                        envelope,
                                    });
                                }
                                Err(e) => {
                                    debug!(?handle, "malformed datagram dropped: {e}");
                                }
                            }
                        }
                        Err(_) => break,
                    }
                }
            }
        }
    });

    // 3. Reliable reader task (owns connection disconnect notification)
    let mut reader_shutdown = shutdown_rx;
    tokio::spawn(async move {
        let mut len_buf = [0u8; 4];
        let disconnect_reason = loop {
            tokio::select! {
                _ = reader_shutdown.changed() => {
                    break "local shutdown".to_string();
                }
                res = recv_stream.read_exact(&mut len_buf) => {
                    if let Err(e) = res {
                        break format!("stream closed: {e}");
                    }
                    let body_len = u32::from_le_bytes(len_buf) as usize;
                    if body_len == 0 || body_len > MAX_RELIABLE_FRAME_BYTES {
                        break format!("invalid frame length: {body_len}");
                    }
                    let mut body = vec![0u8; body_len];
                    if let Err(e) = recv_stream.read_exact(&mut body).await {
                        break format!("truncated frame: {e}");
                    }
                    match decode_reliable_body::<WireEnvelope>(&body) {
                        Ok(envelope) => {
                            let _ = events_tx.send(TransportEvent::PacketReceived {
                                from: handle,
                                channel: ChannelKind::Reliable,
                                envelope,
                            });
                        }
                        Err(e) => {
                            break format!("protocol decode error: {e}");
                        }
                    }
                }
            }
        };

        if let Ok(mut guard) = peers.lock() {
            guard.remove(&handle);
        }
        conn.close(0u32.into(), disconnect_reason.as_bytes());
        let _ = events_tx.send(TransportEvent::PeerDisconnected {
            handle,
            reason: disconnect_reason,
        });
    });
}
