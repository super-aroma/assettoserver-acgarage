using System.Collections.Generic;
using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace AssettoServer.Server.Configuration;

public enum NaviTeleportMode
{
    Off,
    /// <summary>To the landmarks of the list only</summary>
    Landmarks,
    /// <summary>Landmarks and any point of the map (never on an official server)</summary>
    Free
}

/// <summary>ACGarage: the in-game car navigation (map, routes, voice guidance) for any server of this edition</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviParams
{
    [YamlMember(Description = "Car navigation for the players: the road map of the AI splines, routes and the guidance list (/acg/navi/...). Routes need AI splines (EnableAi), the in-game window EnableClientMessages")]
    public bool Enabled { get; set; } = false;
    [YamlMember(Description = "Teleport from the navi: Off, Landmarks (the landmark list only) or Free (any point of the map, not on official servers)")]
    public NaviTeleportMode Teleport { get; set; } = NaviTeleportMode.Off;
    [YamlMember(Description = "Teleport rules: the car must stand for 3 s, not be in a police stop or a police slot, TeleportAfterContactSeconds after the last contact and TeleportCooldownSeconds after the last teleport. Always on an official server")]
    public bool TeleportRules { get; set; } = true;
    public int TeleportCooldownSeconds { get; set; } = 300;
    public int TeleportAfterContactSeconds { get; set; } = 60;
    [YamlMember(Description = "Other players on the map")]
    public bool ShowPlayers { get; set; } = false;
    [YamlMember(Description = "Internet radio in the navi window")]
    public bool Radio { get; set; } = true;
    [YamlMember(Description = "Radio stations offered to the players: Name and Url of a stream")]
    public List<NaviRadioStation> RadioStations { get; set; } = [];
    [YamlMember(Description = "Voice pack, empty = built-in")]
    public string VoicePack { get; set; } = "";
    [YamlMember(Description = "Address the voice pack is loaded from, empty = this server")]
    public string VoiceBaseUrl { get; set; } = "";
    [YamlMember(Description = "Landmarks for servers that keep [TELEPORT_DESTINATIONS] out of csp_extra_options.ini: a file with that section, relative to the configuration folder. Empty = navi_landmarks.ini if it is there")]
    public string LandmarksFile { get; set; } = "";
    [YamlMember(Description = "Names of junctions, exits and routes for the guidance, relative to the configuration folder. Empty = navi/<track>.yml there, then next to the server")]
    public string AnnotationFile { get; set; } = "";
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviRadioStation
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}
