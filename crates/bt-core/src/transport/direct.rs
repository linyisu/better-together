use std::collections::HashMap;
use std::net::{IpAddr, Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket as StdUdpSocket};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use bt_protocol::{
    decode_datagram, decode_reliable_body, encode_datagram, encode_reliable_frame, ChannelKind,
    PlayerId, WireEnvelope, WirePacket, MAX_DATAGRAM_BYTES, MAX_RELIABLE_FRAME_BYTES,
};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream, UdpSocket};
use tokio::runtime::Handle;
use tokio::sync::{mpsc, watch};
use tracing::{debug, info, warn};

use crate::error::CoreError;
use crate::transport::{ConnectionPathKind, PeerHandle, Transport, TransportEvent};

/// Default TCP+UDP port for explicit Direct LAN / IP connections.
pub const DIRECT_LAN_DEFAULT_PORT: u16 = 27102;

/// Default connect timeout for Direct LAN / IP connections.
pub const DIRECT_LAN_CONNECT_TIMEOUT: Duration = Duration::from_secs(6);

const RELIABLE_QUEUE_CAP: usize = 512;
const UNRELIABLE_QUEUE_CAP: usize = 128;
const RTT_UNKNOWN: u32 = u32::MAX;
const HOST_PING_INTERVAL: Duration = Duration::from_secs(2);

/// Internal TCP control frame flag used exclusively by `DirectTcpTransport` to exchange
/// the per-peer UDP authentication token (does not collide with `bt_protocol::codec` flags 0/1).
const FLAG_UDP_TOKEN: u8 = 0xFE;

/// 4-byte magic prefix for Direct LAN UDP datagrams: `[b"BTU1"][u64_le udp_token][postcard WireEnvelope]`.
const UDP_MAGIC: &[u8; 4] = b"BTU1";
const UDP_HEADER_LEN: usize = 12;

struct TcpPeerLink {
    reliable_tx: mpsc::Sender<Vec<u8>>,
    unreliable_tx: mpsc::Sender<Vec<u8>>,
    close_tx: watch::Sender<bool>,
    pending_ping: Arc<Mutex<Option<(u32, Instant)>>>,
    rtt_ms: Arc<AtomicU32>,
    udp_token: Arc<AtomicU64>,
    udp_addr: Arc<Mutex<Option<SocketAddr>>>,
    /// Only becomes `true` after a verified UDP packet has actually been received from this peer
    /// (Client receives Host's UDP ACK; Host receives Client's UDP punch). Until confirmed,
    /// `Unreliable` traffic automatically falls back to TCP so firewalls never black-hole motion!
    udp_confirmed: Arc<AtomicBool>,
}

/// Hybrid Direct LAN transport (`TCP_NODELAY` + same-port UDP fast-path) for explicit
/// LAN / VPN / Tailscale / Port-Forward IP play on a single fixed port (`:27102`).
///
/// - `ChannelKind::Reliable` (handshake, 300KB host saves, world flags, damage, anims) -> TCP.
/// - `ChannelKind::Unreliable` (30Hz player/enemy motion, VFX moves, audio, Ping/Pong) -> UDP datagrams
///   with zero head-of-line blocking under Wi-Fi packet loss, automatically falling back to TCP if UDP
///   is unavailable or blocked by a firewall.
pub struct DirectTcpTransport {
    peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>>,
    udp_socket: Option<Arc<UdpSocket>>,
    events_rx: Mutex<mpsc::UnboundedReceiver<TransportEvent>>,
    shutdown_tx: watch::Sender<bool>,
    closed: AtomicBool,
}

