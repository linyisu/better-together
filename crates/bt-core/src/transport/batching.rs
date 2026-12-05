use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use bt_protocol::{ChannelKind, WireEnvelope, WirePacket};

use super::{ConnectionPathKind, PeerHandle, Transport, TransportEvent};
use crate::error::CoreError;

/// Maximum number of small packets coalesced into one `WirePacket::Batch` datagram.
const MAX_BATCH_ITEMS: usize = 20;
/// Soft payload budget (postcard bytes) for one batch; a new packet that would exceed it starts a
/// second datagram so we never approach the 1200-byte QUIC datagram ceiling.
const MAX_BATCH_BYTES: usize = 1000;
/// `PlayerAnim` is essential-but-small state: keep re-sending it alongside motion for this long so
/// a single lost/late datagram cannot leave a remote avatar sliding in the wrong clip.
/// Receivers de-duplicate by `seq`, so repeats are free.
const ANIM_REPEAT_WINDOW: Duration = Duration::from_millis(250);
/// Minimum spacing between two repeats of the same anim packet.
const ANIM_REPEAT_INTERVAL: Duration = Duration::from_millis(33);

struct Pending {
    items: Vec<(WireEnvelope, usize)>,
    bytes: usize,
}

struct Repeat {
    handle: PeerHandle,
    envelope: WireEnvelope,
    first: Instant,
    last: Instant,
}

#[derive(Default)]
struct Outbox {
    per_peer: HashMap<PeerHandle, Pending>,
    repeats: Vec<Repeat>,
    /// Datagrams actually sent on the wire (batches count as one).
    datagrams_sent: u64,
    /// Individual small packets that were coalesced into those datagrams.
    packets_coalesced: u64,
    /// Test-only record of everything emitted through `emit()`.
    #[cfg(test)]
    recorded: Vec<(PeerHandle, ChannelKind, WireEnvelope)>,
}

/// Transport decorator that coalesces small unreliable packets heading to the same peer within one
/// engine tick into a single `WirePacket::Batch` datagram, and repeats `PlayerAnim` state.
///
/// Everything else (reliable frames, handshake, pings) passes straight through. Call `flush()`
/// once per engine tick after all events for the frame have been queued.
pub struct BatchingTransport {
    inner: Box<dyn Transport>,
    outbox: Arc<Mutex<Outbox>>,
}

impl BatchingTransport {
    pub fn new(inner: Box<dyn Transport>) -> Self {
        Self {
            inner,
            outbox: Arc::new(Mutex::new(Outbox::default())),
        }
    }

    /// Send everything queued for this tick: one datagram per peer (or more if the budget is
    /// exceeded), plus any due anim repeats. Returns the number of datagrams written.
    pub fn flush(&self) -> usize {
        let mut ob = self.outbox.lock().unwrap_or_else(|e| e.into_inner());
        let now = Instant::now();
        let mut due = Vec::new();
        ob.repeats.retain_mut(|r| {
            if now.duration_since(r.first) >= ANIM_REPEAT_WINDOW {
                false
            } else if now.duration_since(r.last) >= ANIM_REPEAT_INTERVAL {
                r.last = now;
                due.push((r.handle, r.envelope.clone()));
                true
            } else {
                true
            }
        });
        for (handle, env) in due {
            queue(&mut ob, handle, env);
        }

        let per_peer = std::mem::take(&mut ob.per_peer);
        let mut sent = 0usize;
        for (handle, pending) in per_peer {
            let mut batch: Vec<WireEnvelope> = Vec::with_capacity(pending.items.len());
            let mut bytes = 0usize;
            for (env, len) in pending.items {
                batch.push(env);
                bytes += len;
                if batch.len() >= MAX_BATCH_ITEMS || bytes >= MAX_BATCH_BYTES {
                    sent += emit(&*self.inner, &mut ob, handle, &mut batch);
                    bytes = 0;
                }
            }
            sent += emit(&*self.inner, &mut ob, handle, &mut batch);
        }
        sent
    }

    /// `(packets coalesced, datagrams emitted)` since construction, for diagnostics.
    pub fn coalescing_stats(&self) -> (u64, u64) {
        let ob = self.outbox.lock().unwrap_or_else(|e| e.into_inner());
        (ob.packets_coalesced, ob.datagrams_sent)
    }
}

fn queue(ob: &mut Outbox, handle: PeerHandle, env: WireEnvelope) {
    let len = bt_protocol::encode_raw(&env.packet).map(|v| v.len()).unwrap_or(0);
    let pending = ob.per_peer.entry(handle).or_insert_with(|| Pending {
        items: Vec::new(),
        bytes: 0,
    });
    pending.bytes += len;
    pending.items.push((env, len));
}

