use serde::{Deserialize, Serialize};

/// Unique player identifier within a room (`0` is reserved for system/unassigned, `1` is the host).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Default, Serialize, Deserialize)]
pub struct PlayerId(pub u32);

impl PlayerId {
    pub const NONE: Self = Self(0);
    pub const HOST: Self = Self(1);

    pub const fn is_valid(self) -> bool {
        self.0 != 0
    }
}

/// Deterministic 32-bit hash of a Unity scene name.
/// Avoids transmitting scene name strings on high-frequency motion packets.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub struct SceneId(pub u32);

impl SceneId {
    pub const NONE: Self = Self(0);

    pub fn from_name(scene_name: &str) -> Self {
        if scene_name.is_empty() {
            return Self::NONE;
        }
        let hash = fnv1a_32(scene_name.as_bytes());
        // Never collide with NONE(0)
        Self(if hash == 0 { 1 } else { hash })
    }
}

/// Deterministic 32-bit network identifier for an enemy or scene entity.
///
/// Unlike brittle `Transform` sibling-index path strings, this ID is derived from
/// `(scene_name, type_or_prefab_name, quantized_spawn_pos, ordinal)`, so adding
/// remote avatars or VFX objects in the scene hierarchy cannot shift entity IDs.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub struct NetEntityId(pub u32);

impl NetEntityId {
    pub const NONE: Self = Self(0);

    /// Compute a stable entity ID from immutable spawn attributes.
    /// Positions are quantized to 0.25 Unity units to tolerate minor float jitter.
    pub fn from_spawn(scene_name: &str, kind_name: &str, spawn_x: f32, spawn_y: f32, ordinal: u16) -> Self {
        let qx = (spawn_x * 4.0).round() as i32;
        let qy = (spawn_y * 4.0).round() as i32;

        let mut h: u32 = 0x811c_9dc5;
        h = fnv1a_update(h, scene_name.as_bytes());
        h = fnv1a_update(h, &[0xff]);
        h = fnv1a_update(h, kind_name.as_bytes());
        h = fnv1a_update(h, &qx.to_le_bytes());
        h = fnv1a_update(h, &qy.to_le_bytes());
        h = fnv1a_update(h, &ordinal.to_le_bytes());

        Self(if h == 0 { 1 } else { h })
    }
}

/// Per-player monotonic ID for pooled VFX instances.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
pub struct VfxInstanceId(pub u32);

fn fnv1a_32(bytes: &[u8]) -> u32 {
    fnv1a_update(0x811c_9dc5, bytes)
}

fn fnv1a_update(mut hash: u32, bytes: &[u8]) -> u32 {
    for &b in bytes {
        hash ^= u32::from(b);
        hash = hash.wrapping_mul(0x0100_0193);
    }
    hash
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scene_id_is_stable_and_nonzero() {
        assert_eq!(SceneId::from_name(""), SceneId::NONE);
        let a = SceneId::from_name("MossGrotto_01");
        let b = SceneId::from_name("MossGrotto_01");
        let c = SceneId::from_name("MossGrotto_02");
        assert_ne!(a, SceneId::NONE);
        assert_eq!(a, b);
        assert_ne!(a, c);
    }

    #[test]
    fn net_entity_id_tolerates_small_float_jitter() {
        let a = NetEntityId::from_spawn("Bellhart_03", "MossCharger", 12.01, -4.49, 0);
        let b = NetEntityId::from_spawn("Bellhart_03", "MossCharger", 12.04, -4.51, 0);
        let c = NetEntityId::from_spawn("Bellhart_03", "MossCharger", 12.01, -4.49, 1);
        assert_eq!(a, b);
        assert_ne!(a, c);
    }
}
