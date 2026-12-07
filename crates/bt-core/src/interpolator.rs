use bt_protocol::{InterpolatedPose, MotionSnapshot};

const RING_CAPACITY: usize = 32;
/// Lateness samples kept for jitter estimation (~2 s at 30 Hz).
const JITTER_WINDOW: usize = 64;
/// Clock-offset samples kept for the min-filter (~4 s at 30 Hz).
const OFFSET_WINDOW: usize = 128;
/// No `sample()` call for this long means the renderer itself stalled (scene load, GC hitch).
/// Nothing was drawn in between, so there is no continuity to preserve: re-sync instantly.
const RENDER_STALL_SEC: f64 = 0.100;
/// Freshest packet this far ahead of the render clock => genuine clock jump (suspend/resume,
/// host change); slewing would take seconds, so snap instead.
const HARD_RESYNC_SEC: f64 = 0.5;
/// The render clock may deviate from real time by at most this fraction (0.25 => ≤ 1.25× speed).
const SLEW_RATE: f64 = 0.25;
/// Extra interpolation delay per second of p90 packet lateness.
const DELAY_JITTER_GAIN: f64 = 1.5;
/// Once jitter subsides the delay shrinks by at most this many seconds per second.
const DELAY_FALL_RATE_SEC: f64 = 0.020;
/// Time constant of the output position smoothing that hides extrapolation corrections.
const OUTPUT_SMOOTH_TAU_SEC: f64 = 0.025;
/// Lateness samples are clamped to this magnitude before entering the jitter window.
const MAX_LATENESS_SEC: f32 = 1.0;

/// Per-stream interpolation diagnostics surfaced in the `[PERF]` log line and HUD.
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct InterpStats {
    /// p90 packet lateness over the last ~2 s, in milliseconds.
    pub jitter_ms: f32,
    /// Effective interpolation delay currently in use, in milliseconds.
    pub delay_ms: f32,
    /// Estimated `local - remote` clock offset, in milliseconds.
    pub offset_ms: f32,
    /// The most recent `sample()` had to extrapolate past the newest snapshot.
    pub extrapolating: bool,
    /// Cumulative seconds spent extrapolating.
    pub extrapolated_sec: f64,
    /// Hard re-syncs of the render clock (renderer stall or clock jump).
    pub resyncs: u32,
    /// Packets dropped because their sequence number was not newer than the last accepted one.
    pub stale_dropped: u32,
}

/// Ring-buffered cubic Hermite snapshot interpolator for remote players and enemies.
///
/// Rendering happens *in the past* by `interpolation_delay_sec` so that two snapshots always
/// bracket the render time. Three mechanisms keep the output smooth on jittery links:
///
/// 1. **Clock offset min-filter** – `local - remote` is estimated from the freshest packet seen
///    in a sliding window, never from delayed ones, so a late packet cannot push the render clock
///    backwards (the classic "rubber-band" bug).
/// 2. **Slew-limited render clock** – whatever the target render time is, the clock moves toward
///    it at ≤ 1.25× real time instead of jumping.
/// 3. **Adaptive delay + output smoothing** – the delay grows with measured jitter (p90 lateness)
///    and shrinks slowly; whatever correction is left is blended over ~50 ms.
///
/// Teleports (consecutive snapshots ≥ `teleport_distance_sq` apart) and renderer stalls snap.
#[derive(Debug, Clone)]
pub struct SnapshotInterpolator {
    ring: [MotionSnapshot; RING_CAPACITY],
    count: usize,
    head: usize,
    has_last_seq: bool,
    last_seq: u32,

    // Jitter estimation: lateness of each packet relative to the previous packet's rhythm.
    jitter_window: [f32; JITTER_WINDOW],
    jitter_len: usize,
    jitter_head: usize,
    p90_lateness_sec: f64,
    prev_arrival: Option<(f64, f64)>,

    // Clock offset min-filter over a sliding window of measured offsets.
    offset_window: [f64; OFFSET_WINDOW],
    offset_len: usize,
    offset_head: usize,

    /// Slewed `clock_offset + delay` actually applied by `sample()`.
    render_offset_sec: f64,
    has_clock: bool,
    last_sample_sec: Option<f64>,
    delay_target_sec: f64,

