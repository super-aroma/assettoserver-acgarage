using System;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Driving;

public enum LicenseColor
{
    Green,
    Blue,
    Gold
}

/// <summary>One player's record in driving.json (key: Steam ID)</summary>
public sealed class DriverRecord
{
    public string Name { get; set; } = "";
    public int Points { get; set; }
    public long Money { get; set; }
    public double Km { get; set; }
    /// <summary>Distance since the last contact or violation, towards the next clean streak bonus</summary>
    public double CleanKm { get; set; }
    /// <summary>Last violation or contact with a player (Unix ms), 0 = none</summary>
    public long LastViolationAt { get; set; }
    public int Contacts { get; set; }
    public int Tickets { get; set; }
    public int Escapes { get; set; }
    public long FirstSeenAt { get; set; }
    public long LastSeenAt { get; set; }
    /// <summary>Car classes bought with money (Driving.Tiers)</summary>
    public List<string> Tiers { get; set; } = new();
    /// <summary>Player police: tickets given, and the ones of the day for the daily cap (day = Unix day)</summary>
    public int PoliceTickets { get; set; }
    public long PoliceDay { get; set; }
    public int PoliceDayTickets { get; set; }
    /// <summary>Player police: no police powers until then (Unix ms)</summary>
    public long PoliceSuspendedUntil { get; set; }
    /// <summary>Licence colour in the last report to the ranking server ("" = never reported); it also changes with time alone</summary>
    public string ReportedLicense { get; set; } = "";
}

/// <summary>Who caused a contact between two cars, seen from one of them</summary>
public enum ContactFault
{
    /// <summary>This car hit the other one</summary>
    Striker,
    /// <summary>The other car hit this one</summary>
    Struck,
    /// <summary>Can't tell (side by side, both moving into each other, both standing)</summary>
    Shared
}

/// <summary>How the car was braking just before a contact</summary>
public enum Braking
{
    None,
    /// <summary>Braking harder than Driving.HardBrakingMs2 (an emergency or a brake check: can't be told)</summary>
    Hard,
    /// <summary>A brake check on purpose (a Jerk AI driver harassing the car behind)</summary>
    BrakeCheck
}

public enum BuyResult
{
    Bought,
    AlreadyOwned,
    NotEnoughMoney,
    UnknownTier
}