fn emit(
    inner: &dyn Transport,
    ob: &mut Outbox,
    handle: PeerHandle,
    batch: &mut Vec<WireEnvelope>,
) -> usize {
    if batch.is_empty() {
        return 0;
    }
    if batch.len() == 1 {
        let env = batch.remove(0);
        send(inner, ob, handle, env);
        return 1;
    }
    let sender = batch[0].sender;
    let items: Vec<WirePacket> = batch.iter().map(|e| e.packet.clone()).collect();
    batch.clear();
    ob.packets_coalesced += items.len() as u64;
    send(
        inner,
        ob,
        handle,
        WireEnvelope {
            sender,
            packet: WirePacket::Batch(items),
        },
    );
    1
}

fn send(inner: &dyn Transport, ob: &mut Outbox, handle: PeerHandle, env: WireEnvelope) {
    ob.datagrams_sent += 1;
    #[cfg(test)]
    ob.recorded.push((handle, ChannelKind::Unreliable, env.clone()));
    let _ = inner.send_to(handle, ChannelKind::Unreliable, &env);
}

impl Transport for BatchingTransport {
    fn send_to(
        &self,
        handle: PeerHandle,
        channel: ChannelKind,
        envelope: &WireEnvelope,
    ) -> Result<(), CoreError> {
        let small = matches!(
            envelope.packet,
            WirePacket::PlayerMotion { .. }
                | WirePacket::EnemyMotion { .. }
                | WirePacket::VfxMove { .. }
                | WirePacket::PlayerAudio { .. }
                | WirePacket::PlayerMapPos { .. }
                | WirePacket::PlayerAnim { .. }
        );
        if channel != ChannelKind::Unreliable || !small {
            return self.inner.send_to(handle, channel, envelope);
        }
        let mut ob = self.outbox.lock().unwrap_or_else(|e| e.into_inner());
        queue(&mut ob, handle, envelope.clone());
        if let WirePacket::PlayerAnim { .. } = envelope.packet {
            let now = Instant::now();
            ob.repeats.push(Repeat {
                handle,
                envelope: envelope.clone(),
                first: now,
                last: now,
            });
        }
        Ok(())
    }

    fn disconnect_peer(&self, handle: PeerHandle, reason: &str) {
        {
            let mut ob = self.outbox.lock().unwrap_or_else(|e| e.into_inner());
            ob.per_peer.remove(&handle);
            ob.repeats.retain(|r| r.handle != handle);
        }
        self.inner.disconnect_peer(handle, reason);
    }

    fn poll_events(&self, out: &mut Vec<TransportEvent>) {
        self.inner.poll_events(out);
    }

    fn peer_path_kind(&self, handle: PeerHandle) -> ConnectionPathKind {
        self.inner.peer_path_kind(handle)
    }

    fn peer_rtt_ms(&self, handle: PeerHandle) -> Option<u32> {
        self.inner.peer_rtt_ms(handle)
    }

    fn peer_datagram_confirmed(&self, handle: PeerHandle) -> Option<bool> {
        self.inner.peer_datagram_confirmed(handle)
    }

    fn flush(&self) {
        BatchingTransport::flush(self);
    }

    fn batching_stats(&self) -> (u64, u64) {
        self.coalescing_stats()
    }