    /// Effective interpolation delay (adaptive when `adaptive_delay` is set).
    pub interpolation_delay_sec: f64,
    pub min_delay_sec: f64,
    pub max_delay_sec: f64,
    pub adaptive_delay: bool,
    pub max_extrapolation_sec: f64,
    pub teleport_distance_sq: f32,
    pub smoothing_tau_sec: f64,

    // Output smoothing state (previous raw pose and previous emitted pose).
    prev_raw: Option<[f32; 2]>,
    out: Option<[f32; 2]>,

    stats: InterpStats,
}

impl Default for SnapshotInterpolator {
    fn default() -> Self {
        Self::new(0.06, 0.12, 16.0 * 16.0)
    }
}

impl SnapshotInterpolator {
    /// Creates an interpolator with a fixed `interpolation_delay_sec`.
    pub fn new(
        interpolation_delay_sec: f64,
        max_extrapolation_sec: f64,
        teleport_distance_sq: f32,
    ) -> Self {
        Self {
            ring: [MotionSnapshot::default(); RING_CAPACITY],
            count: 0,
            head: 0,
            has_last_seq: false,
            last_seq: 0,
            jitter_window: [0.0; JITTER_WINDOW],
            jitter_len: 0,
            jitter_head: 0,
            p90_lateness_sec: 0.0,
            prev_arrival: None,
            offset_window: [0.0; OFFSET_WINDOW],
            offset_len: 0,
            offset_head: 0,
            render_offset_sec: interpolation_delay_sec,
            has_clock: false,
            last_sample_sec: None,
            delay_target_sec: interpolation_delay_sec,
            interpolation_delay_sec,
            min_delay_sec: interpolation_delay_sec,
            max_delay_sec: interpolation_delay_sec,
            adaptive_delay: false,
            max_extrapolation_sec,
            teleport_distance_sq,
            smoothing_tau_sec: OUTPUT_SMOOTH_TAU_SEC,
            prev_raw: None,
            out: None,
            stats: InterpStats::default(),
        }
    }

    /// Enables adaptive delay: the delay floats between `min_sec` and `max_sec` with jitter.
    /// When `min_sec < interpolation_delay_sec` the current delay is kept until jitter subsides.
    pub fn with_adaptive_delay(mut self, min_sec: f64, max_sec: f64) -> Self {
        self.adaptive_delay = true;
        self.min_delay_sec = min_sec.min(max_sec);
        self.max_delay_sec = max_sec.max(min_sec);
        self.interpolation_delay_sec = self.interpolation_delay_sec.clamp(min_sec, max_sec);
        self.delay_target_sec = self.interpolation_delay_sec;
        self.render_offset_sec = self.render_offset_sec.max(self.interpolation_delay_sec);
        self
    }

    /// Clears all buffered snapshots and clock state (scene change / teleport / peer reset).
    pub fn reset(&mut self) {
        self.count = 0;
        self.head = 0;
        self.has_last_seq = false;
        self.last_seq = 0;
        self.jitter_len = 0;
        self.jitter_head = 0;
        self.p90_lateness_sec = 0.0;
        self.prev_arrival = None;
        self.offset_len = 0;
        self.offset_head = 0;
        self.has_clock = false;
        self.last_sample_sec = None;
        self.render_offset_sec = self.interpolation_delay_sec;
        self.delay_target_sec = self.interpolation_delay_sec;
        self.prev_raw = None;
        self.out = None;
    }

