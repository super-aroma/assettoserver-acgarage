using System.Collections.Generic;
using AssettoServer.Utils;
using IniParser;
using IniParser.Model;
using JetBrains.Annotations;

namespace AssettoServer.Server.Configuration;

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class EntryList
{
    [IniSection("CAR")] public IReadOnlyList<Entry> Cars { get; init; } = new List<Entry>();
    
    [UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
    public class Entry
    {
        [IniField("MODEL")] public string Model { get; init; } = "";
        [IniField("SKIN")] public string? Skin { get; init; }
        [IniField("SPECTATOR_MODE")] public int SpectatorMode { get; init; }
        [IniField("BALLAST")] public int Ballast { get; init; }
        [IniField("RESTRICTOR")] public int Restrictor { get; init; }
        [IniField("DRIVERNAME")] public string? DriverName { get; init; }
        [IniField("TEAM")] public string? Team { get; init; }
        [IniField("GUID")] public string Guid { get; init; } = "";
        [IniField("AI")] public AiMode AiMode { get; init; } = AiMode.None;
        /// <summary>ACGarage: driver types this AI slot may get, e.g. "reserved,normal" (AiParams.DriverTypes)</summary>
        [IniField("AI_DRIVER_TYPES")] public string? AiDriverTypes { get; init; }
        /// <summary>ACGarage (Driving.Tiers): car class of the slot, e.g. B</summary>
        [IniField("ACG_TIER")] public string? AcgTier { get; init; }
        /// <summary>ACGarage: police = a player police slot (gold licence or admin)</summary>
        [IniField("ACG_ROLE")] public string? AcgRole { get; init; }
    }
    
    public static EntryList FromFile(string path)
    {
        var parser = new FileIniDataParser();
        IniData data = parser.ReadFile(path);
        return data.DeserializeObject<EntryList>();
    }
}
