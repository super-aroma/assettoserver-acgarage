using System;
using AssettoServer.Network.ClientMessages;

namespace AssettoServer.Server.Driving;

// Online events of the Driving HUD (acg_driving.lua). The Lua side declares the same fields with the same names and
// types (byte = uint8, ushort = uint16, int = int32, long = int64, string = string(Size); no uint: CSP calls it
// uint32_t). Only numbers, session IDs and the car's class are sent, the script formats the texts in the server's language.

/// <summary>Client to server: the script runs (State 1) and draws the HUD, or failed to draw it (State 0: chat again)</summary>
[OnlineEvent(Key = "ACG_DrivingHello")]
public class HudHelloPacket : OnlineEvent<HudHelloPacket>
{
    [OnlineEventField(Name = "version")]
    public byte Version;
    [OnlineEventField(Name = "state")]
    public byte State;
}

[Flags]
public enum HudStatusFlags : byte
{
    None = 0,
    PoliceSlot = 1,
    English = 2,
    /// <summary>An official server: money is the central wallet's, classes are bought in the AC Garage app (not /buy)</summary>
    Official = 4
}

/// <summary>Status bar: sent on join and on change, at most twice a second</summary>
[OnlineEvent(Key = "ACG_DrivingStatus")]
public class HudStatusPacket : OnlineEvent<HudStatusPacket>
{
    /// <summary>Bytes of <see cref="Tier"/> (UTF-8, with its terminator)</summary>
    public const int TierCapacity = 8;

    [OnlineEventField(Name = "money")]
    public long Money;
    [OnlineEventField(Name = "points")]
    public int Points;
    [OnlineEventField(Name = "km")]
    public float Km;
    /// <summary>Distance towards the next clean streak bonus, of <see cref="BonusKm"/></summary>
    [OnlineEventField(Name = "cleanKm")]
    public float CleanKm;
    [OnlineEventField(Name = "bonusKm")]
    public float BonusKm;
    /// <summary>Police player: no police powers for this long (s)</summary>
    [OnlineEventField(Name = "suspended")]
    public ushort Suspended;
    /// <summary><see cref="LicenseColor"/></summary>
    [OnlineEventField(Name = "license")]
    public byte License;
    [OnlineEventField(Name = "flags")]
    public HudStatusFlags Flags;
    /// <summary>Police player: rewarded tickets today, of <see cref="TicketsLimit"/></summary>
    [OnlineEventField(Name = "ticketsToday")]
    public byte TicketsToday;
    [OnlineEventField(Name = "ticketsLimit")]
    public byte TicketsLimit;
    /// <summary>Class of the car the player drives (its spelling in Driving.Tiers), empty when the car has none (the HUD's class box)</summary>
    [OnlineEventField(Name = "tier", Size = TierCapacity)]
    public string Tier = "";
}

public enum HudToastKind : byte
{
    None = 0,
    /// <summary>Points, Money, Value = km × 10</summary>
    Streak = 1,
    /// <summary>Points taken, Value = points left, Speed, Other, Flags</summary>
    Contact = 2,
    /// <summary>Points taken, Value = points left, Speed, Other</summary>
    RamPolice = 3,
    /// <summary>Value = lap ms, Rank</summary>
    LapBest = 4,
    /// <summary>License, LicenseBefore</summary>
    License = 5,
    /// <summary>Ticket card: Points taken, Money = fine, Speed = measured speed, Value = speed cap, License, LicenseBefore</summary>
    Ticket = 6,
    /// <summary>Ticket card: Points taken, Money = fine, License, LicenseBefore</summary>
    Escaped = 7,
    /// <summary>Police player hit a car: Points taken, Value = minutes × 10</summary>
    PoliceSuspended = 8,
    /// <summary>Police player: Other was asked to stop</summary>
    PoliceRequested = 9,
    PoliceTargetStopped = 10,
    /// <summary>Police player: Other got the ticket; Points and Money of the reward (0 = daily cap or same driver)</summary>
    PoliceTicketDone = 11,
    PoliceEscaped = 12,
    /// <summary>The police car can't come to the player (or is gone): the stop is cancelled, no ticket</summary>
    StopCancelled = 13,
    /// <summary>Thank-you hazards: the player thanked Other (Flags Player) or an AI car; Points</summary>
    Courtesy = 14,
    /// <summary>Thank-you hazards: Other thanked the player (Flags Player), else an AI car; Points, Money</summary>
    CourtesyThanked = 15,
    /// <summary>A lane closure ahead: Value = distance (m), Rank = <see cref="ClosureKind"/>, Flags Right = the right lane (else the left)</summary>
    ClosureAhead = 16,
    /// <summary>Passed a lane closure slowly and without a contact: Points, Speed = the most it may be (km/h)</summary>
    ClosurePassed = 17
}

[Flags]
public enum HudToastFlags : byte
{
    None = 0,
    /// <summary>Contact: with a player (else AI)</summary>
    Player = 1,
    /// <summary>Contact: with a police car</summary>
    Police = 2,
    /// <summary>Contact: fault shared (half the points)</summary>
    Shared = 4,
    /// <summary>Lane closure: the right lane is closed (else the left)</summary>
    Right = 8
}

