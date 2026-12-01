using System;
using System.Collections.Generic;
using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace AssettoServer.Server.Configuration;

/// <summary>ACGarage: driver points, money, licence colour and best laps of the players, and the police</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class DrivingParams
{
    [YamlMember(Description = "Official servers only (Driving.Ranking complete with the ACGarage ranking server's Url, known to it, UseSteamAuth on): driver points, money, licence colours, best laps, car classes and the police (DataFolder/driving.json)")]
    public bool Enabled { get; set; } = false;
    /// <summary>
    /// Driving on with a complete Driving.Ranking of the ACGarage ranking server: the configuration claims an official
    /// server, which anyone can type in. Null safe: the validator asks before Ranking is checked
    /// </summary>
    [YamlIgnore] public bool ClaimsOfficial => Enabled && Ranking?.IsOfficial == true;
    /// <summary>The ranking server knows this server (its ServerId and Key): set at the start, before the services (OfficialCheck)</summary>
    [YamlIgnore] public bool Registered { get; set; }
    /// <summary>Driving runs: only on an official server the ranking server knows. AI driver types other than police work everywhere</summary>
    [YamlIgnore] public bool IsActive => ClaimsOfficial && Registered;
    [YamlMember(Description = "Folder of driving.json, relative to the working directory")]
    public string DataFolder { get; set; } = "acg-data";
    [YamlMember(Description = "Language of the chat messages and the HUD: ja or en")]
    public string Language { get; set; } = "ja";
    [YamlMember(Description = "In-game HUD (CSP script) instead of chat messages, for players whose script runs. Needs EnableClientMessages")]
    public bool Hud { get; set; } = true;
    [YamlMember(Description = "Distance only counts above this speed (km/h)")]
    public float MinSpeedKph { get; set; } = 20;
    public float PointsPerKm { get; set; } = 1;
    public float MoneyPerKm { get; set; } = 100;
    [YamlMember(Description = "Bonus for every CleanStreakKm without a contact or violation")]
    public float CleanStreakKm { get; set; } = 10;
    public int CleanStreakPoints { get; set; } = 10;
    public int CleanStreakMoney { get; set; } = 1000;
    [YamlMember(Description = "Contacts below this speed (km/h) don't count")]
    public float ContactMinSpeedKph { get; set; } = 20;
    [YamlMember(Description = "A car ahead braking harder than this (m/s^2) just before a rear-end shares the fault")]
    public float HardBrakingMs2 { get; set; } = 5;
    [YamlMember(Description = "Points taken for a contact at 50 km/h or less, up to 3 times more at 150 km/h")]
    public int ContactAiPoints { get; set; } = 10;
    public int ContactPlayerPoints { get; set; } = 20;
    [YamlMember(Description = "Licence colour: green until this distance (km)")]
    public float GreenUntilKm { get; set; } = 50;
    [YamlMember(Description = "Gold: at least this many points and no violation or contact with a player for GoldCleanDays")]
    public int GoldMinPoints { get; set; } = 300;
    public float GoldCleanDays { get; set; } = 7;
    [YamlMember(Description = "Points never go below this")]
    public int MinPoints { get; set; } = -9999;
    [YamlMember(Description = "Car classes of the entry list (ACG_TIER), lowest first, the same as ACGarage Online's: a player drives the classes bought in the AC Garage app and the ones below; price 0 = free. Official servers only; elsewhere every slot is open")]
    public List<TierParams> Tiers { get; set; } =
    [
        new() { Id = "C", Price = 0 },
        new() { Id = "B", Price = 50_000 },
        new() { Id = "A", Price = 200_000 },
        new() { Id = "S", Price = 1_000_000 }
    ];
    public PoliceParams Police { get; set; } = new();
    public RankingParams Ranking { get; set; } = new();
    public OnlineParams Online { get; set; } = new();
}