    fn shutdown(&self) {
        {
            let mut ob = self.outbox.lock().unwrap_or_else(|e| e.into_inner());
            ob.per_peer.clear();
            ob.repeats.clear();
        }
        self.inner.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use bt_protocol::MotionSnapshot;
    use std::sync::Mutex as StdMutex;

    #[derive(Default)]
    struct RecordingTransport {
        sent: StdMutex<Vec<(PeerHandle, ChannelKind, WireEnvelope)>>,
    }

    impl Transport for RecordingTransport {
        fn send_to(
            &self,
            handle: PeerHandle,
            channel: ChannelKind,
            envelope: &WireEnvelope,
        ) -> Result<(), CoreError> {
            self.sent
                .lock()
                .unwrap()
                .push((handle, channel, envelope.clone()));
            Ok(())
        }
        fn disconnect_peer(&self, _handle: PeerHandle, _reason: &str) {}
        fn poll_events(&self, _out: &mut Vec<TransportEvent>) {}
        fn shutdown(&self) {}
    }

    fn motion(seq: u32) -> WirePacket {
        WirePacket::EnemyMotion {
            scene_id: bt_protocol::SceneId(7),
            entity_id: bt_protocol::NetEntityId(seq),
            snapshot: MotionSnapshot {
                seq,
                ..MotionSnapshot::default()
            },
        }
    }

    fn env(packet: WirePacket) -> WireEnvelope {
        WireEnvelope {
            sender: bt_protocol::PlayerId(2),
            packet,
        }
    }

    fn recorded(t: &BatchingTransport) -> Vec<(PeerHandle, ChannelKind, WireEnvelope)> {
        t.outbox.lock().unwrap().recorded.clone()
    }

    #[test]
    fn coalesces_small_unreliable_packets_per_peer_into_one_datagram() {
        let t = BatchingTransport::new(Box::new(RecordingTransport::default()));
        let h = PeerHandle::HOST_LINK;
        for seq in 1..=5u32 {
            t.send_to(h, ChannelKind::Unreliable, &env(motion(seq))).unwrap();
        }
        // Reliable frames bypass the outbox entirely (they go straight to the inner transport).
        t.send_to(h, ChannelKind::Reliable, &env(WirePacket::PlayerMapPos { x: 1.0, y: 2.0 }))
            .unwrap();
        assert!(recorded(&t).is_empty(), "reliable frames are never batched");
        assert_eq!(t.flush(), 1);
        let rec = recorded(&t);
        assert_eq!(rec.len(), 1);
        let WirePacket::Batch(items) = &rec[0].2.packet else {
            panic!("expected a Batch, got {:?}", rec[0].2.packet);
        };
        assert_eq!(items.len(), 5);
        assert_eq!(rec[0].2.sender, bt_protocol::PlayerId(2));
        assert_eq!(t.coalescing_stats(), (5, 1));
        assert_eq!(t.flush(), 0, "nothing left after flush");
    }

    #[test]
    fn single_packet_is_not_wrapped() {
        let t = BatchingTransport::new(Box::new(RecordingTransport::default()));
        t.send_to(PeerHandle::HOST_LINK, ChannelKind::Unreliable, &env(motion(1)))
            .unwrap();
        assert_eq!(t.flush(), 1);
        let rec = recorded(&t);
        assert!(matches!(rec[0].2.packet, WirePacket::EnemyMotion { .. }));
    }

    #[test]
    fn budget_split_creates_multiple_datagrams() {
        let t = BatchingTransport::new(Box::new(RecordingTransport::default()));
        for seq in 1..=45u32 {
            t.send_to(PeerHandle::HOST_LINK, ChannelKind::Unreliable, &env(motion(seq)))
                .unwrap();
        }
        // 45 packets / 20 per batch => 3 datagrams
        assert_eq!(t.flush(), 3);
        let rec = recorded(&t);
        let sizes: Vec<usize> = rec
            .iter()
            .map(|(_, _, e)| match &e.packet {
                WirePacket::Batch(items) => items.len(),
                _ => 1,
            })
            .collect();
        assert_eq!(sizes, vec![20, 20, 5]);
        // Everything round-trips through postcard, i.e. stays well under the 1200-byte limit.
        for (_, _, e) in &rec {
            let bytes = bt_protocol::encode_datagram(e).unwrap();
            assert!(bytes.len() <= 1200, "datagram too large: {}", bytes.len());
        }
    }

    #[test]
    fn anim_is_repeated_for_a_short_window_then_stops() {
        let t = BatchingTransport::new(Box::new(RecordingTransport::default()));
        let h = PeerHandle::HOST_LINK;
        let anim = WirePacket::PlayerAnim {
            scene_id: bt_protocol::SceneId(1),
            seq: 9,
            clip_name: "Dash".into(),
            crest: Default::default(),
            start_frame: 0,
            fps: 0.0,
        };
        t.send_to(h, ChannelKind::Unreliable, &env(anim.clone())).unwrap();
        assert_eq!(t.flush(), 1);
        // Immediate flush: below the 33 ms repeat spacing -> nothing yet.
        assert_eq!(t.flush(), 0);
        std::thread::sleep(Duration::from_millis(60));
        t.send_to(h, ChannelKind::Unreliable, &env(motion(1))).unwrap();
        assert_eq!(t.flush(), 1);
        let rec = recorded(&t);
        let WirePacket::Batch(items) = &rec.last().unwrap().2.packet else {
            panic!("anim repeat should ride along with motion in a batch");
        };
        assert_eq!(items.len(), 2);
        assert!(items.iter().any(|p| matches!(p, WirePacket::PlayerAnim { seq: 9, .. })));
        // After the window expires the repeats stop.
        std::thread::sleep(Duration::from_millis(260));
        assert_eq!(t.flush(), 0);
    }
}