/// <summary>One event: points, money, a lap, a licence change, a ticket</summary>
[OnlineEvent(Key = "ACG_DrivingToast")]
public class HudToastPacket : OnlineEvent<HudToastPacket>
{
    [OnlineEventField(Name = "points")]
    public int Points;
    [OnlineEventField(Name = "money")]
    public int Money;
    [OnlineEventField(Name = "value")]
    public int Value;
    [OnlineEventField(Name = "speed")]
    public ushort Speed;
    [OnlineEventField(Name = "rank")]
    public ushort Rank;
    [OnlineEventField(Name = "kind")]
    public HudToastKind Kind;
    /// <summary><see cref="LicenseColor"/> now and before the event</summary>
    [OnlineEventField(Name = "license")]
    public byte License;
    [OnlineEventField(Name = "licenseBefore")]
    public byte LicenseBefore;
    /// <summary>Session ID of the other car, 255 = none</summary>
    [OnlineEventField(Name = "other")]
    public byte Other = 255;
    [OnlineEventField(Name = "flags")]
    public HudToastFlags Flags;
}

public enum HudStopPhase : byte
{
    /// <summary>No stop (hides the banner)</summary>
    None = 0,
    Requested = 1,
    /// <summary>Stopped at the side, waiting for the ticket</summary>
    Stopped = 2
}

[Flags]
public enum HudStopFlags : byte
{
    None = 0,
    SlowSideRight = 1,
    /// <summary>The police car is ahead of the player (else behind)</summary>
    PoliceAhead = 2,
    /// <summary>Standing in the lane on the slow side or on the shoulder: the hold counts</summary>
    InPlace = 4,
    /// <summary>Standing, but not on the slow side: asked to move over</summary>
    MoveOver = 8,
    /// <summary>A police player, not the AI</summary>
    PolicePlayer = 16
}

/// <summary>The player being stopped: sent about every 300 ms during the stop, with the ticket to expect</summary>
[OnlineEvent(Key = "ACG_PoliceStop")]
public class HudStopPacket : OnlineEvent<HudStopPacket>
{
    /// <summary>Expected fine (yen)</summary>
    [OnlineEventField(Name = "fine")]
    public int Fine;
    /// <summary>Measured speed of the violation and the limit (km/h)</summary>
    [OnlineEventField(Name = "speed")]
    public ushort Speed;
    [OnlineEventField(Name = "cap")]
    public ushort Cap;
    /// <summary>To the police car (m)</summary>
    [OnlineEventField(Name = "distance")]
    public ushort Distance;
    /// <summary>Time left to comply (Requested), or until the ticket at the latest (Stopped; AI police: until the stop is cancelled, the ticket once the police car stands behind), 0.1 s</summary>
    [OnlineEventField(Name = "timeLeft")]
    public ushort TimeLeft;
    [OnlineEventField(Name = "timeTotal")]
    public ushort TimeTotal;
    /// <summary>Expected points taken</summary>
    [OnlineEventField(Name = "ticketPoints")]
    public ushort TicketPoints;
    [OnlineEventField(Name = "phase")]
    public HudStopPhase Phase;
    [OnlineEventField(Name = "flags")]
    public HudStopFlags Flags;
    /// <summary>Stopped in place for this long, of <see cref="HoldTotal"/> (0.1 s)</summary>
    [OnlineEventField(Name = "hold")]
    public byte Hold;
    [OnlineEventField(Name = "holdTotal")]
    public byte HoldTotal;
    /// <summary><see cref="LicenseColor"/> now and after the expected ticket</summary>
    [OnlineEventField(Name = "license")]
    public byte License;
    [OnlineEventField(Name = "licenseAfter")]
    public byte LicenseAfter;
}

/// <summary>Police player: flagged players nearby (up to 4, 255 = empty), about every 500 ms</summary>
[OnlineEvent(Key = "ACG_PoliceRadio")]
public class HudRadioPacket : OnlineEvent<HudRadioPacket>
{
    public const int Slots = 4;
    public const byte Empty = 255;

    /// <summary>On duty (not stopped by other police) for this long (s), 0 = off duty</summary>
    [OnlineEventField(Name = "duty")]
    public ushort Duty;
    /// <summary>Flagged players can be asked to stop within this distance ahead (m)</summary>
    [OnlineEventField(Name = "requestMeters")]
    public ushort RequestMeters;
    [OnlineEventField(Name = "kph0")]
    public ushort Kph0;
    [OnlineEventField(Name = "kph1")]
    public ushort Kph1;
    [OnlineEventField(Name = "kph2")]
    public ushort Kph2;
    [OnlineEventField(Name = "kph3")]
    public ushort Kph3;
    [OnlineEventField(Name = "id0")]
    public byte Id0 = Empty;
    [OnlineEventField(Name = "id1")]
    public byte Id1 = Empty;
    [OnlineEventField(Name = "id2")]
    public byte Id2 = Empty;
    [OnlineEventField(Name = "id3")]
    public byte Id3 = Empty;
    /// <summary>Slot (0-3) of the player a flash, the horn or /stop asks to stop now, 255 = none</summary>
    [OnlineEventField(Name = "next")]
    public byte Next = Empty;
    /// <summary>Own stop: its player and phase, 255 = none</summary>
    [OnlineEventField(Name = "stopId")]
    public byte StopId = Empty;
    [OnlineEventField(Name = "stopPhase")]
    public HudStopPhase StopPhase;

    public void Set(int slot, byte sessionId, ushort kph)
    {
        switch (slot)
        {
            case 0: Id0 = sessionId; Kph0 = kph; break;
            case 1: Id1 = sessionId; Kph1 = kph; break;
            case 2: Id2 = sessionId; Kph2 = kph; break;
            case 3: Id3 = sessionId; Kph3 = kph; break;
        }
    }

    public (byte Id, ushort Kph) Get(int slot) => slot switch
    {
        0 => (Id0, Kph0),
        1 => (Id1, Kph1),
        2 => (Id2, Kph2),
        3 => (Id3, Kph3),
        _ => (Empty, 0)
    };
}