impl DirectTcpTransport {
    /// Start listening for direct TCP + UDP connections on `0.0.0.0:port` (falling back to an
    /// ephemeral port if `port` is already in use on this machine). Returns `(transport, "lan_ip:actual_port")`.
    pub async fn host(rt: Handle, preferred_port: u16) -> Result<(Self, String), CoreError> {
        let primary_addr = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, preferred_port);
        let listener = match TcpListener::bind(primary_addr).await {
            Ok(l) => l,
            Err(_) if preferred_port != 0 => {
                let fallback = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0);
                TcpListener::bind(fallback).await.map_err(|e| {
                    CoreError::Transport(format!("failed to bind direct LAN TCP port: {e}"))
                })?
            }
            Err(e) => {
                return Err(CoreError::Transport(format!(
                    "failed to bind direct LAN TCP port {preferred_port}: {e}"
                )));
            }
        };

        let actual_port = listener
            .local_addr()
            .map_err(|e| CoreError::Transport(format!("failed to query TCP local_addr: {e}")))?
            .port();
        let lan_ip = detect_lan_ipv4();
        let display_addr = format!("{lan_ip}:{actual_port}");

        // Bind companion UDP socket on the exact same port for zero-HoL unreliable motion packets.
        let udp_socket = match UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, actual_port)).await {
            Ok(sock) => {
                info!(port = actual_port, "Direct LAN UDP fast-path bound on same port");
                Some(Arc::new(sock))
            }
            Err(e) => {
                warn!(port = actual_port, "Direct LAN UDP bind failed ({e}); using TCP-only fallback");
                None
            }
        };

        let (events_tx, events_rx) = mpsc::unbounded_channel();
        let (shutdown_tx, mut shutdown_rx) = watch::channel(false);
        let peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let token_to_handle: Arc<Mutex<HashMap<u64, PeerHandle>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let next_handle = Arc::new(AtomicU64::new(1));
        let token_salt = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos() as u64)
            .unwrap_or(0x5A5A_1234_9876_CAFE);

        if let Some(ref sock) = udp_socket {
            spawn_host_udp_reader(
                &rt,
                Arc::clone(sock),
                Arc::clone(&peers),
                Arc::clone(&token_to_handle),
                events_tx.clone(),
                shutdown_tx.subscribe(),
            );
        }

        let accept_peers = Arc::clone(&peers);
        let accept_tokens = Arc::clone(&token_to_handle);
        let accept_events = events_tx.clone();
        let accept_shutdown = shutdown_tx.clone();
        let accept_udp = udp_socket.clone();

        rt.spawn(async move {
            loop {
                tokio::select! {
                    _ = wait_shutdown(&mut shutdown_rx) => break,
                    accepted = listener.accept() => {
                        match accepted {
                            Ok((stream, remote_addr)) => {
                                let _ = stream.set_nodelay(true);
                                let h_raw = next_handle.fetch_add(1, Ordering::Relaxed);
                                let handle = PeerHandle(h_raw);
                                let udp_token = (token_salt.wrapping_mul(6364136223846793005).wrapping_add(h_raw)) | 1;
                                if let Ok(mut map) = accept_tokens.lock() {
                                    map.insert(udp_token, handle);
                                }
                                debug!(?handle, %remote_addr, "accepted direct LAN TCP+UDP peer");
                                spawn_tcp_peer_io(
                                    handle,
                                    true,
                                    udp_token,
                                    None,
                                    accept_udp.clone(),
                                    stream,
                                    Arc::clone(&accept_peers),
                                    Some(Arc::clone(&accept_tokens)),
                                    accept_events.clone(),
                                    accept_shutdown.subscribe(),
                                );
                            }
                            Err(e) => {
                                warn!("direct LAN TCP accept error: {e}");
                                tokio::time::sleep(Duration::from_millis(50)).await;
                            }
                        }
                    }
                }
            }
            info!("direct LAN TCP accept loop exited");
        });

        Ok((
            Self {
                peers,
                udp_socket,
                events_rx: Mutex::new(events_rx),
                shutdown_tx,
                closed: AtomicBool::new(false),
            },
            display_addr,
        ))
    }

    /// Connect directly to a host at `IP` or `IP:Port` (defaults to `default_port` if omitted).
    pub async fn connect(
        target_raw: &str,
        default_port: u16,
        timeout: Duration,
    ) -> Result<Self, CoreError> {
        let normalized = parse_direct_target_with_port(target_raw, default_port)?;
        let stream = match tokio::time::timeout(timeout, TcpStream::connect(&normalized)).await {
            Ok(Ok(s)) => s,
            Ok(Err(e)) => {
                return Err(CoreError::Transport(format!(
                    "无法连接到 {normalized}: {e}"
                )));
            }
            Err(_) => {
                return Err(CoreError::Transport(format!(
                    "直连 {normalized} 超时 ({}s)，请检查 IP、防火墙或确认房主已开房",
                    timeout.as_secs()
                )));
            }
        };

        let _ = stream.set_nodelay(true);
        let host_sock_addr = stream.peer_addr().ok();

        // Bind an ephemeral UDP socket matching the resolved IP family to pair with the TCP host.
        let udp_socket = match host_sock_addr {
            Some(remote) => {
                let bind_addr: SocketAddr = if remote.is_ipv6() {
                    "[::]:0".parse().unwrap()
                } else {
                    "0.0.0.0:0".parse().unwrap()
                };
                UdpSocket::bind(bind_addr).await.ok().map(Arc::new)
            }
            None => None,
        };

        let (events_tx, events_rx) = mpsc::unbounded_channel();
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>> =
            Arc::new(Mutex::new(HashMap::new()));

        spawn_tcp_peer_io(
            PeerHandle::HOST_LINK,
            false,
            0,
            host_sock_addr,
            udp_socket.clone(),
            stream,
            Arc::clone(&peers),
            None,
            events_tx.clone(),
            shutdown_rx,
        );

        if let (Some(ref sock), Some(remote)) = (&udp_socket, host_sock_addr) {
            spawn_client_udp_reader(
                Arc::clone(sock),
                remote,
                Arc::clone(&peers),
                events_tx,
                shutdown_tx.subscribe(),
            );
        }

        Ok(Self {
            peers,
            udp_socket,
            events_rx: Mutex::new(events_rx),
            shutdown_tx,
            closed: AtomicBool::new(false),
        })
    }

    fn try_send_udp(&self, link: &TcpPeerLink, envelope: &WireEnvelope) -> bool {
        if !link.udp_confirmed.load(Ordering::Acquire) {
            return false;
        }
        let Some(ref sock) = self.udp_socket else {
            return false;
        };
        let token = link.udp_token.load(Ordering::Relaxed);
        if token == 0 {
            return false;
        }
        let dst = match link.udp_addr.lock() {
            Ok(g) => *g,
            Err(_) => None,
        };
        let Some(dst_addr) = dst else {
            return false;
        };
        let Ok(payload) = encode_datagram(envelope) else {
            return false;
        };
        let mut pkt = Vec::with_capacity(UDP_HEADER_LEN + payload.len());
        pkt.extend_from_slice(UDP_MAGIC);
        pkt.extend_from_slice(&token.to_le_bytes());
        pkt.extend_from_slice(&payload);

        match sock.try_send_to(&pkt, dst_addr) {
            Ok(_) => true,
            Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                // Unreliable datagram dropped on momentary kernel socket congestion rather than stalling TCP.
                true
            }
            Err(_) => false,
        }
    }
}

