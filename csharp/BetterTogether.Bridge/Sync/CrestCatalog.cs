using System;
using System.Collections.Generic;
using BetterTogether.Native;

namespace BetterTogether.Bridge.Sync
{
    /// <summary>
    /// Single source of truth mapping Silksong `ToolCrest` / `PlayerData.CurrentCrestID` names
    /// to wire `ToolCrestId` values, eliminating duplicated hardcoded switches across sync modules.
    /// </summary>
    internal static class CrestCatalog
    {
        private static readonly Dictionary<string, ToolCrestId> NameToId =
            new Dictionary<string, ToolCrestId>(StringComparer.OrdinalIgnoreCase)
            {
                ["Hunter_v3"] = ToolCrestId.HunterV3,
                ["Hunter_v2"] = ToolCrestId.HunterV2,
                ["Hunter"] = ToolCrestId.Hunter,
                ["Reaper"] = ToolCrestId.Reaper,
                ["Wanderer"] = ToolCrestId.Wanderer,
                ["Warrior"] = ToolCrestId.Warrior,
                ["Witch"] = ToolCrestId.Witch,
                ["Toolmaster"] = ToolCrestId.Toolmaster,
                ["Spell"] = ToolCrestId.Spell,
                ["Cursed"] = ToolCrestId.Cursed,
                ["Cloakless"] = ToolCrestId.Cloakless,
            };

        public static ToolCrestId FromName(string? crestName)
        {
            if (string.IsNullOrEmpty(crestName))
                return ToolCrestId.Unknown;
            return NameToId.TryGetValue(crestName, out ToolCrestId id)
                ? id
                : ToolCrestId.Unknown;
        }
    }
}
