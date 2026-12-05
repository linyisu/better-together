use bt_protocol::{InterpolatedPose, MotionSnapshot};

const RING_CAPACITY: usize = 32;

/// Ring-buffered cubic Hermite snapshot interpolator for remote players and enemies.
///
/// Tracks remote-to-local clock offset smoothly, rejects out-of-order packets,
/// interpolates smoothly with configurable render delay, performs bounded linear
/// extrapolation during brief packet loss, and snaps immediately on teleports.
#[derive(Debug, Clone)]
pub struct SnapshotInterpolator {
    ring: [MotionSnapshot; RING_CAPACITY],
    count: usize,
    head: usize,
    has_last_seq: bool,
    last_seq: u32,
    clock_initialized: bool,
    /// `local_sec - remote_sec`
    clock_offset_sec: f64,
    pub interpolation_delay_sec: f64,
    pub max_extrapolation_sec: f64,
    pub teleport_distance_sq: f32,
}

impl Default for SnapshotInterpolator {
    fn default() -> Self {
        Self::new(0.06, 0.12, 16.0 * 16.0)
    }
}

impl SnapshotInterpolator {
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
            clock_initialized: false,
            clock_offset_sec: 0.0,
            interpolation_delay_sec,
            max_extrapolation_sec,
            teleport_distance_sq,
        }
    }

    pub fn reset(&mut self) {
        self.count = 0;
        self.head = 0;
        self.has_last_seq = false;
        self.last_seq = 0;
        self.clock_initialized = false;
        self.clock_offset_sec = 0.0;
    }

    pub fn len(&self) -> usize {
        self.count
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    /// Push a newly arrived snapshot with the local monotonic receive timestamp (in seconds).
    pub fn push(&mut self, snapshot: MotionSnapshot, local_now_sec: f64) {
        if self.has_last_seq && !is_newer_seq(snapshot.seq, self.last_seq) {
            return;
        }
        self.has_last_seq = true;
        self.last_seq = snapshot.seq;

        let remote_sec = f64::from(snapshot.timestamp_ms) * 0.001;
        let measured_offset = local_now_sec - remote_sec;
        if !self.clock_initialized {
            self.clock_offset_sec = measured_offset;
            self.clock_initialized = true;
        } else {
            let diff = measured_offset - self.clock_offset_sec;
            if diff.abs() > 0.5 {
                // Hard re-sync on large clock jump / pause
                self.clock_offset_sec = measured_offset;
            } else if diff < 0.0 {
                // A fresher (less-delayed) packet arrived: pull down immediately so a
                // scene-load backlog or TCP burst never locks in 100-200ms of stale render lag.
                if diff < -0.015 {
                    self.clock_offset_sec = measured_offset;
                } else {
                    self.clock_offset_sec += diff * 0.5;
                }
            } else {
                // Delayed/jittered packet: drift upward very slowly so brief stutters
                // don't push the render clock into the past.
                self.clock_offset_sec += diff * 0.015;
            }
        }

        // Write into ring buffer
        let write_idx = (self.head + self.count) % RING_CAPACITY;
        self.ring[write_idx] = snapshot;
        if self.count < RING_CAPACITY {
            self.count += 1;
        } else {
            self.head = (self.head + 1) % RING_CAPACITY;
        }
    }

    /// Sample the smoothed pose at `local_now_sec`.
    pub fn sample(&self, local_now_sec: f64) -> Option<InterpolatedPose> {
        if self.count == 0 {
            return None;
        }
        if self.count == 1 {
            let s = self.get(0);
            return Some(InterpolatedPose {
                x: s.x,
                y: s.y,
                scale_x: s.scale_x,
            });
        }

        let target_remote_sec = local_now_sec - self.clock_offset_sec - self.interpolation_delay_sec;
        let oldest = self.get(0);
        let newest = self.get(self.count - 1);
        let oldest_t = f64::from(oldest.timestamp_ms) * 0.001;
        let newest_t = f64::from(newest.timestamp_ms) * 0.001;

        if target_remote_sec <= oldest_t {
            return Some(InterpolatedPose {
                x: oldest.x,
                y: oldest.y,
                scale_x: oldest.scale_x,
            });
        }

        if target_remote_sec >= newest_t {
            // Bounded extrapolation during short jitter / packet loss
            let dt = (target_remote_sec - newest_t).min(self.max_extrapolation_sec) as f32;
            return Some(InterpolatedPose {
                x: newest.x + newest.vx * dt,
                y: newest.y + newest.vy * dt,
                scale_x: newest.scale_x,
            });
        }

        // Find bracketing snapshots [a, b] where a.t <= target_remote_sec <= b.t
        let mut idx = self.count - 2;
        for i in (0..self.count - 1).rev() {
            let t = f64::from(self.get(i).timestamp_ms) * 0.001;
            if t <= target_remote_sec {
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
            return Some(InterpolatedPose {
                x: b.x,
                y: b.y,
                scale_x: b.scale_x,
            });
        }

        let u = ((target_remote_sec - ta) / span).clamp(0.0, 1.0) as f32;
        let dt = span as f32;
        let x = hermite(a.x, a.vx * dt, b.x, b.vx * dt, u);
        let y = hermite(a.y, a.vy * dt, b.y, b.vy * dt, u);
        let scale_x = if u < 0.5 { a.scale_x } else { b.scale_x };

        Some(InterpolatedPose { x, y, scale_x })
    }

    fn get(&self, logical_index: usize) -> MotionSnapshot {
        self.ring[(self.head + logical_index) % RING_CAPACITY]
    }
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
fn is_newer_seq(candidate: u32, current: u32) -> bool {
    candidate != current && candidate.wrapping_sub(current) < 0x8000_0000
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn interpolates_linear_motion_smoothly() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.1, 100.0);
        interp.push(
            MotionSnapshot {
                seq: 1,
                timestamp_ms: 1000,
                x: 0.0,
                y: 0.0,
                vx: 10.0,
                vy: 0.0,
                scale_x: 1.0,
            },
            10.0,
        );
        interp.push(
            MotionSnapshot {
                seq: 2,
                timestamp_ms: 1100,
                x: 1.0,
                y: 0.0,
                vx: 10.0,
                vy: 0.0,
                scale_x: 1.0,
            },
            10.1,
        );

        // At local 10.10 with 0.05s delay, target remote time is ~1.05s -> x ~ 0.5
        let pose = interp.sample(10.10).unwrap();
        assert!((pose.x - 0.5).abs() < 0.02, "got x={}", pose.x);
    }

    #[test]
    fn rejects_old_out_of_order_packets_and_snaps_on_teleport() {
        let mut interp = SnapshotInterpolator::new(0.05, 0.1, 25.0);
        interp.push(
            MotionSnapshot {
                seq: 10,
                timestamp_ms: 1000,
                x: 0.0,
                y: 0.0,
                vx: 0.0,
                vy: 0.0,
                scale_x: 1.0,
            },
            1.0,
        );
        // Out of order seq=9 ignored
        interp.push(
            MotionSnapshot {
                seq: 9,
                timestamp_ms: 950,
                x: 999.0,
                y: 0.0,
                vx: 0.0,
                vy: 0.0,
                scale_x: 1.0,
            },
            1.01,
        );
        assert_eq!(interp.len(), 1);

        // Teleport beyond threshold (sqrt(25) = 5)
        interp.push(
            MotionSnapshot {
                seq: 11,
                timestamp_ms: 1100,
                x: 50.0,
                y: 0.0,
                vx: 0.0,
                vy: 0.0,
                scale_x: -1.0,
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
            interp.push(
                MotionSnapshot {
                    seq: i + 1,
                    timestamp_ms: 10_000 + i * 33,
                    x: (i as f32) * 1.0,
                    y: 0.0,
                    vx: 30.0,
                    vy: 0.0,
                    scale_x: 1.0,
                },
                50.30,
            );
        }
        // Newest packet is at remote 10.297s (x=9.0). With 0.03s render delay, pose must be ~8.0..9.0, NOT stuck at ~2.0!
        let pose = interp.sample(50.30).unwrap();
        assert!(
            pose.x >= 7.5 && pose.x <= 9.2,
            "expected prompt recovery near newest pose ~8.1, got x={}",
            pose.x
        );
    }
}