/// <summary>Car classes (Driving.Tiers): a player drives the classes bought and the ones below; free classes are open to all</summary>
public static class TierRules
{
    public static int Index(IReadOnlyList<TierParams> tiers, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return -1;
        for (int i = 0; i < tiers.Count; i++)
            if (string.Equals(tiers[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Highest class bought, -1 if none</summary>
    public static int Highest(DriverRecord? r, IReadOnlyList<TierParams> tiers)
    {
        int best = -1;
        if (r == null) return best;
        foreach (var id in r.Tiers) best = Math.Max(best, Index(tiers, id));
        return best;
    }

    /// <summary>A slot of this class is open to the player. A slot without a class, or with a class not in the list, is open to all</summary>
    public static bool HasAccess(DriverRecord? r, IReadOnlyList<TierParams> tiers, string? tier)
    {
        int index = Index(tiers, tier);
        if (index < 0 || tiers[index].Price <= 0) return true;
        return Highest(r, tiers) >= index;
    }

    public static BuyResult Buy(DriverRecord r, IReadOnlyList<TierParams> tiers, string id, out TierParams? tier)
    {
        int index = Index(tiers, id);
        tier = index >= 0 ? tiers[index] : null;
        if (tier == null) return BuyResult.UnknownTier;
        if (HasAccess(r, tiers, tier.Id)) return BuyResult.AlreadyOwned;
        if (r.Money < tier.Price) return BuyResult.NotEnoughMoney;
        r.Money -= tier.Price;
        r.Tiers.Add(tier.Id);
        return BuyResult.Bought;
    }
}

/// <summary>Best valid lap of one player with one car on one track</summary>
public sealed class LapRecord
{
    public string Name { get; set; } = "";
    public uint Ms { get; set; }
    public long At { get; set; }
}

/// <summary>Pure rules of the driver points, kept apart from DrivingService for unit tests</summary>
public static class DrivingRules
{
    public const long DayMs = 86_400_000;

    public static LicenseColor License(DriverRecord r, long now, DrivingParams p)
    {
        if (r.Km < p.GreenUntilKm) return LicenseColor.Green;
        bool clean = r.LastViolationAt == 0 || now - r.LastViolationAt >= (long)(p.GoldCleanDays * DayMs);
        return r.Points >= p.GoldMinPoints && clean ? LicenseColor.Gold : LicenseColor.Blue;
    }

    /// <summary>Points taken for a contact: the base at 50 km/h or less, up to 3 times at 150 km/h; 0 below ContactMinSpeedKph</summary>
    public static int ContactPenalty(bool withPlayer, float speedKph, DrivingParams p)
    {
        if (speedKph < p.ContactMinSpeedKph) return 0;
        int basePoints = withPlayer ? p.ContactPlayerPoints : p.ContactAiPoints;
        return (int)MathF.Round(basePoints * Math.Clamp(speedKph / 50, 1, 3));
    }

    /// <summary>
    /// Who caused a contact, from both cars' positions and velocities at the contact (horizontal plane), measured
    /// along the road (<paramref name="roadForward"/>, the AI spline there; without it the mean of both velocities, in
    /// which a sideways move looks the same from both cars, so side contacts are shared). One behind the other: the car
    /// behind hit the one ahead when the gap
    /// was closing (a rear-end; a brake check still puts it on the car behind). Side by side: the car moving sideways
    /// towards the other hit it. Differences below <paramref name="marginMs"/> are shared.
    /// </summary>
    public static ContactFault Fault(Vector3 position, Vector3 velocity, Vector3 otherPosition, Vector3 otherVelocity, Vector2? roadForward = null, float marginMs = 0.5f,
        Braking braking = Braking.None, Braking otherBraking = Braking.None)
    {
        var v = new Vector2(velocity.X, velocity.Z);
        var w = new Vector2(otherVelocity.X, otherVelocity.Z);
        var heading = v + w;
        var offset = new Vector2(otherPosition.X - position.X, otherPosition.Z - position.Z);
        if (heading.LengthSquared() < 1 || offset.LengthSquared() < 0.01f) return ContactFault.Shared;

        var forward = Vector2.Normalize(heading);
        if (roadForward is { } road && road.LengthSquared() > 1e-6f)
        {
            // The road's direction of travel, turned to the way the cars go (two-way roads)
            forward = Vector2.Normalize(road);
            if (Vector2.Dot(forward, heading) < 0) forward = -forward;
        }
        var side = new Vector2(-forward.Y, forward.X);
        float along = Vector2.Dot(offset, forward), across = Vector2.Dot(offset, side);

        if (MathF.Abs(along) >= MathF.Abs(across))
        {
            // One behind the other: the gap closing puts it on the car behind, unless the car ahead braked hard (shared)
            // or on purpose (on the car ahead)
            float closing = (Vector2.Dot(v, forward) - Vector2.Dot(w, forward)) * MathF.Sign(along);
            if (closing <= marginMs) return ContactFault.Shared;
            bool behind = along > 0;
            var aheadBraking = behind ? otherBraking : braking;
            if (aheadBraking == Braking.BrakeCheck) return behind ? ContactFault.Struck : ContactFault.Striker;
            if (aheadBraking == Braking.Hard) return ContactFault.Shared;
            return behind ? ContactFault.Striker : ContactFault.Struck;
        }

        // Side by side: who moves sideways towards the other
        float towards = Vector2.Dot(v, side) * MathF.Sign(across);
        float otherTowards = -Vector2.Dot(w, side) * MathF.Sign(across);
        if (towards - otherTowards > marginMs) return ContactFault.Striker;
        if (otherTowards - towards > marginMs) return ContactFault.Struck;
        return ContactFault.Shared;
    }

    public static ContactFault Opposite(ContactFault fault) => fault switch
    {
        ContactFault.Striker => ContactFault.Struck,
        ContactFault.Struck => ContactFault.Striker,
        _ => ContactFault.Shared
    };

    /// <summary>Points for a contact by fault: all for the striker, half (rounded up) when shared, none when hit</summary>
    public static int ContactPoints(ContactFault fault, int points) => fault switch
    {
        ContactFault.Striker => points,
        ContactFault.Shared => (points + 1) / 2,
        _ => 0
    };

    /// <summary>Speeding ticket: base amounts plus the per 10 km/h amounts above SpeedCapKph</summary>
    public static (int Points, long Fine) SpeedingTicket(float speedKph, PoliceParams p)
    {
        int steps = (int)(MathF.Max(0, speedKph - p.SpeedCapKph) / 10);
        return (p.TicketPoints + steps * p.TicketPointsPer10Kph, p.TicketFine + (long)steps * p.TicketFinePer10Kph);
    }

    /// <summary>A position step that a car can have driven, not a teleport (pits, reset, lag)</summary>
    public static bool IsPlausibleStep(float meters, float speedMs, float dtSeconds) =>
        meters >= 0 && dtSeconds > 0 && meters <= speedMs * dtSeconds * 1.5f + 5;

    /// <summary>Adds driven distance: points and money per km, and the clean streak bonus. Returns what was earned and the bonuses reached</summary>
    public static (int Points, long Money, int Streaks) AddDistance(DriverRecord r, double meters, DrivingParams p)
    {
        if (meters <= 0) return (0, 0, 0);
        double km = meters / 1000;
        double before = r.Km;
        r.Km += km;
        int points = (int)Math.Floor(r.Km * p.PointsPerKm) - (int)Math.Floor(before * p.PointsPerKm);
        long money = (long)Math.Floor(r.Km * p.MoneyPerKm) - (long)Math.Floor(before * p.MoneyPerKm);

        int streaks = 0;
        r.CleanKm += km;
        if (p.CleanStreakKm > 0)
        {
            while (r.CleanKm >= p.CleanStreakKm)
            {
                r.CleanKm -= p.CleanStreakKm;
                streaks++;
            }
        }

        points += streaks * p.CleanStreakPoints;
        money += (long)streaks * p.CleanStreakMoney;
        r.Points += points;
        r.Money += money;
        return (points, money, streaks);
    }

    /// <summary>Takes points and money; breaks the clean streak. A violation (not a contact with AI) also blocks gold</summary>
    public static void Penalize(DriverRecord r, int points, long fine, long now, bool violation, DrivingParams p)
    {
        r.Points = Math.Max(p.MinPoints, r.Points - points);
        r.Money -= fine;
        r.CleanKm = 0;
        if (violation) r.LastViolationAt = now;
    }

    /// <summary>The licence after taking these points as a violation now (the ticket to expect)</summary>
    public static LicenseColor LicenseAfterViolation(DriverRecord r, int points, long now, DrivingParams p)
    {
        var after = new DriverRecord { Km = r.Km, Points = r.Points, LastViolationAt = r.LastViolationAt };
        Penalize(after, points, 0, now, true, p);
        return License(after, now, p);
    }

    /// <summary>The player is in the lane on the slow side or beyond it (shoulder), from its distance towards the slow side from that lane's centre</summary>
    public static bool IsPullOverPlace(bool singleLane, float lateralTowardsSlowSide, float laneWidth) =>
        singleLane || lateralTowardsSlowSide >= -laneWidth / 2;

    /// <summary>
    /// Reward of a player police for a ticket: none when the daily cap is reached or the same driver was rewarded within
    /// SameDriverRewardMinutes (<paramref name="sameDriverRecently"/>). Counts the ticket either way
    /// </summary>
    public static (int Points, long Money) RewardPolice(DriverRecord police, long now, bool sameDriverRecently, PoliceParams p)
    {
        long day = now / DayMs;
        if (police.PoliceDay != day)
        {
            police.PoliceDay = day;
            police.PoliceDayTickets = 0;
        }

        police.PoliceTickets++;
        if (sameDriverRecently || police.PoliceDayTickets >= p.PlayerTicketsPerDay) return (0, 0);

        police.PoliceDayTickets++;
        police.Points += p.PlayerTicketPoints;
        police.Money += p.PlayerTicketMoney;
        return (p.PlayerTicketPoints, p.PlayerTicketMoney);
    }

    /// <summary>
    /// A player police hit a car: points taken and no police powers for SuspendMinutes, twice as long when it was
    /// suspended already. Returns the minutes of the suspension
    /// </summary>
    public static float PoliceContact(DriverRecord police, long now, DrivingParams p)
    {
        bool wasSuspended = now < police.PoliceSuspendedUntil;
        Penalize(police, p.Police.PoliceContactPoints, 0, now, true, p);
        float minutes = p.Police.SuspendMinutes * (wasSuspended ? 2 : 1);
        police.PoliceSuspendedUntil = now + (long)(minutes * 60_000);
        return minutes;
    }

    /// <summary>Lap time as m:ss.fff</summary>
    public static string FormatLap(uint ms) => $"{ms / 60000}:{ms / 1000 % 60:00}.{ms % 1000:000}";
}

/// <summary>Police radar for one player: above the cap within range for DetectSeconds</summary>
public struct SpeedWatch
{
    private long _since;
    private bool _above;

    public float MaxKph { get; private set; }

    /// <summary>True once the player was above the cap within range of a police car for DetectSeconds</summary>
    public bool Update(long now, float speedKph, bool inRange, PoliceParams p)
    {
        if (!inRange || speedKph <= p.SpeedCapKph)
        {
            _above = false;
            MaxKph = 0;
            return false;
        }

        if (!_above)
        {
            _above = true;
            _since = now;
        }
        MaxKph = MathF.Max(MaxKph, speedKph);
        return now - _since >= (long)(p.DetectSeconds * 1000);
    }
}

public enum PursuitPhase
{
    /// <summary>Asked to stop, not stopped yet</summary>
    Requested,
    /// <summary>Stopped at the side, waiting for the ticket</summary>
    Stopped,
    Done
}

public enum PursuitEvent
{
    None,
    /// <summary>Stopped, but not on the slow side: asked to move over</summary>
    AskMoveOver,
    StopConfirmed,
    Ticket,
    Escaped,
    /// <summary>The player left or the police car is gone: ends without anything</summary>
    Lost
}

/// <param name="PoliceStopped">The police car stands close behind the player</param>
public readonly record struct PursuitInput(bool TargetPresent, bool PoliceAlive, float TargetSpeedKph, bool TargetInPullOverPlace, float DistanceMeters, bool PoliceStopped);

/// <summary>A stop by the police from the request to the ticket or the escape, without the world (unit tests)</summary>
public sealed class PursuitTimeline
{
    // -1 = not now
    private long _stoppedSince = -1;
    private long _farSince = -1;
    private long _askedMoveOverAt = -1;
    private long _confirmedAt;
    private long _policeStoppedSince = -1;

    public PursuitTimeline(long startedAt)
    {
        StartedAt = startedAt;
    }

    public long StartedAt { get; }
    public PursuitPhase Phase { get; private set; } = PursuitPhase.Requested;
    /// <summary>When the stop was confirmed (Stopped)</summary>
    public long ConfirmedAt => _confirmedAt;

    /// <summary>How long the player has been standing in place towards StopConfirmSeconds (Requested), 0 if not</summary>
    public long HoldMilliseconds(long now) => Phase == PursuitPhase.Requested && _stoppedSince >= 0 ? Math.Max(0, now - _stoppedSince) : 0;

    public PursuitEvent Update(long now, in PursuitInput input, PoliceParams p)
    {
        if (Phase == PursuitPhase.Done) return PursuitEvent.None;
        if (!input.TargetPresent || !input.PoliceAlive) return End(PursuitEvent.Lost);

        if (Phase == PursuitPhase.Requested)
        {
            if (input.TargetSpeedKph < p.StopSpeedKph)
            {
                if (input.TargetInPullOverPlace)
                {
                    if (_stoppedSince < 0) _stoppedSince = now;
                    if (now - _stoppedSince >= (long)(p.StopConfirmSeconds * 1000))
                    {
                        Phase = PursuitPhase.Stopped;
                        _confirmedAt = now;
                        return PursuitEvent.StopConfirmed;
                    }
                }
                else
                {
                    _stoppedSince = -1;
                    if (_askedMoveOverAt < 0 || now - _askedMoveOverAt >= 10_000)
                    {
                        _askedMoveOverAt = now;
                        return PursuitEvent.AskMoveOver;
                    }
                }
            }
            else
            {
                _stoppedSince = -1;
            }

            if (input.DistanceMeters > p.EscapeMeters)
            {
                if (_farSince < 0) _farSince = now;
                if (now - _farSince >= (long)(p.EscapeSeconds * 1000)) return End(PursuitEvent.Escaped);
            }
            else
            {
                _farSince = -1;
            }

            return now - StartedAt >= (long)(p.ComplyTimeoutSeconds * 1000) ? End(PursuitEvent.Escaped) : PursuitEvent.None;
        }

        // Stopped: the ticket once the police car stands behind, or after the longest wait
        if (input.TargetSpeedKph > p.DriveOffKph) return End(PursuitEvent.Escaped);

        if (input.PoliceStopped)
        {
            if (_policeStoppedSince < 0) _policeStoppedSince = now;
        }
        else
        {
            _policeStoppedSince = -1;
        }

        bool ticket = (_policeStoppedSince >= 0 && now - _policeStoppedSince >= (long)(p.TicketSeconds * 1000))
                      || now - _confirmedAt >= (long)(p.TicketMaxWaitSeconds * 1000);
        return ticket ? End(PursuitEvent.Ticket) : PursuitEvent.None;
    }

    private PursuitEvent End(PursuitEvent e)
    {
        Phase = PursuitPhase.Done;
        return e;
    }
}
