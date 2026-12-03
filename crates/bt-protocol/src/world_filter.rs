/// Determines whether a `PlayerData` field represents shared world progress
/// rather than per-player personal or transient state.
///
/// Keeping this rule set in `bt-protocol` guarantees identical filtering across
/// both Linux and Windows builds and makes it trivially unit-testable.
pub struct WorldFlagFilter;

const PERSONAL_EXACT: &[&str] = &[
    "health",
    "maxHealth",
    "maxHealthBase",
    "prevHealth",
    "healthBlue",
    "damagedBlue",
    "damagedPurple",
    "silk",
    "silkMax",
    "silkRegenMax",
    "geo",
    "atBench",
    "profileID",
    "playTime",
    "permadeathMode",
    "openingCreditsPlayed",
    "CurrentCrestID",
    "nailRange",
    "beamDamage",
    "nailUpgrades",
    "heartPieces",
    "silkParts",
    "silkSpoolParts",
    "isInvincible",
    "disablePause",
    "disableInventory",
    "disableMap",
];

const PERSONAL_PREFIXES: &[&str] = &[
    "respawn",
    "tempRespawn",
    "hazardRespawn",
    "nonLethalRespawn",
    "HeroCorpse",
    "HeroDeath",
    "CurrentCrest",
    "Equipped",
    "equipped",
    "Tool",
    "tool",
    "Charm",
    "charm",
    "Inv",
    "inv",
    "Seen",
    "seen",
    "mapZone",
    "extraRestZone",
    "PreMemory",
    "HasStoredMemory",
    "LastSet",
    "date",
    "version",
    "Revision",
];

const PERSONAL_INT_SUBSTRINGS: &[&str] = &[
    "Shard", "Geo", "Silk", "Health", "Damage", "Slot", "Notch",
];

impl WorldFlagFilter {
    /// Returns `true` if a `PlayerData` boolean field should be synchronized across peers.
    pub fn should_sync_pd_bool(field_name: &str) -> bool {
        if field_name.is_empty() {
            return false;
        }
        !Self::is_personal_or_transient(field_name)
    }

    /// Returns `true` if a `PlayerData` integer field should be synchronized across peers.
    pub fn should_sync_pd_int(field_name: &str) -> bool {
        if field_name.is_empty() || Self::is_personal_or_transient(field_name) {
            return false;
        }
        !PERSONAL_INT_SUBSTRINGS
            .iter()
            .any(|needle| field_name.contains(needle))
    }

    fn is_personal_or_transient(field_name: &str) -> bool {
        if PERSONAL_EXACT.contains(&field_name) {
            return true;
        }
        PERSONAL_PREFIXES
            .iter()
            .any(|prefix| field_name.starts_with(prefix))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn filters_personal_fields_and_allows_world_progress() {
        assert!(!WorldFlagFilter::should_sync_pd_bool("atBench"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("respawnFacingRight"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("equippedCrestSlot"));
        assert!(!WorldFlagFilter::should_sync_pd_int("health"));
        assert!(!WorldFlagFilter::should_sync_pd_int("shellShards"));
        assert!(!WorldFlagFilter::should_sync_pd_int("maxGeo"));

        assert!(WorldFlagFilter::should_sync_pd_bool("defeatedLace1"));
        assert!(WorldFlagFilter::should_sync_pd_bool("openedBellGate"));
        assert!(WorldFlagFilter::should_sync_pd_int("bellwayProgress"));
    }
}