impl Transport for DirectTcpTransport {
    fn send_to(
        &self,
        handle: PeerHandle,
        channel: ChannelKind,
        envelope: &WireEnvelope,
    ) -> Result<(), CoreError> {
        let guard = self
            .peers
            .lock()
            .map_err(|_| CoreError::InvalidState("direct tcp peers lock poisoned".into()))?;
        let Some(link) = guard.get(&handle) else {
            return Err(CoreError::Transport(format!(
                "direct peer {handle:?} not connected"
            )));
        };

        let is_ping = matches!(envelope.packet, WirePacket::Ping { .. });
        if let WirePacket::Ping { seq, .. } = envelope.packet {
            if let Ok(mut pending) = link.pending_ping.lock() {
                *pending = Some((seq, Instant::now()));
            }
        }

        // Fast-path: send Unreliable motion/VFX/audio packets (and Ping once UDP is bound)
        // over UDP to completely eliminate TCP head-of-line blocking under Wi-Fi packet loss!
        if (channel == ChannelKind::Unreliable || is_ping) && self.try_send_udp(link, envelope) {
            return Ok(());
        }

        let frame = encode_reliable_frame(envelope)?;
        let tx = match channel {
            ChannelKind::Reliable => &link.reliable_tx,
            ChannelKind::Unreliable => &link.unreliable_tx,
        };

        match tx.try_send(frame) {
            Ok(()) => Ok(()),
            Err(mpsc::error::TrySendError::Full(_)) => {
                if channel == ChannelKind::Unreliable {
                    // Drop best-effort motion/vfx frame under congestion rather than stalling.
                    Ok(())
                } else {
                    Err(CoreError::Transport("direct peer reliable send queue full".into()))
                }
            }
            Err(mpsc::error::TrySendError::Closed(_)) => {
                Err(CoreError::Transport("direct peer writer closed".into()))
            }
        }
    }