/// <summary>
/// ACGarage ranking server (ACGarage Online): official servers report their driver points, best laps and the changes of
/// the drivers' money (central wallet); any server with the Url can be listed in the server browser (Driving.Online)
/// </summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class RankingParams
{
    /// <summary>The ACGarage ranking server (the AC Garage app's RANKING_SERVER): the only one an official server talks to</summary>
    public const string OfficialRankingUrl = "https://ac-garage-ranking.studioaroma-game.workers.dev";

    [YamlMember(Description = "Ranking server, empty = off. Official servers: " + OfficialRankingUrl + " with the ServerId, Key and Salt it gave them. Any Url alone lists the server in that server browser (Driving.Online.Public)")]
    public string Url { get; set; } = "";
    public string ServerId { get; set; } = "";
    [YamlMember(Description = "Secret of this server at the ranking server: reports are signed with HMAC-SHA256")]
    public string Key { get; set; } = "";
    [YamlMember(Description = "Secret shared by the official servers: Steam IDs leave the server only as HMAC-SHA256(Salt, Steam ID)")]
    public string Salt { get; set; } = "";
    public float UploadMinutes { get; set; } = 5;

    /// <summary>
    /// An official server: reports to the ACGarage ranking server, and money and car classes are the central wallet's
    /// (ACGarage Online), the local ones only a cache. With another Url it is a community server
    /// </summary>
    [YamlIgnore] public bool IsOfficial => IsOfficialUrl(Url) && !string.IsNullOrEmpty(ServerId) && !string.IsNullOrEmpty(Key) && !string.IsNullOrEmpty(Salt);

    /// <summary>The ACGarage ranking server's Url, with or without a trailing slash</summary>
    public static bool IsOfficialUrl(string? url) => string.Equals(url?.Trim().TrimEnd('/'), OfficialRankingUrl, StringComparison.OrdinalIgnoreCase);
}

