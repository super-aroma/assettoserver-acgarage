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

/// <summary>Which radio addresses this server fetches and hands the players' games as one continuous stream</summary>
public enum NaviRadioRelayMode
{
    Off,
    /// <summary>The owner's stations and test streams (RadioStations, TestStreams, the built-in list)</summary>
    Stations,
    /// <summary>Also the addresses the players add themselves</summary>
    Any
}

/// <summary>What the relay hands the game</summary>
public enum NaviRadioRelayFormat
{
    /// <summary>The station's AAC as it is, in ADTS frames: no transcoding, nothing to install</summary>
    Aac,
    /// <summary>MP3 at a constant bitrate, made by ffmpeg</summary>
    Mp3
}

/// <summary>ACGarage: the in-game car navigation (map, routes, voice guidance) for any server of this edition</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviParams
{
    /// <summary>NHK (Radiru*Radiru, NHK+) and radiko: their terms forbid relaying their streams. Always denied, whatever RadioRelayDenyHosts says</summary>
    public static readonly string[] BuiltInRelayDenyHosts = ["*.nhk", "*.nhk.jp", "*.nhk.or.jp", "nhkradio*.akamaihd.net", "radiko.jp", "*radiko*.smartstream.ne.jp"];

    [YamlMember(Description = "Car navigation for the players: the road map of the AI splines, routes and the guidance list (/acg/navi/...). Routes need AI splines (EnableAi), the in-game window EnableClientMessages")]
    public bool Enabled { get; set; } = false;
    [YamlMember(Description = "Teleport from the navi: Off, Landmarks (the landmark list only) or Free (any point of the map, not on official servers)")]
    public NaviTeleportMode Teleport { get; set; } = NaviTeleportMode.Off;
    [YamlMember(Description = "Teleport rules: the car must stand for 3 s, not be in a police stop or a police slot, TeleportAfterContactSeconds after the last contact and TeleportCooldownSeconds after the last teleport. Always on an official server")]
    public bool TeleportRules { get; set; } = true;
    public int TeleportCooldownSeconds { get; set; } = 300;
    public int TeleportAfterContactSeconds { get; set; } = 60;
    [YamlMember(Description = "Seconds a car can't be hit after a teleport, for players whose CSP can do that (0.2.8 or newer). 0 = collisions stay on")]
    public int TeleportGhostSeconds { get; set; } = 5;
    [YamlMember(Description = "Other players on the map")]
    public bool ShowPlayers { get; set; } = false;
    [YamlMember(Description = "Internet radio in the navi window")]
    public bool Radio { get; set; } = true;
    [YamlMember(Description = "Radio stations offered to the players: Name and Url of a stream (MP3 or AAC; HLS goes through the relay, RadioRelay). Empty = the built-in list (J1 Radio)")]
    public List<NaviRadioStation> RadioStations { get; set; } = [];
    [YamlMember(Description = "HLS radio (.m3u8), which the game can't play, through this server: it fetches the stream and hands the players' games one continuous stream. Off, Stations (the owner's stations and test streams) or Any (also the addresses the players add; the server then fetches whatever they enter)")]
    public NaviRadioRelayMode RadioRelay { get; set; } = NaviRadioRelayMode.Stations;
    [YamlMember(Description = "What the relay hands the game unless the script asks for the other: Aac (the station's AAC as it is, ADTS) or Mp3 (needs ffmpeg)")]
    public NaviRadioRelayFormat RadioRelayFormat { get; set; } = NaviRadioRelayFormat.Aac;
    [YamlMember(Description = "ffmpeg for the relay's MP3: the path of the program, empty = ffmpeg on PATH. Without it the relay offers AAC only")]
    public string RadioRelayFfmpeg { get; set; } = "";
    [YamlMember(Description = "Bitrate of the relay's MP3 in kbps (constant)")]
    public int RadioRelayMp3Kbps { get; set; } = 128;
    [YamlMember(Description = "Stations the relay fetches at once (each one once for all its listeners)")]
    public int RadioRelayMaxStations { get; set; } = 4;
    [YamlMember(Description = "Relay streams of one player at once; a new one ends the player's oldest")]
    public int RadioRelayMaxListenersPerPlayer { get; set; } = 2;
    [YamlMember(Description = "The owner's stations may be on this computer or the local network (e.g. an HLS server of your own). The players' addresses never may")]
    public bool RadioRelayLocalStations { get; set; } = false;
    [YamlMember(Description = "More hosts the relay never fetches from: a host and everything under it (example.com), or a pattern with * (*radio*.example.com). NHK and radiko are always denied (their terms don't allow relaying), whatever this says")]
    public List<string> RadioRelayDenyHosts { get; set; } = [];
    [YamlMember(Description = "Streams the diagnostics page of the navi window offers to try besides the stations (which formats play in the game): Name, e.g. AAC or HLS, and Url")]
    public List<NaviRadioStation> TestStreams { get; set; } = [];
    [YamlMember(Description = "Voice pack: a folder of navi/voice (in the configuration folder, then next to the server). Empty = the one called default, else the first one there. Without a pack the guidance is shown, not spoken")]
    public string VoicePack { get; set; } = "";
    [YamlMember(Description = "Address the voice pack's clips are loaded from (<address>/<pack>/clips/<id>.mp3), empty = this server")]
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
    [YamlMember(Description = "The address is an HLS playlist although it doesn't end in .m3u8: the players get it through the relay (RadioRelay)")]
    public bool Hls { get; set; } = false;
}