    fn disconnect_peer(&self, handle: PeerHandle, _reason: &str) {
        if let Ok(mut guard) = self.peers.lock() {
            if let Some(link) = guard.remove(&handle) {
                let _ = link.close_tx.send(true);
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
        if let Ok(guard) = self.peers.lock() {
            if guard.contains_key(&handle) {
                return ConnectionPathKind::Direct;
            }
        }
        ConnectionPathKind::Unknown
    }

    fn peer_rtt_ms(&self, handle: PeerHandle) -> Option<u32> {
        let guard = self.peers.lock().ok()?;
        let link = guard.get(&handle)?;
        let rtt = link.rtt_ms.load(Ordering::Relaxed);
        (rtt != RTT_UNKNOWN).then_some(rtt)
    }

    fn peer_datagram_confirmed(&self, handle: PeerHandle) -> Option<bool> {
        let guard = self.peers.lock().ok()?;
        let link = guard.get(&handle)?;
        Some(link.udp_confirmed.load(Ordering::Acquire))
    }

    fn shutdown(&self) {
        if self.closed.swap(true, Ordering::AcqRel) {
            return;
        }
        let _ = self.shutdown_tx.send(true);
        if let Ok(mut guard) = self.peers.lock() {
            for (_, link) in guard.drain() {
                let _ = link.close_tx.send(true);
            }
        }
    }
}

impl Drop for DirectTcpTransport {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn encode_udp_token_frame(token: u64) -> Vec<u8> {
    let mut frame = Vec::with_capacity(4 + 9);
    frame.extend_from_slice(&(9u32).to_le_bytes());
    frame.push(FLAG_UDP_TOKEN);
    frame.extend_from_slice(&token.to_le_bytes());
    frame
}

fn build_udp_packet(token: u64, payload: &[u8]) -> Vec<u8> {
    let mut pkt = Vec::with_capacity(UDP_HEADER_LEN + payload.len());
    pkt.extend_from_slice(UDP_MAGIC);
    pkt.extend_from_slice(&token.to_le_bytes());
    pkt.extend_from_slice(payload);
    pkt
}

fn spawn_host_udp_reader(
    rt: &Handle,
    sock: Arc<UdpSocket>,
    peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>>,
    token_to_handle: Arc<Mutex<HashMap<u64, PeerHandle>>>,
    events_tx: mpsc::UnboundedSender<TransportEvent>,
    mut shutdown_rx: watch::Receiver<bool>,
) {
    rt.spawn(async move {
        let mut buf = [0u8; UDP_HEADER_LEN + MAX_DATAGRAM_BYTES + 64];
        loop {
            tokio::select! {
                _ = wait_shutdown(&mut shutdown_rx) => break,
                res = sock.recv_from(&mut buf) => {
                    let Ok((n, src_addr)) = res else { continue };
                    if n < UDP_HEADER_LEN || &buf[0..4] != UDP_MAGIC {
                        continue;
                    }
                    let token = u64::from_le_bytes(buf[4..12].try_into().unwrap());
                    let handle = match token_to_handle.lock() {
                        Ok(map) => map.get(&token).copied(),
                        Err(_) => None,
                    };
                    let Some(handle) = handle else { continue };

                    // Record/update peer's UDP address (learns NAT-mapped port automatically on punch packet!)
                    let (pending_ping, rtt_ms) = {
                        let Ok(guard) = peers.lock() else { continue };
                        let Some(link) = guard.get(&handle) else { continue };
                        if let Ok(mut addr_slot) = link.udp_addr.lock() {
                            if *addr_slot != Some(src_addr) {
                                *addr_slot = Some(src_addr);
                            }
                        }
                        if !link.udp_confirmed.swap(true, Ordering::AcqRel) {
                            info!(?handle, %src_addr, "Direct LAN UDP fast-path confirmed for peer");
                        }
                        (Arc::clone(&link.pending_ping), Arc::clone(&link.rtt_ms))
                    };

                    if n == UDP_HEADER_LEN {
                        // Pure UDP bind/punch packet: reply with 12-byte UDP ACK so Client confirms bidirectional UDP
                        let ack = build_udp_packet(token, &[]);
                        let _ = sock.try_send_to(&ack, src_addr);
                        let _ = events_tx.send(TransportEvent::PeerActivity { handle });
                        continue;
                    }

                    let Ok(envelope) = decode_datagram::<WireEnvelope>(&buf[UDP_HEADER_LEN..n]) else {
                        continue;
                    };

                    match envelope.packet {
                        WirePacket::Ping { seq, client_time_ms } => {
                            let pong = WireEnvelope {
                                sender: PlayerId::NONE,
                                packet: WirePacket::Pong {
                                    seq,
                                    client_time_ms,
                                    server_time_ms: 0,
                                },
                            };
                            if let Ok(payload) = encode_datagram(&pong) {
                                let pkt = build_udp_packet(token, &payload);
                                let _ = sock.try_send_to(&pkt, src_addr);
                            }
                            let _ = events_tx.send(TransportEvent::PeerActivity { handle });
                        }
                        WirePacket::Pong { seq, .. } => {
                            let measured = pending_ping.lock().ok().and_then(|mut g| {
                                if let Some((expected_seq, sent_at)) = *g {
                                    if expected_seq == seq {
                                        *g = None;
                                        return Some(sent_at.elapsed().as_millis().min(u32::MAX as u128) as u32);
                                    }
                                }
                                None
                            });
                            if let Some(ms) = measured {
                                rtt_ms.store(ms, Ordering::Relaxed);
                            }
                            let _ = events_tx.send(TransportEvent::PeerActivity { handle });
                        }
                        _ => {
                            let _ = events_tx.send(TransportEvent::PacketReceived {
                                from: handle,
                                channel: ChannelKind::Unreliable,
                                envelope,
                            });
                        }
                    }
                }
            }
        }
    });
}

fn spawn_client_udp_reader(
    sock: Arc<UdpSocket>,
    host_addr: SocketAddr,
    peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>>,
    events_tx: mpsc::UnboundedSender<TransportEvent>,
    mut shutdown_rx: watch::Receiver<bool>,
) {
    tokio::spawn(async move {
        let mut buf = [0u8; UDP_HEADER_LEN + MAX_DATAGRAM_BYTES + 64];
        loop {
            tokio::select! {
                _ = wait_shutdown(&mut shutdown_rx) => break,
                res = sock.recv_from(&mut buf) => {
                    let Ok((n, src_addr)) = res else { continue };
                    if n < UDP_HEADER_LEN || &buf[0..4] != UDP_MAGIC {
                        continue;
                    }
                    let token = u64::from_le_bytes(buf[4..12].try_into().unwrap());
                    let (expected_token, pending_ping, rtt_ms, udp_confirmed) = {
                        let Ok(guard) = peers.lock() else { continue };
                        let Some(link) = guard.get(&PeerHandle::HOST_LINK) else { continue };
                        (
                            link.udp_token.load(Ordering::Relaxed),
                            Arc::clone(&link.pending_ping),
                            Arc::clone(&link.rtt_ms),
                            Arc::clone(&link.udp_confirmed),
                        )
                    };
                    if expected_token == 0 || token != expected_token {
                        continue;
                    }
                    if !udp_confirmed.swap(true, Ordering::AcqRel) {
                        info!(%src_addr, "Direct LAN UDP fast-path confirmed with host");
                    }
                    if n == UDP_HEADER_LEN {
                        // Host's 12-byte UDP ACK confirming bidirectional UDP reachability
                        let _ = events_tx.send(TransportEvent::PeerActivity { handle: PeerHandle::HOST_LINK });
                        continue;
                    }
                    let Ok(envelope) = decode_datagram::<WireEnvelope>(&buf[UDP_HEADER_LEN..n]) else {
                        continue;
                    };

                    match envelope.packet {
                        WirePacket::Ping { seq, client_time_ms } => {
                            let pong = WireEnvelope {
                                sender: PlayerId::NONE,
                                packet: WirePacket::Pong {
                                    seq,
                                    client_time_ms,
                                    server_time_ms: 0,
                                },
                            };
                            if let Ok(payload) = encode_datagram(&pong) {
                                let pkt = build_udp_packet(token, &payload);
                                let _ = sock.try_send_to(&pkt, if src_addr.port() != 0 { src_addr } else { host_addr });
                            }
                            let _ = events_tx.send(TransportEvent::PeerActivity { handle: PeerHandle::HOST_LINK });
                        }
                        WirePacket::Pong { seq, .. } => {
                            let measured = pending_ping.lock().ok().and_then(|mut g| {
                                if let Some((expected_seq, sent_at)) = *g {
                                    if expected_seq == seq {
                                        *g = None;
                                        return Some(sent_at.elapsed().as_millis().min(u32::MAX as u128) as u32);
                                    }
                                }
                                None
                            });
                            if let Some(ms) = measured {
                                rtt_ms.store(ms, Ordering::Relaxed);
                            }
                            let _ = events_tx.send(TransportEvent::PeerActivity { handle: PeerHandle::HOST_LINK });
                        }
                        _ => {
                            let _ = events_tx.send(TransportEvent::PacketReceived {
                                from: PeerHandle::HOST_LINK,
                                channel: ChannelKind::Unreliable,
                                envelope,
                            });
                        }
                    }
                }
            }
        }
    });
}

#[allow(clippy::too_many_arguments)]
fn spawn_tcp_peer_io(
    handle: PeerHandle,
    is_host_peer: bool,
    initial_udp_token: u64,
    initial_udp_addr: Option<SocketAddr>,
    udp_socket: Option<Arc<UdpSocket>>,
    stream: TcpStream,
    peers: Arc<Mutex<HashMap<PeerHandle, TcpPeerLink>>>,
    token_to_handle: Option<Arc<Mutex<HashMap<u64, PeerHandle>>>>,
    events_tx: mpsc::UnboundedSender<TransportEvent>,
    global_shutdown_rx: watch::Receiver<bool>,
) {
    let (mut reader, mut writer) = stream.into_split();
    let (reliable_tx, mut reliable_rx) = mpsc::channel::<Vec<u8>>(RELIABLE_QUEUE_CAP);
    let (unreliable_tx, mut unreliable_rx) = mpsc::channel::<Vec<u8>>(UNRELIABLE_QUEUE_CAP);
    let (close_tx, close_rx) = watch::channel(false);
    let pending_ping: Arc<Mutex<Option<(u32, Instant)>>> = Arc::new(Mutex::new(None));
    let rtt_ms = Arc::new(AtomicU32::new(RTT_UNKNOWN));
    let udp_token = Arc::new(AtomicU64::new(initial_udp_token));
    let udp_addr = Arc::new(Mutex::new(initial_udp_addr));
    let udp_confirmed = Arc::new(AtomicBool::new(false));

    if is_host_peer && initial_udp_token != 0 && udp_socket.is_some() {
        let _ = reliable_tx.try_send(encode_udp_token_frame(initial_udp_token));
    }

    if let Ok(mut guard) = peers.lock() {
        guard.insert(
            handle,
            TcpPeerLink {
                reliable_tx: reliable_tx.clone(),
                unreliable_tx,
                close_tx: close_tx.clone(),
                pending_ping: Arc::clone(&pending_ping),
                rtt_ms: Arc::clone(&rtt_ms),
                udp_token: Arc::clone(&udp_token),
                udp_addr: Arc::clone(&udp_addr),
                udp_confirmed: Arc::clone(&udp_confirmed),
            },
        );
    }

    let _ = events_tx.send(TransportEvent::PeerConnected { handle });

    // Writer task (strict priority for reliable control/save frames over unreliable TCP fallback frames).
    // On Host-accepted peers, also sends lightweight 2s Pings (via UDP if confirmed, else TCP) so Host HUD shows true RTT.
    let mut w_global_shut = global_shutdown_rx.clone();
    let mut w_peer_shut = close_rx.clone();
    let w_close_tx = close_tx.clone();
    let w_pending_ping = Arc::clone(&pending_ping);
    let w_udp_sock = udp_socket.clone();
    let w_udp_token = Arc::clone(&udp_token);
    let w_udp_addr = Arc::clone(&udp_addr);
    let w_udp_confirmed = Arc::clone(&udp_confirmed);
    tokio::spawn(async move {
        let mut ping_interval = tokio::time::interval(HOST_PING_INTERVAL);
        ping_interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        let mut host_ping_seq: u32 = 0x8000_0000;
        loop {
            tokio::select! {
                biased;
                _ = wait_shutdown(&mut w_global_shut) => break,
                _ = wait_shutdown(&mut w_peer_shut) => {
                    while let Ok(frame) = reliable_rx.try_recv() {
                        if writer.write_all(&frame).await.is_err() {
                            break;
                        }
                    }
                    break;
                }
                maybe_frame = reliable_rx.recv() => {
                    let Some(frame) = maybe_frame else { break };
                    if let Err(e) = writer.write_all(&frame).await {
                        debug!(?handle, "direct TCP reliable write failed: {e}");
                        let _ = w_close_tx.send(true);
                        break;
                    }
                }
                maybe_frame = unreliable_rx.recv() => {
                    let Some(frame) = maybe_frame else { break };
                    if let Err(e) = writer.write_all(&frame).await {
                        debug!(?handle, "direct TCP unreliable write failed: {e}");
                        let _ = w_close_tx.send(true);
                        break;
                    }
                }
                _ = ping_interval.tick(), if is_host_peer => {
                    host_ping_seq = host_ping_seq.wrapping_add(1);
                    let env = WireEnvelope {
                        sender: PlayerId::NONE,
                        packet: WirePacket::Ping {
                            seq: host_ping_seq,
                            client_time_ms: 0,
                        },
                    };
                    if let Ok(mut pending) = w_pending_ping.lock() {
                        *pending = Some((host_ping_seq, Instant::now()));
                    }
                    let mut sent_udp = false;
                    if w_udp_confirmed.load(Ordering::Acquire) {
                        if let Some(ref sock) = w_udp_sock {
                            let tok = w_udp_token.load(Ordering::Relaxed);
                            let dst = w_udp_addr.lock().ok().and_then(|g| *g);
                            if tok != 0 {
                                if let (Some(dst_addr), Ok(payload)) = (dst, encode_datagram(&env)) {
                                    let pkt = build_udp_packet(tok, &payload);
                                    if sock.try_send_to(&pkt, dst_addr).is_ok() {
                                        sent_udp = true;
                                    }
                                }
                            }
                        }
                    }
                    if !sent_udp {
                        if let Ok(frame) = encode_reliable_frame(&env) {
                            if let Err(e) = writer.write_all(&frame).await {
                                debug!(?handle, "direct TCP host ping write failed: {e}");
                                let _ = w_close_tx.send(true);
                                break;
                            }
                        }
                    }
                }
            }
        }
        let _ = writer.shutdown().await;
    });

    // Reader task (owns disconnect notification, receives UDP token on Client, handles TCP Ping/Pong)
    let mut r_global_shut = global_shutdown_rx;
    let mut r_peer_shut = close_rx;
    let r_reliable_tx = reliable_tx;
    let r_pending_ping = pending_ping;
    let r_rtt_ms = rtt_ms;
    let r_udp_sock = udp_socket;
    let r_udp_token = udp_token;
    let r_udp_addr = udp_addr;
    let r_udp_confirmed = udp_confirmed;
    tokio::spawn(async move {
        let mut len_buf = [0u8; 4];
        let disconnect_reason = loop {
            tokio::select! {
                _ = wait_shutdown(&mut r_global_shut) => break "local shutdown".to_string(),
                _ = wait_shutdown(&mut r_peer_shut) => break "connection closed".to_string(),
                res = reader.read_exact(&mut len_buf) => {
                    if let Err(e) = res {
                        break format!("stream closed: {e}");
                    }
                    let body_len = u32::from_le_bytes(len_buf) as usize;
                    if body_len == 0 || body_len > MAX_RELIABLE_FRAME_BYTES {
                        break format!("invalid frame length: {body_len}");
                    }
                    let mut body = vec![0u8; body_len];
                    if let Err(e) = reader.read_exact(&mut body).await {
                        break format!("truncated frame: {e}");
                    }

                    // Internal UDP token exchange frame sent by Host upon accept
                    if body[0] == FLAG_UDP_TOKEN && body.len() == 9 {
                        let tok = u64::from_le_bytes(body[1..9].try_into().unwrap());
                        r_udp_token.store(tok, Ordering::Relaxed);
                        if !is_host_peer && tok != 0 {
                            if let Some(ref sock) = r_udp_sock {
                                let dst = r_udp_addr.lock().ok().and_then(|g| *g);
                                if let Some(dst_addr) = dst {
                                    // Send immediate + retried UDP punch packets until Host replies with a UDP ACK.
                                    // Until confirmed, all Unreliable packets cleanly fall back to TCP!
                                    let punch = build_udp_packet(tok, &[]);
                                    let _ = sock.try_send_to(&punch, dst_addr);
                                    let sock_clone = Arc::clone(sock);
                                    let confirmed_clone = Arc::clone(&r_udp_confirmed);
                                    let mut shut_clone = r_peer_shut.clone();
                                    tokio::spawn(async move {
                                        for delay_ms in [150u64, 400, 900] {
                                            tokio::select! {
                                                _ = wait_shutdown(&mut shut_clone) => return,
                                                _ = tokio::time::sleep(Duration::from_millis(delay_ms)) => {}
                                            }
                                            if confirmed_clone.load(Ordering::Acquire) {
                                                return;
                                            }
                                            let _ = sock_clone.try_send_to(&punch, dst_addr);
                                        }
                                        tokio::select! {
                                            _ = wait_shutdown(&mut shut_clone) => return,
                                            _ = tokio::time::sleep(Duration::from_millis(600)) => {}
                                        }
                                        if !confirmed_clone.load(Ordering::Acquire) {
                                            warn!(
                                                %dst_addr,
                                                "Direct LAN UDP punch unconfirmed (likely blocked by host firewall); staying on TCP fallback"
                                            );
                                        }
                                    });
                                }
                            }
                        }
                        continue;
                    }

                    match decode_reliable_body::<WireEnvelope>(&body) {
                        Ok(envelope) => {
                            match envelope.packet {
                                WirePacket::Ping { seq, client_time_ms } => {
                                    let pong = WireEnvelope {
                                        sender: PlayerId::NONE,
                                        packet: WirePacket::Pong {
                                            seq,
                                            client_time_ms,
                                            server_time_ms: 0,
                                        },
                                    };
                                    if let Ok(frame) = encode_reliable_frame(&pong) {
                                        let _ = r_reliable_tx.try_send(frame);
                                    }
                                    let _ = events_tx.send(TransportEvent::PeerActivity { handle });
                                }
                                WirePacket::Pong { seq, .. } => {
                                    let measured = r_pending_ping.lock().ok().and_then(|mut guard| {
                                        if let Some((expected_seq, sent_at)) = *guard {
                                            if expected_seq == seq {
                                                *guard = None;
                                                return Some(sent_at.elapsed().as_millis().min(u32::MAX as u128) as u32);
                                            }
                                        }
                                        None
                                    });
                                    if let Some(ms) = measured {
                                        r_rtt_ms.store(ms, Ordering::Relaxed);
                                    }
                                    let _ = events_tx.send(TransportEvent::PeerActivity { handle });
                                }
                                _ => {
                                    let _ = events_tx.send(TransportEvent::PacketReceived {
                                        from: handle,
                                        channel: ChannelKind::Reliable,
                                        envelope,
                                    });
                                }
                            }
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
        if let Some(ref tok_map) = token_to_handle {
            let tok = r_udp_token.load(Ordering::Relaxed);
            if tok != 0 {
                if let Ok(mut map) = tok_map.lock() {
                    map.remove(&tok);
                }
            }
        }
        let _ = close_tx.send(true);
        let _ = events_tx.send(TransportEvent::PeerDisconnected {
            handle,
            reason: disconnect_reason,
        });
    });
}

async fn wait_shutdown(rx: &mut watch::Receiver<bool>) {
    if *rx.borrow() {
        return;
    }
    while rx.changed().await.is_ok() {
        if *rx.borrow() {
            return;
        }
    }
}

/// Normalize user-entered direct address strings such as:
/// - `192.168.1.23` -> `192.168.1.23:27102`
/// - `192.168.1.23:28000` -> `192.168.1.23:28000`
/// - `LAN:192.168.1.23:27102` / `lan://192.168.1.23` -> `192.168.1.23:27102`
/// - `localhost` -> `127.0.0.1:27102`
pub fn parse_direct_target(raw: &str) -> Result<String, CoreError> {
    parse_direct_target_with_port(raw, DIRECT_LAN_DEFAULT_PORT)
}

pub fn parse_direct_target_with_port(raw: &str, default_port: u16) -> Result<String, CoreError> {
    let port = if default_port == 0 {
        DIRECT_LAN_DEFAULT_PORT
    } else {
        default_port
    };
    let mut s = raw.trim();
    for prefix in ["LAN:", "lan:", "LAN://", "lan://", "tcp://", "TCP://", "IP:", "ip:"] {
        if let Some(rest) = s.strip_prefix(prefix) {
            s = rest.trim();
            break;
        }
    }
    if s.is_empty() {
        return Err(CoreError::InvalidTicket("局域网 IP 不能为空".into()));
    }
    if s.starts_with("BT1-") || s.starts_with("bt1-") {
        return Err(CoreError::InvalidTicket(
            "这是房码 (BT1-...)，请切换到「房码 / 局域网」模式，或输入主机 IP".into(),
        ));
    }

    if let Ok(sa) = s.parse::<SocketAddr>() {
        return Ok(sa.to_string());
    }
    if let Ok(ip) = s.parse::<IpAddr>() {
        return Ok(SocketAddr::new(ip, port).to_string());
    }
    if s.starts_with('[') && s.ends_with(']') {
        let inner = &s[1..s.len() - 1];
        if let Ok(ip) = inner.parse::<IpAddr>() {
            return Ok(SocketAddr::new(ip, port).to_string());
        }
    }
    if let Some((host, port_str)) = s.rsplit_once(':') {
        if !host.is_empty() && port_str.parse::<u16>().is_ok() {
            return Ok(format!("{host}:{port_str}"));
        }
    }
    if !s.contains(char::is_whitespace) && !s.contains('/') {
        return Ok(format!("{s}:{port}"));
    }

    Err(CoreError::InvalidTicket(format!(
        "无效的局域网地址 '{raw}'（示例：192.168.1.23 或 192.168.1.23:{port}）"
    )))
}

/// Heuristic to detect whether a ticket string is a direct IP/LAN address rather than a `BT1-` ticket.
pub fn looks_like_direct_address(raw: &str) -> bool {
    let s = raw.trim();
    if s.is_empty() || s.starts_with("BT1-") || s.starts_with("bt1-") || s.starts_with("STEAM:") {
        return false;
    }
    if s.starts_with("LAN:")
        || s.starts_with("lan:")
        || s.starts_with("lan://")
        || s.starts_with("tcp://")
        || s.starts_with("IP:")
        || s.starts_with("ip:")
    {
        return true;
    }
    if s.parse::<SocketAddr>().is_ok() || s.parse::<IpAddr>().is_ok() {
        return true;
    }
    if s.eq_ignore_ascii_case("localhost") || s.to_ascii_lowercase().starts_with("localhost:") {
        return true;
    }
    false
}

/// Detect the machine's preferred LAN IPv4 address using the OS routing table (no packets sent).
pub fn detect_lan_ipv4() -> String {
    for probe in ["192.168.1.1:80", "10.0.0.1:80", "172.16.0.1:80", "8.8.8.8:80"] {
        if let Ok(sock) = StdUdpSocket::bind("0.0.0.0:0") {
            if sock.connect(probe).is_ok() {
                if let Ok(SocketAddr::V4(v4)) = sock.local_addr() {
                    let ip = *v4.ip();
                    if !ip.is_loopback() && !ip.is_unspecified() {
                        return ip.to_string();
                    }
                }
            }
        }
    }
    "127.0.0.1".to_string()
}

#[cfg(test)]
mod tests {
    use super::*;
    use bt_protocol::{MotionSnapshot, SceneId};

    #[test]
    fn parses_flexible_direct_targets() {
        assert_eq!(parse_direct_target("192.168.1.23").unwrap(), "192.168.1.23:27102");
        assert_eq!(
            parse_direct_target(" 192.168.1.23:28000 ").unwrap(),
            "192.168.1.23:28000"
        );
        assert_eq!(
            parse_direct_target("LAN:10.0.0.5:27102").unwrap(),
            "10.0.0.5:27102"
        );
        assert_eq!(
            parse_direct_target("localhost").unwrap(),
            "localhost:27102"
        );
        assert!(parse_direct_target("BT1-ABC").is_err());
        assert!(parse_direct_target("").is_err());
    }

    #[test]
    fn direct_lan_udp_fast_path_delivers_unreliable_motion() {
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .unwrap();

        let (host, addr) = rt.block_on(DirectTcpTransport::host(rt.handle().clone(), 0)).unwrap();
        let port = addr.rsplit_once(':').unwrap().1;
        let client = rt
            .block_on(DirectTcpTransport::connect(
                &format!("127.0.0.1:{port}"),
                0,
                Duration::from_secs(3),
            ))
            .unwrap();

        // Wait briefly for TCP UDP-token frame + UDP punch packet to complete
        std::thread::sleep(Duration::from_millis(80));

        let env = WireEnvelope {
            sender: PlayerId(2),
            packet: WirePacket::PlayerMotion {
                scene_id: SceneId::from_name("Shellwood_01b"),
                snapshot: MotionSnapshot {
                    seq: 1,
                    timestamp_ms: 100,
                    x: 11.5,
                    y: 22.5,
                    vx: 1.0,
                    vy: 0.0,
                    scale_x: 1.0,
                },
            },
        };
        client
            .send_to(PeerHandle::HOST_LINK, ChannelKind::Unreliable, &env)
            .unwrap();

        let mut received_udp = false;
        let mut events = Vec::new();
        for _ in 0..40 {
            events.clear();
            host.poll_events(&mut events);
            for ev in &events {
                if let TransportEvent::PacketReceived {
                    channel: ChannelKind::Unreliable,
                    envelope,
                    ..
                } = ev
                {
                    if let WirePacket::PlayerMotion { snapshot, .. } = envelope.packet {
                        if (snapshot.x - 11.5).abs() < 0.01 {
                            received_udp = true;
                        }
                    }
                }
            }
            if received_udp {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert!(received_udp, "expected Unreliable PlayerMotion to arrive over UDP fast-path");

        // Verify bidirectional UDP confirmation flags are true on both ends
        assert!(
            client
                .peers
                .lock()
                .unwrap()
                .get(&PeerHandle::HOST_LINK)
                .unwrap()
                .udp_confirmed
                .load(Ordering::Acquire),
            "expected client udp_confirmed to be true after Host UDP ACK"
        );

        client.shutdown();
        host.shutdown();
    }

    #[test]
    fn direct_lan_falls_back_to_tcp_when_udp_unconfirmed() {
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .unwrap();

        let (host, addr) = rt.block_on(DirectTcpTransport::host(rt.handle().clone(), 0)).unwrap();
        let port = addr.rsplit_once(':').unwrap().1;
        let client = rt
            .block_on(DirectTcpTransport::connect(
                &format!("127.0.0.1:{port}"),
                0,
                Duration::from_secs(3),
            ))
            .unwrap();

        // Wait for initial handshake then simulate UDP being blocked by clearing udp_confirmed on client
        std::thread::sleep(Duration::from_millis(80));
        client
            .peers
            .lock()
            .unwrap()
            .get(&PeerHandle::HOST_LINK)
            .unwrap()
            .udp_confirmed
            .store(false, Ordering::Release);

        let env = WireEnvelope {
            sender: PlayerId(2),
            packet: WirePacket::PlayerMotion {
                scene_id: SceneId::from_name("Shellwood_01b"),
                snapshot: MotionSnapshot {
                    seq: 2,
                    timestamp_ms: 200,
                    x: 42.5,
                    y: 99.5,
                    vx: 0.0,
                    vy: 0.0,
                    scale_x: -1.0,
                },
            },
        };
        client
            .send_to(PeerHandle::HOST_LINK, ChannelKind::Unreliable, &env)
            .unwrap();

        let mut received_tcp_fallback = false;
        let mut events = Vec::new();
        for _ in 0..40 {
            events.clear();
            host.poll_events(&mut events);
            for ev in &events {
                if let TransportEvent::PacketReceived {
                    channel: ChannelKind::Reliable,
                    envelope,
                    ..
                } = ev
                {
                    if let WirePacket::PlayerMotion { snapshot, .. } = envelope.packet {
                        if (snapshot.x - 42.5).abs() < 0.01 {
                            received_tcp_fallback = true;
                        }
                    }
                }
            }
            if received_tcp_fallback {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert!(
            received_tcp_fallback,
            "expected Unreliable PlayerMotion to fall back cleanly to TCP when UDP is unconfirmed"
        );

        client.shutdown();
        host.shutdown();
    }
}
