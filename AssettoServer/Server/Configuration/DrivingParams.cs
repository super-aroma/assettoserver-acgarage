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
    public CourtesyParams Courtesy { get; set; } = new();
    public ClosureParams Closures { get; set; } = new();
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
    [YamlMember(Description = "Price in Cr (credits)")]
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
    [YamlMember(Description = "Ticket: points and fine (Cr), plus the per 10 km/h amounts above SpeedCapKph")]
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

/// <summary>Thank-you hazards: a player flashing the hazards after being let in, or after a car made way, earns points</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class CourtesyParams
{
    [YamlMember(Description = "Thank-you hazards (official servers only): the hazards on for HazardMinSeconds to HazardMaxSeconds, switched on within HazardWithinSeconds after being let in (a lane change in front of a car up to LetInBehindMeters behind in the new lane that wasn't catching up faster than LetInMaxClosingKph and didn't have to brake harder than CutInBrakingMs2) or after passing a car that left the lane ahead (within MadeWayAheadMeters, passed within MadeWayPassSeconds)")]
    public bool Enabled { get; set; } = true;
    public float LetInBehindMeters { get; set; } = 40;
    [YamlMember(Description = "The car behind braking harder than this (m/s^2) within CutInWatchSeconds after the lane change: a cut-in, no thanks")]
    public float CutInBrakingMs2 { get; set; } = 4;
    public float CutInWatchSeconds { get; set; } = 3;
    [YamlMember(Description = "The car behind closing in faster than this (km/h) at the lane change: it was catching up, not making room (no thanks, and an AI car doesn't thank it)")]
    public float LetInMaxClosingKph { get; set; } = 10;
    public float MadeWayAheadMeters { get; set; } = 80;
    public float MadeWayPassSeconds { get; set; } = 30;
    public float HazardMinSeconds { get; set; } = 1;
    public float HazardMaxSeconds { get; set; } = 4;
    public float HazardWithinSeconds { get; set; } = 6;
    [YamlMember(Description = "Thanking a player: the one thanking gets ThankerPoints, the other ThankedPoints and ThankedMoney (Cr). Thanking an AI car: ThankerPoints")]
    public int ThankerPoints { get; set; } = 1;
    public int ThankedPoints { get; set; } = 2;
    public int ThankedMoney { get; set; } = 200;
    [YamlMember(Description = "An AI car let in by a player flashes its hazards twice, the player gets AiThanksPoints (not Jerk drivers, police or lane closure cars)")]
    public bool AiThanks { get; set; } = true;
    public int AiThanksPoints { get; set; } = 1;
    [YamlMember(Description = "Limits: the same two cars once per SamePairMinutes; at most MaxPerHour thanks given and MaxPerHour received per player and hour; not below MinSpeedKph; not after a contact between the two in the last NoContactSeconds")]
    public float SamePairMinutes { get; set; } = 3;
    public int MaxPerHour { get; set; } = 10;
    public float MinSpeedKph { get; set; } = 30;
    public float NoContactSeconds { get; set; } = 10;
}

/// <summary>Lane closures: a broken-down car or roadworks block one lane of a road with two or more lanes for a while</summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ClosureParams
{
    [YamlMember(Description = "Lane closures (official servers only, needs AI traffic with FollowingModel Acc and LaneChanges): a lane of a nearly straight road with two or more lanes is blocked by a broken-down car or by roadworks; AI traffic moves out of it and slows down to pass")]
    public bool Enabled { get; set; } = true;
    [YamlMember(Description = "Broken-down cars: an ordinary traffic car turns on its hazards, slows down and stops, for BreakdownMinMinutes to BreakdownMaxMinutes")]
    public bool Breakdowns { get; set; } = true;
    public float BreakdownMinMinutes { get; set; } = 3;
    public float BreakdownMaxMinutes { get; set; } = 6;
    [YamlMember(Description = "Roadworks: 1 or 2 work vehicles (AI slots with AI_DRIVER_TYPES=work, without them no roadworks) stop in the lane, with cones and an arrow board, for RoadworksMinMinutes to RoadworksMaxMinutes")]
    public bool Roadworks { get; set; } = true;
    public float RoadworksMinMinutes { get; set; } = 10;
    public float RoadworksMaxMinutes { get; set; } = 20;
    [YamlMember(Description = "Cones and the arrow board drawn by a CSP script (acg_closures.lua, visual only, needs EnableClientMessages)")]
    public bool Cones { get; set; } = true;
    [YamlMember(Description = "A new closure every IntervalMinMinutes to IntervalMaxMinutes, at most MaxClosures at a time: one per KmPerClosure of road")]
    public float IntervalMinMinutes { get; set; } = 5;
    public float IntervalMaxMinutes { get; set; } = 10;
    public int MaxClosures { get; set; } = 3;
    public float KmPerClosure { get; set; } = 10;
    [YamlMember(Description = "Places: at least MinSpacingMeters from another closure, AwayFromJunctionsMeters from merges, branches and changes of the lane count, every point within AwayFromJunctionsMeters with a radius of at least MinRadiusMeters")]
    public float MinSpacingMeters { get; set; } = 2000;
    public float AwayFromJunctionsMeters { get; set; } = 300;
    public float MinRadiusMeters { get; set; } = 1500;
    [YamlMember(Description = "Starts only without a player within StartAwayMeters driving in that direction; ends only without a player within EndAwayMeters, waiting at most EndMaxWaitMinutes")]
    public float StartAwayMeters { get; set; } = 600;
    public float EndAwayMeters { get; set; } = 200;
    public float EndMaxWaitMinutes { get; set; } = 5;
    [YamlMember(Description = "AI traffic leaves the closed lane from MergeBeforeMeters before it, and passes at PassMinKph to PassMaxKph (each driver its own speed)")]
    public float MergeBeforeMeters { get; set; } = 300;
    public float PassMinKph { get; set; } = 60;
    public float PassMaxKph { get; set; } = 80;
    [YamlMember(Description = "Players get a notice NoticeMeters before a closure ahead")]
    public float NoticeMeters { get; set; } = 500;
    [YamlMember(Description = "Passing a closure at PassBonusMaxKph or slower without a contact: PassBonusPoints")]
    public float PassBonusMaxKph { get; set; } = 80;
    public int PassBonusPoints { get; set; } = 3;
    [YamlMember(Description = "A broken-down car next to the shoulder moves this far towards it once stopped (m), still blocking the lane")]
    public float ShoulderMeters { get; set; } = 1.0f;
}