/// <summary>ACGarage Online: the server browser of the AC Garage app</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class OnlineParams
{
    [YamlMember(Description = "List this server in the AC Garage app's server browser: a heartbeat a minute to Driving.Ranking.Url (signed by official servers)")]
    public bool Public { get; set; } = false;
    [YamlMember(Description = "What the server is for in the server browser: driving, timeattack or other")]
    public string Kind { get; set; } = "driving";
    [YamlMember(Description = "Name in the server browser, empty = NAME of server_cfg.ini")]
    public string Name { get; set; } = "";
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class TierParams
{
    public string Id { get; set; } = "";
    [YamlMember(Description = "Price in yen")]
    public long Price { get; set; }
}

/// <summary>Police: AI cars of the driver type 'police' stop players driving dangerously</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class PoliceParams
{
    [YamlMember(Description = "AI cars of the driver type 'police' (AI_DRIVER_TYPES=police) stop players driving above SpeedCapKph. Official servers only (Driving.Enabled); elsewhere they drive like normal traffic")]
    public bool Enabled { get; set; } = true;
    [YamlMember(Description = "Dangerous speed (km/h): only players above it are stopped")]
    public float SpeedCapKph { get; set; } = 180;
    [YamlMember(Description = "A police car sees players within this distance (m)")]
    public float RadarMeters { get; set; } = 150;
    [YamlMember(Description = "Above SpeedCapKph within RadarMeters for this long (s): the police notices the player (AI police: the measurement starts, police players: the player is flagged)")]
    public float DetectSeconds { get; set; } = 1.5f;
    [YamlMember(Description = "AI police measure the speed by following (unmarked, nothing is shown): MeasureMinMeters to MeasureMaxMeters behind the player (centre to centre), the distance changing by at most MeasureSteadyMeters, with the player above SpeedCapKph, for MeasureSeconds in a row; then the stop request with the lowest speed of that time")]
    public float MeasureSeconds { get; set; } = 4;
    public float MeasureMinMeters { get; set; } = 10;
    public float MeasureMaxMeters { get; set; } = 80;
    public float MeasureSteadyMeters { get; set; } = 15;
    [YamlMember(Description = "Measurement given up without anything: the police car hasn't gained on the player for MeasureCatchSeconds (too fast to catch), the player is farther ahead than EscapeMeters, or no longer above SpeedCapKph. The player isn't measured again for MeasureCooldownSeconds")]
    public float MeasureCatchSeconds { get; set; } = 20;
    public float MeasureCooldownSeconds { get; set; } = 60;
    [YamlMember(Description = "Stopped: below this speed (km/h), in the lane on the slow side or on the shoulder, for StopConfirmSeconds")]
    public float StopSpeedKph { get; set; } = 5;
    public float StopConfirmSeconds { get; set; } = 3;
    [YamlMember(Description = "The ticket comes this long after the police car stopped behind (s). Police players: at the latest TicketMaxWaitSeconds after the player stopped")]
    public float TicketSeconds { get; set; } = 5;
    public float TicketMaxWaitSeconds { get; set; } = 20;
    [YamlMember(Description = "AI police not standing behind the stopped player this long after the stop (s): the stop is cancelled, without a ticket")]
    public float ArriveTimeoutSeconds { get; set; } = 30;
    [YamlMember(Description = "Not stopped this long after the request (s): escaped")]
    public float ComplyTimeoutSeconds { get; set; } = 45;
    [YamlMember(Description = "Farther than EscapeMeters from the police car for EscapeSeconds: escaped")]
    public float EscapeMeters { get; set; } = 600;
    public float EscapeSeconds { get; set; } = 10;
    [YamlMember(Description = "Driving off faster than this (km/h) before the ticket: escaped")]
    public float DriveOffKph { get; set; } = 20;
    [YamlMember(Description = "Ticket: points and fine (yen), plus the per 10 km/h amounts above SpeedCapKph")]
    public int TicketPoints { get; set; } = 20;
    public int TicketPointsPer10Kph { get; set; } = 5;
    public int TicketFine { get; set; } = 15000;
    public int TicketFinePer10Kph { get; set; } = 5000;
    public int EscapePoints { get; set; } = 100;
    public int EscapeFine { get; set; } = 50000;
    [YamlMember(Description = "A player is not stopped again for this long after a ticket or an escape (min)")]
    public float CooldownMinutes { get; set; } = 10;
    [YamlMember(Description = "Measurement and pursuit: desired speed this much above the player's speed, at most PursuitMaxKph, accelerating at least at PursuitAccelerationMs2 (m/s^2)")]
    public float PursuitExtraKph { get; set; } = 50;
    public float PursuitMaxKph { get; set; } = 280;
    public float PursuitAccelerationMs2 { get; set; } = 4;
    [YamlMember(Description = "Measurement and pursuit: follows this far behind the player (m, bumper to bumper), farther when the driver's own time gap asks for it")]
    public float PursuitGapMeters { get; set; } = 25;
    [YamlMember(Description = "Stops this far behind the stopped player (m)")]
    public float StopBehindMeters { get; set; } = 12;
    [YamlMember(Description = "Extra advantage of a lane change towards the player's lane, or towards the shoulder to stop (m/s^2)")]
    public float LaneIncentiveMs2 { get; set; } = 2;
    [YamlMember(Description = "Stopped behind the player: moves this far towards the shoulder (m)")]
    public float ShoulderMeters { get; set; } = 1.0f;

    [YamlMember(Description = "Player police (ACG_ROLE=police slots, gold licence or admin): a player the radar flagged can be asked to stop for FlagSeconds, by flashing the headlights, honking or /stop within PlayerRequestMeters. Police players are on duty (not stopped themselves) from a radio message until FlagSeconds later or the end of their stop")]
    public float FlagSeconds { get; set; } = 30;
    public float PlayerRequestMeters { get; set; } = 120;
    [YamlMember(Description = "Reward of a player police for a ticket, at most PlayerTicketsPerDay a day and once per SameDriverRewardMinutes for the same driver")]
    public int PlayerTicketPoints { get; set; } = 10;
    public int PlayerTicketMoney { get; set; } = 5000;
    public int PlayerTicketsPerDay { get; set; } = 20;
    public float SameDriverRewardMinutes { get; set; } = 60;
    [YamlMember(Description = "A player police hitting a car: points taken and no police powers for SuspendMinutes, twice as long when hitting again while suspended")]
    public int PoliceContactPoints { get; set; } = 50;
    public float SuspendMinutes { get; set; } = 15;
    [YamlMember(Description = "Hitting a police car (AI or player): points taken instead of the usual contact points")]
    public int RamPolicePoints { get; set; } = 50;
}
