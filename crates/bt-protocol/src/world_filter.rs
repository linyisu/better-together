/// Determines whether a `PlayerData` field represents shared world progress
/// rather than per-player personal, status-ailment, death/cocoon, or transient state.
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
    "silkRegen",
    "silkRegenMax",
    "silkSpecialLevel",
    "IsSilkSpoolBroken",
    "isMaggoted",
    "isCursed",
    "isFrosted",
    "isPoisoned",
    "environmentType",
    "geo",
    "ShellShards",
    "shellShards",
    "atBench",
    "profileID",
    "playTime",
    "permadeathMode",
    "openingCreditsPlayed",
    "CurrentCrestID",
    "PreviousCrestID",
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
    "QuillState",
    "quillState",
];

const PERSONAL_PREFIXES_LOWER: &[&str] = &[
    "respawn",
    "temprespawn",
    "hazardrespawn",
    "nonlethalrespawn",
    "herocorpse",
    "herodeath",
    "currentcrest",
    "previouscrest",
    "equipped",
    "tool",
    "charm",
    "inv",
    "seen",
    "mapzone",
    "extrarestzone",
    "prememory",
    "hasstoredmemory",
    "lastset",
    "date",
    "version",
    "revision",
    "ismaggot",
    "isfrost",
    "iscursed",
    "issilkspool",
    "collectable",
    "relic",
    "quill",
    "purchased",
    "merchantenclave",
];

/// Case-insensitive tokens that mark personal stats, currency, inventory slots, or upgrades.
const PERSONAL_TOKENS_LOWER: &[&str] = &[
    "shard",
    "geo",
    "rosary",
    "silk",
    "health",
    "heartpiece",
    "spool",
    "toolmetal",
    "damage",
    "slot",
    "notch",
    "corpse",
    "cocoon",
    "crest",
    "pouch",
    "toolkit",
    "maggot",
    "cursed",
    "frosted",
];

/// Explicit story/world exceptions that happen to contain one of `PERSONAL_TOKENS_LOWER`
/// (e.g. "silk" in a world boss/door/skill flag) and MUST still synchronize across the team.
const SHARED_WORLD_OVERRIDES_LOWER: &[&str] = &[
    "defeated",
    "unlocked",
    "opened",
    "visited",
    "activated",
    "broken",
    "rescued",
    "bellway",
    "gate",
    "bridge",
    "elevator",
    "lift",
    "lever",
    "shortcut",
    "station",
    "boss",
    "act2",
    "act3",
    "hassilk",
    "boundcrest",
    "extrablueslot",
    "extrayellowslot",
];

impl WorldFlagFilter {
    /// Returns `true` if a `PlayerData` boolean field should be synchronized across peers.
    pub fn should_sync_pd_bool(field_name: &str) -> bool {
        if field_name.is_empty() {
            return false;
        }
        if field_name.starts_with("@item:") {
            return true;
        }
        !Self::is_personal_or_transient(field_name)
    }

    /// Returns `true` if a `PlayerData` integer field should be synchronized across peers.
    pub fn should_sync_pd_int(field_name: &str) -> bool {
        if field_name.is_empty() {
            return false;
        }
        if field_name.starts_with("@item:") {
            return true;
        }
        !Self::is_personal_or_transient(field_name)
    }

    fn is_personal_or_transient(field_name: &str) -> bool {
        if PERSONAL_EXACT.contains(&field_name) {
            return true;
        }

        let lower = field_name.to_ascii_lowercase();
        if PERSONAL_PREFIXES_LOWER
            .iter()
            .any(|prefix| lower.starts_with(prefix))
        {
            // Allow shared extra-slot & crest-upgrader unlocks despite `tool` / `crest` tokens
            if lower == "unlockedextrablueslot" || lower == "unlockedextrayellowslot" {
                return false;
            }
            return true;
        }

        // Personal map/pin ownership (`has...Map`, `hasPin...`, `hasMarker...`) stays per-player
        if (lower.starts_with("has") && lower.ends_with("map"))
            || lower.starts_with("haspin")
            || lower.starts_with("hasmarker")
        {
            return true;
        }

        let has_personal_token = PERSONAL_TOKENS_LOWER
            .iter()
            .any(|token| lower.contains(token));
        if has_personal_token {
            let is_world_override = SHARED_WORLD_OVERRIDES_LOWER
                .iter()
                .any(|kw| lower.contains(kw));
            if !is_world_override {
                return true;
            }
        }

        false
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
        assert!(!WorldFlagFilter::should_sync_pd_bool("IsSilkSpoolBroken"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("isMaggoted"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("isCursed"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("isFrosted"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("hasMossGrottoMap"));

        assert!(!WorldFlagFilter::should_sync_pd_int("health"));
        assert!(!WorldFlagFilter::should_sync_pd_int("shellShards"));
        assert!(!WorldFlagFilter::should_sync_pd_int("maxGeo"));
        assert!(!WorldFlagFilter::should_sync_pd_int("silkSpecialLevel"));
        assert!(!WorldFlagFilter::should_sync_pd_int("silkRegen"));
        assert!(!WorldFlagFilter::should_sync_pd_int("environmentType"));
        assert!(!WorldFlagFilter::should_sync_pd_int("ToolPouchUpgrades"));
        assert!(!WorldFlagFilter::should_sync_pd_int("ToolKitUpgrades"));

        assert!(WorldFlagFilter::should_sync_pd_bool("defeatedLace1"));
        assert!(WorldFlagFilter::should_sync_pd_bool("defeatedSilkBoss"));
        assert!(WorldFlagFilter::should_sync_pd_bool("openedBellGate"));
        assert!(WorldFlagFilter::should_sync_pd_bool("hasSilkCharge"));
        assert!(WorldFlagFilter::should_sync_pd_bool("hasSilkBomb"));
        assert!(WorldFlagFilter::should_sync_pd_bool("hasSilkSpecial"));
        assert!(WorldFlagFilter::should_sync_pd_bool("UnlockedExtraBlueSlot"));
        assert!(WorldFlagFilter::should_sync_pd_bool("@item:tool:Silk Spear"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("purchasedGrindleSimpleKey"));
        assert!(!WorldFlagFilter::should_sync_pd_bool("tookGreymoor17Spool"));
        assert!(WorldFlagFilter::should_sync_pd_int("bellwayProgress"));
    }
}