    pub fn len(&self) -> usize {
        self.count
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    pub fn stats(&self) -> InterpStats {
        let mut s = self.stats;
        s.jitter_ms = (self.p90_lateness_sec * 1000.0) as f32;
        s.delay_ms = (self.interpolation_delay_sec * 1000.0) as f32;
        if self.has_clock {
            s.offset_ms = ((self.render_offset_sec - self.interpolation_delay_sec) * 1000.0) as f32;
        }
        s
    }

    /// Push a newly arrived snapshot with the local monotonic receive timestamp (in seconds).
    pub fn push(&mut self, snapshot: MotionSnapshot, local_now_sec: f64) {
        if self.has_last_seq && !is_newer_seq(snapshot.seq, self.last_seq) {
            self.stats.stale_dropped += 1;
            return;
        }
        self.has_last_seq = true;
        self.last_seq = snapshot.seq;

        let remote_sec = f64::from(snapshot.timestamp_ms) * 0.001;
        let measured_offset = local_now_sec - remote_sec;

        // 1. Jitter: how late is this packet relative to the previous packet's rhythm?
        if let Some((prev_local, prev_remote)) = self.prev_arrival {
            let expected_local = prev_local + (remote_sec - prev_remote);
            let lateness = ((local_now_sec - expected_local) as f32)
                .clamp(-MAX_LATENESS_SEC, MAX_LATENESS_SEC);
            self.jitter_window[self.jitter_head] = lateness;
            self.jitter_head = (self.jitter_head + 1) % JITTER_WINDOW;
            self.jitter_len = (self.jitter_len + 1).min(JITTER_WINDOW);
        }
        self.prev_arrival = Some((local_now_sec, remote_sec));
        self.p90_lateness_sec = f64::from(self.jitter_percentile(90));

        // 2. Delay headroom rises immediately with jitter; the render-clock slew below turns the
        //    change into a brief slow-motion instead of a backward jump.
        let headroom = if self.adaptive_delay {
            DELAY_JITTER_GAIN * self.p90_lateness_sec
        } else {
            0.0
        };
        self.delay_target_sec = (self.min_delay_sec + headroom).clamp(self.min_delay_sec, self.max_delay_sec);
        if self.delay_target_sec > self.interpolation_delay_sec {
            self.interpolation_delay_sec = self.delay_target_sec;
        }

        // 3. Clock offset: track the freshest packet in the window, never a delayed one.
        self.offset_window[self.offset_head] = measured_offset;
        self.offset_head = (self.offset_head + 1) % OFFSET_WINDOW;
        self.offset_len = (self.offset_len + 1).min(OFFSET_WINDOW);
        let target_offset = self.offset_min();
        let current_offset = self.render_offset_sec - self.interpolation_delay_sec;

        let renderer_stalled = self
            .last_sample_sec
            .is_none_or(|t| local_now_sec - t > RENDER_STALL_SEC);
        let clock_jump = target_offset < current_offset - HARD_RESYNC_SEC
            || target_offset > current_offset + HARD_RESYNC_SEC;
        if !self.has_clock || renderer_stalled || clock_jump {
            self.render_offset_sec = target_offset + self.interpolation_delay_sec;
            self.has_clock = true;
            self.prev_raw = None;
            self.out = None;
            self.stats.resyncs += 1;
        }

        // 4. Write into ring buffer
        let write_idx = (self.head + self.count) % RING_CAPACITY;
        self.ring[write_idx] = snapshot;
        if self.count < RING_CAPACITY {
            self.count += 1;
        } else {
            self.head = (self.head + 1) % RING_CAPACITY;
        }
    }

    /// Sample the smoothed pose at `local_now_sec`.
    pub fn sample(&mut self, local_now_sec: f64) -> Option<InterpolatedPose> {
        if self.count == 0 {
            return None;
        }
        let dt = self
            .last_sample_sec
            .map_or(0.0, |t| (local_now_sec - t).clamp(0.0, 0.1));
        self.last_sample_sec = Some(local_now_sec);

        // Delay shrinks slowly once jitter subsides.
        if self.delay_target_sec < self.interpolation_delay_sec {
            self.interpolation_delay_sec = (self.interpolation_delay_sec - DELAY_FALL_RATE_SEC * dt)
                .max(self.delay_target_sec);
        }

        // Slew the render clock toward (freshest offset + delay) at ≤ (1 + SLEW_RATE)× speed.
        if self.has_clock {
            let target_render_offset = self.offset_min() + self.interpolation_delay_sec;
            let max_step = SLEW_RATE * dt;
            self.render_offset_sec += (target_render_offset - self.render_offset_sec).clamp(-max_step, max_step);
        }

        let raw: [f32; 2];
        let scale_x: f32;
        if self.count == 1 {
            let s = self.get(0);
            raw = [s.x, s.y];
            scale_x = s.scale_x;
            self.stats.extrapolating = false;
        } else {
            let target_remote_sec = local_now_sec - self.render_offset_sec;
            let oldest = self.get(0);
            let newest = self.get(self.count - 1);
            let oldest_t = f64::from(oldest.timestamp_ms) * 0.001;
            let newest_t = f64::from(newest.timestamp_ms) * 0.001;

            if target_remote_sec <= oldest_t {
                raw = [oldest.x, oldest.y];
                scale_x = oldest.scale_x;
                self.stats.extrapolating = false;
            } else if target_remote_sec >= newest_t {
                // Bounded extrapolation during short jitter / packet loss.
                // Guard against stale/frozen rigidbody velocities (e.g. peer paused mid-air or pressed
                // against floor/wall): if the last two authoritative snapshots had ~0 displacement along
                // an axis while velocity kept the same sign, suppress extrapolation along that axis.
                let prev = self.get(self.count - 2);
                let prev_t = f64::from(prev.timestamp_ms) * 0.001;
                let stationary_span = newest_t - prev_t >= 0.010;
                let vx = if stationary_span
                    && (newest.x - prev.x).abs() <= 1e-3
                    && newest.vx * prev.vx >= 0.0
                {
                    0.0
                } else {
                    newest.vx
                };
                let vy = if stationary_span
                    && (newest.y - prev.y).abs() <= 1e-3
                    && newest.vy * prev.vy >= 0.0
                {
                    0.0
                } else {
                    newest.vy
                };
                let ext = (target_remote_sec - newest_t).min(self.max_extrapolation_sec) as f32;
                raw = [newest.x + vx * ext, newest.y + vy * ext];
                scale_x = newest.scale_x;
                self.stats.extrapolating = true;
                self.stats.extrapolated_sec += dt;
            } else {
                self.stats.extrapolating = false;
                // Find bracketing snapshots [a, b] where a.t <= target_remote_sec <= b.t
                let mut idx = self.count - 2;
                for i in (0..self.count - 1).rev() {
                    if f64::from(self.get(i).timestamp_ms) * 0.001 <= target_remote_sec {
                        idx = i;
                        break;
                    }
                }

                let a = self.get(idx);
                let b = self.get(idx + 1);
                let ta = f64::from(a.timestamp_ms) * 0.001;
                let tb = f64::from(b.timestamp_ms) * 0.001;
                let span = tb - ta;

                // Snap immediately on large teleports or degenerate timestamps
                let dx = b.x - a.x;
                let dy = b.y - a.y;
                if span <= 1e-5 || (dx * dx + dy * dy) >= self.teleport_distance_sq {
                    raw = [b.x, b.y];
                    scale_x = b.scale_x;
                } else {
                    let u = ((target_remote_sec - ta) / span).clamp(0.0, 1.0) as f32;
                    let dt_span = span as f32;
                    raw = [
                        clamped_hermite(a.x, a.vx * dt_span, b.x, b.vx * dt_span, u),
                        clamped_hermite(a.y, a.vy * dt_span, b.y, b.vy * dt_span, u),
                    ];
                    scale_x = if u < 0.5 { a.scale_x } else { b.scale_x };
                }
            }
        }
        // Output smoothing: blend corrections (extrapolation error, backlog catch-up) over ~τ
        // instead of snapping frame-to-frame. Genuine teleports still snap.
        let teleport = self
            .prev_raw
            .is_some_and(|p| dist2(p, raw) >= self.teleport_distance_sq);
        self.prev_raw = Some(raw);
        if teleport || self.out.is_none() {
            self.out = Some(raw);
        } else if dt > 0.0 {
            let mut o = self.out.unwrap_or(raw);
            let alpha = 1.0 - (-(dt / self.smoothing_tau_sec)).exp() as f32;
            o[0] += (raw[0] - o[0]) * alpha;
            o[1] += (raw[1] - o[1]) * alpha;
            if dist2(o, raw) < 1e-6 {
                o = raw;
            }
            self.out = Some(o);
        }

        let out = self.out.unwrap_or(raw);
        Some(InterpolatedPose {
            x: out[0],
            y: out[1],
            scale_x,
        })
    }

    fn get(&self, logical_index: usize) -> MotionSnapshot {
        self.ring[(self.head + logical_index) % RING_CAPACITY]
    }

    fn jitter_percentile(&self, pct: usize) -> f32 {
        if self.jitter_len == 0 {
            return 0.0;
        }
        let mut buf = [0f32; JITTER_WINDOW];
        for i in 0..self.jitter_len {
            buf[i] = self.jitter_window[(self.jitter_head + JITTER_WINDOW - self.jitter_len + i) % JITTER_WINDOW];
        }
        buf[..self.jitter_len].sort_unstable_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let idx = ((self.jitter_len - 1) * pct / 100).min(self.jitter_len - 1);
        buf[idx].max(0.0)
    }

    fn offset_min(&self) -> f64 {
        let mut min = f64::INFINITY;
        for i in 0..self.offset_len {
            let v = self.offset_window[i];
            if v < min {
                min = v;
            }
        }
        if self.offset_len == 0 {
            0.0
        } else {
            min
        }
    }
}

fn dist2(a: [f32; 2], b: [f32; 2]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    dx * dx + dy * dy
}

/// Cubic Hermite spline with stationary-endpoint tangent suppression.
///
/// When `p0 == p1` (or `|p1 - p0| <= 1e-4`) yet both tangents point in the same direction
/// (`m0 * m1 >= 0`, e.g. frozen `Rigidbody2D.linearVelocity` while paused or pressed into
/// terrain), a raw Hermite spline oscillates forwards and backwards like a spring across `[0, 1]`.
/// Zeroing consistent tangents on stationary spans eliminates the spring bounce while preserving
/// genuine jump-apex parabolic arcs (`m0 > 0, m1 < 0`).
fn clamped_hermite(p0: f32, mut m0: f32, p1: f32, mut m1: f32, u: f32) -> f32 {
    let delta = p1 - p0;
    if delta.abs() <= 1e-4 && m0 * m1 >= 0.0 {
        m0 = 0.0;
        m1 = 0.0;
    }
    hermite(p0, m0, p1, m1, u)
}

/// Cubic Hermite spline between `(p0, m0)` and `(p1, m1)` at parameter `u in [0, 1]`.
fn hermite(p0: f32, m0: f32, p1: f32, m1: f32, u: f32) -> f32 {
    let u2 = u * u;
    let u3 = u2 * u;
    let h00 = 2.0 * u3 - 3.0 * u2 + 1.0;
    let h10 = u3 - 2.0 * u2 + u;
    let h01 = -2.0 * u3 + 3.0 * u2;
    let h11 = u3 - u2;
    h00 * p0 + h10 * m0 + h01 * p1 + h11 * m1
}

/// Sequence comparison resilient to 32-bit wrap-around.
pub fn is_newer_seq(candidate: u32, current: u32) -> bool {
    candidate != current && candidate.wrapping_sub(current) < 0x8000_0000
}

#[cfg(test)]
mod tests {
    use super::*;

    fn snap(seq: u32, ts_ms: u32, x: f32, vx: f32) -> MotionSnapshot {
        MotionSnapshot {
            seq,
            timestamp_ms: ts_ms,
            x,
            y: 0.0,
            vx,
            vy: 0.0,
            scale_x: 1.0,
        }
    }

    #[test]
    fn paused_peer_with_stale_velocity_never_bounces() {
        let mut interp = SnapshotInterpolator::new(0.06, 0.12, 256.0);
        // Simulate a paused peer at y = 20.0 still reporting frozen downward velocity vy = -16.0
        for i in 0..20u32 {
            let t = 1.0 + i as f64 * 0.033;
            interp.push(
                MotionSnapshot {
                    seq: i + 1,
                    timestamp_ms: (t * 1000.0) as u32,
                    x: 12.0,
                    y: 20.0,
                    vx: 0.0,
                    vy: -16.0,
                    scale_x: 1.0,
                },
                t + 0.005,
            );
            // Sample across both interpolation and brief extrapolation windows
            for sub in 0..4 {
                let sample_t = t + 0.005 + sub as f64 * 0.015;
                if let Some(pose) = interp.sample(sample_t) {
                    if i >= 1 {
                        assert!(
                            (pose.y - 20.0).abs() < 1e-3,
                            "stationary peer bounced to y={} at i={}, sub={}",
                            pose.y,
                            i,
                            sub
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn interpolates_linear_motion_smoothly() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.1, 100.0);
        interp.push(snap(1, 1000, 0.0, 10.0), 10.0);
        interp.push(snap(2, 1100, 1.0, 10.0), 10.1);

        // At local 10.10 with 0.05s delay, target remote time is ~1.05s -> x ~ 0.5
        let pose = interp.sample(10.10).unwrap();
        assert!((pose.x - 0.5).abs() < 0.02, "got x={}", pose.x);
    }

    #[test]
    fn rejects_old_out_of_order_packets_and_snaps_on_teleport() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.1, 25.0);
        interp.push(snap(10, 1000, 0.0, 0.0), 1.0);
        // Out of order seq=9 ignored
        interp.push(snap(9, 950, 999.0, 0.0), 1.01);
        assert_eq!(interp.len(), 1);
        assert_eq!(interp.stats().stale_dropped, 1);

        // Teleport beyond threshold (sqrt(25) = 5)
        interp.push(
            MotionSnapshot {
                scale_x: -1.0,
                ..snap(11, 1100, 50.0, 0.0)
            },
            1.1,
        );
        let pose = interp.sample(1.10).unwrap();
        assert_eq!(pose.x, 50.0);
        assert_eq!(pose.scale_x, -1.0);
    }

    #[test]
    fn recovers_immediately_from_scene_load_burst_backlog() {
        let mut interp = SnapshotInterpolator::new(0.03, 0.1, 256.0);
        // Simulate 10 packets queued over 300ms during Guest's scene load, all drained in one tick at t=50.30
        for i in 0..10u32 {
            interp.push(snap(i + 1, 10_000 + i * 33, i as f32, 30.0), 50.30);
        }
        // Newest packet is at remote 10.297s (x=9.0). With 0.03s render delay, pose must be ~8.0..9.0, NOT stuck at ~2.0!
        let pose = interp.sample(50.30).unwrap();
        assert!(
            pose.x >= 7.5 && pose.x <= 9.2,
            "expected prompt recovery near newest pose ~8.1, got x={}",
            pose.x
        );
    }

    /// 30 Hz stream at 10 units/s with 5 ms one-way delay. Packets 41..47 (200 ms of remote
    /// time) are held back by a head-of-line stall and delivered in one burst while the renderer
    /// keeps running. The render clock must never move backwards, the avatar must not teleport,
    /// and it must resume interpolating as soon as live data continues.
    #[test]
    fn late_packet_burst_does_not_rubber_band() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.12, 256.0);
        // Warm up: packets 1..41 on time (remote = (i-1) * 33 ms, local = remote + 5 ms)
        for i in 1..=41u32 {
            let t = (i - 1) as f64 * 0.033;
            interp.push(snap(i, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), t + 0.005);
            interp.sample(t + 0.009);
        }
        let mut prev = interp.sample(1.339).unwrap().x;
        let mut max_step = 0f32;
        let mut extrap_frames = 0usize;
        let mut extrap_frames_after_burst = 0usize;
        let mut max_extrap_frame = 0f64;
        let mut next_live = 49u32;
        for f in 1..=150 {
            let now = 1.339 + f as f64 * (1.0 / 120.0);
            if f == 30 {
                // ~250 ms after the last on-time packet, the 7 held-back packets arrive at once.
                for i in 42..=48u32 {
                    let t = (i - 1) as f64 * 0.033;
                    interp.push(snap(i, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), now);
                }
            }
            // Live stream resumes: packet 49 (remote 1.584) lands at local 1.589, then every 33 ms.
            while (next_live as f64 - 1.0) * 0.033 + 0.005 <= now {
                let t = (next_live - 1) as f64 * 0.033;
                interp.push(snap(next_live, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), t + 0.005);
                next_live += 1;
            }
            let x = interp.sample(now).unwrap().x;
            assert!(x >= prev - 1e-3, "render clock moved backwards: {prev} -> {x} at frame {f}");
            max_step = max_step.max(x - prev);
            prev = x;
            if interp.stats().extrapolating {
                extrap_frames += 1;
                if f > 30 {
                    extrap_frames_after_burst += 1;
                }
                max_extrap_frame = max_extrap_frame.max(f as f64);
            }
        }
        // Steady state at 120 fps moves ~0.083 units/frame; the catch-up after the burst may be
        // faster but must be a quick ease (a snap from the 120 ms extrapolation cap would be
        // ~0.8 units in one frame).
        assert!(max_step < 0.6, "unexpected jump of {max_step} units in a single frame");
        assert!(
            extrap_frames_after_burst <= 2,
            "still extrapolating {extrap_frames_after_burst} frames after the burst (last at frame {max_extrap_frame})"
        );
        assert!(extrap_frames >= 10, "sanity: the stall should have caused some extrapolation");
        let s = interp.stats();
        assert_eq!(s.resyncs, 1, "only the initial clock sync; no hard re-sync on a network burst");
        assert_eq!(s.stale_dropped, 0, "burst packets must be accepted, not dropped as stale");
        // A single spike among ~64 samples is below the p90 jitter estimate by design: isolated
        // stalls are absorbed by bounded extrapolation + output smoothing, while the adaptive
        // delay only pays the "later avatar" price when jitter is sustained (see
        // `adaptive_delay_grows_with_jitter_and_shrinks_slowly`).
        assert!(s.jitter_ms < 20.0, "one isolated spike must not inflate the jitter estimate");
    }

    #[test]
    fn renderer_stall_resyncs_instantly() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.12, 256.0);
        for i in 0..40u32 {
            let t = i as f64 * 0.033;
            interp.push(snap(i + 1, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), t + 0.005);
            interp.sample(t + 0.009);
        }
        // 300 ms local freeze, then the backlog (10 packets) drains at once
        for i in 40..50u32 {
            let t = i as f64 * 0.033;
            interp.push(snap(i + 1, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), 1.339 + 0.300);
        }
        let pose = interp.sample(1.639).unwrap();
        // Render time should be newest (1.617) - 0.05 = 1.567 -> x ~ 15.67, not the pre-stall ~13
        assert!(pose.x > 15.0 && pose.x < 16.2, "expected immediate catch-up, got x={}", pose.x);
        assert!(interp.stats().resyncs >= 1);
    }

    #[test]
    fn adaptive_delay_grows_with_jitter_and_shrinks_slowly() {
        let base = 0.03;
        let mut interp = SnapshotInterpolator::new(base, 0.12, 256.0).with_adaptive_delay(base, 0.25);
        // Every 3rd packet is 100 ms late -> p90 lateness >= 100 ms -> delay grows immediately.
        for i in 0..90u32 {
            let t = i as f64 * 0.033;
            let local = t + 0.005 + if i % 3 == 2 { 0.100 } else { 0.0 };
            interp.push(snap(i + 1, (t * 1000.0) as u32, (t * 10.0) as f32, 10.0), local);
            interp.sample(local);
        }
        assert!(
            interp.interpolation_delay_sec >= 0.03 + 1.5 * 0.09,
            "delay should grow with jitter, got {}",
            interp.interpolation_delay_sec
        );
        assert!(interp.interpolation_delay_sec <= 0.25);

        // 3 s of clean packets: the jitter window drains and the delay must fall, but no faster
        // than 20 ms/s.
        let d0 = interp.interpolation_delay_sec;
        for i in 90..180u32 {
            let remote = i as f64 * 0.033;
            let now = remote + 0.005;
            interp.push(snap(i + 1, (remote * 1000.0) as u32, (remote * 10.0) as f32, 10.0), now);
            interp.sample(now);
        }
        let d1 = interp.interpolation_delay_sec;
        assert!(d1 < d0, "delay should shrink on a clean link: {d0} -> {d1}");
        assert!(d0 - d1 <= 0.020 * 3.0 + 1e-6, "delay fell faster than 20 ms/s: {d0} -> {d1}");
        assert!(d0 - d1 >= 0.015, "delay should have fallen noticeably over 3 clean seconds: {d0} -> {d1}");
    }
}
