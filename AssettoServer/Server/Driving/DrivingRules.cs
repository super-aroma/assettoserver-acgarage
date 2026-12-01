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

    /// <summary>The class's spelling in the list, null for none or one not in the list</summary>
    public static string? Name(IReadOnlyList<TierParams> tiers, string? id)
    {
        int index = Index(tiers, id);
        return index >= 0 ? tiers[index].Id : null;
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

public enum MeasureEvent
{
    None,
    /// <summary>Followed above the cap for MeasureSeconds: the stop request comes, with <see cref="SpeedMeasurement.MeasuredKph"/></summary>
    Completed,
    /// <summary>Given up without anything (<see cref="SpeedMeasurement.End"/> says why): no message, no penalty</summary>
    Abandoned
}

public enum MeasureEnd
{
    None,
    Completed,
    /// <summary>Not above the cap any more</summary>
    SlowedDown,
    /// <summary>Not gaining on the player for MeasureCatchSeconds, or farther ahead than EscapeMeters</summary>
    TooFast,
    /// <summary>The player left or the police car is gone</summary>
    Lost
}

/// <param name="GapMeters">Along the road from the police car to the player (centre to centre), + = the player is ahead</param>
public readonly record struct MeasureInput(bool TargetPresent, bool PoliceAlive, float TargetSpeedKph, float GapMeters);

/// <summary>
/// Speed measurement of an unmarked AI police car by following (追尾式), without the world (unit tests). The police car
/// closes in behind the player, then follows it at a steady distance: between MeasureMinMeters and MeasureMaxMeters,
/// changing by at most MeasureSteadyMeters, with the player above SpeedCapKph, for MeasureSeconds in a row (otherwise
/// the following starts over). The measured speed is the lowest speed of that time: the speed the player held for the
/// whole measurement, never a short peak (in the player's favour).
/// Given up when the player is no longer above the cap, when the police car hasn't gained on the player for
/// MeasureCatchSeconds while catching up (too fast to catch), or when the player is farther ahead than EscapeMeters.
/// </summary>
public sealed class SpeedMeasurement
{
    // Catching up: getting this much closer to the follow distance counts as gaining on the player
    private const float GainMeters = 5;

    // -1 = not now
    private long _followingSince = -1;
    private float _minGap, _maxGap;
    private float _minKph;
    // Catching up: how far from the follow distance (ahead of it or behind the police car) it was at the farthest since
    // the last gain, to beat by GainMeters, and when it last gained
    private float _offToBeat = float.MinValue;
    private long _gainedAt;

    public SpeedMeasurement(long startedAt)
    {
        StartedAt = startedAt;
        _gainedAt = startedAt;
    }

    public long StartedAt { get; }
    public MeasureEnd End { get; private set; }
    /// <summary>Following at a steady distance, the time counts</summary>
    public bool Following => End == MeasureEnd.None && _followingSince >= 0;
    /// <summary>The lowest speed while following (km/h): the measured speed once completed; 0 when not following</summary>
    public float MeasuredKph => _followingSince >= 0 ? _minKph : 0;

    /// <summary>How long it has followed so far (ms), 0 if not following</summary>
    public long FollowMilliseconds(long now) => Following ? Math.Max(0, now - _followingSince) : 0;

    public static bool InFollowDistance(float gapMeters, PoliceParams p) => gapMeters >= p.MeasureMinMeters && gapMeters <= p.MeasureMaxMeters;

    public MeasureEvent Update(long now, in MeasureInput input, PoliceParams p)
    {
        if (End != MeasureEnd.None) return MeasureEvent.None;
        if (!input.TargetPresent || !input.PoliceAlive) return Abandon(MeasureEnd.Lost);
        if (input.TargetSpeedKph <= p.SpeedCapKph) return Abandon(MeasureEnd.SlowedDown);
        if (input.GapMeters > p.EscapeMeters) return Abandon(MeasureEnd.TooFast);
        // The player far behind the police car (it drives faster than the player): no measurement either
        if (input.GapMeters < -p.EscapeMeters) return Abandon(MeasureEnd.Lost);

        float gap = input.GapMeters;
        if (InFollowDistance(gap, p))
        {
            _offToBeat = 0;
            _gainedAt = now;
            // Not steady (closing in or falling back): the following starts over from here
            if (_followingSince < 0 || MathF.Max(_maxGap, gap) - MathF.Min(_minGap, gap) > p.MeasureSteadyMeters)
            {
                _followingSince = now;
                _minGap = _maxGap = gap;
                _minKph = input.TargetSpeedKph;
            }

            _minGap = MathF.Min(_minGap, gap);
            _maxGap = MathF.Max(_maxGap, gap);
            _minKph = MathF.Min(_minKph, input.TargetSpeedKph);
            if (now - _followingSince >= (long)(p.MeasureSeconds * 1000))
            {
                End = MeasureEnd.Completed;
                return MeasureEvent.Completed;
            }

            return MeasureEvent.None;
        }

        // Catching up (again): progress is getting closer to the follow distance, whether the player is ahead of it or
        // behind the police car (a gap growing more negative is falling away, not gaining)
        _followingSince = -1;
        float off = gap > p.MeasureMaxMeters ? gap - p.MeasureMaxMeters : p.MeasureMinMeters - gap;
        if (off <= _offToBeat - GainMeters)
        {
            _offToBeat = off;
            _gainedAt = now;
        }
        else
        {
            _offToBeat = MathF.Max(_offToBeat, off);
        }

        return now - _gainedAt >= (long)(p.MeasureCatchSeconds * 1000) ? Abandon(MeasureEnd.TooFast) : MeasureEvent.None;
    }

    private MeasureEvent Abandon(MeasureEnd end)
    {
        End = end;
        _followingSince = -1;
        return MeasureEvent.Abandoned;
    }
}

public enum PursuitPhase
{
    /// <summary>AI police measuring the speed by following, nothing shown to the player yet (no timeline)</summary>
    Measuring,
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
    /// <summary>The player left (the ticket counts all the same) or the police car is gone (cancelled, the player is told)</summary>
    Lost,
    /// <summary>AI police that can't come to the stopped player (passed it, or not there within ArriveTimeoutSeconds): ends with a notice, without anything else</summary>
    Cancelled
}

/// <param name="PoliceStopped">The police car stands close behind the player</param>
/// <param name="PoliceBehindMeters">Along the road from the police car to the player (centre to centre), + = the police car is behind</param>
public readonly record struct PursuitInput(bool TargetPresent, bool PoliceAlive, float TargetSpeedKph, bool TargetInPullOverPlace, float DistanceMeters, bool PoliceStopped,
    float PoliceBehindMeters = 0);

/// <summary>
/// A stop by the police from the request to the ticket or the escape, without the world (unit tests).
/// AI police (<see cref="AiPolice"/>) give the ticket only once they stand behind the player; when they can't come
/// (they passed the slowing player, or aren't there ArriveTimeoutSeconds after the stop) the stop is cancelled.
/// Police players give it at the latest TicketMaxWaitSeconds after the stop, wherever they are.
/// </summary>
public sealed class PursuitTimeline
{
    // A police car this long ahead of a slow player can't come any more
    private const long PassedMilliseconds = 2000;

    // -1 = not now
    private long _stoppedSince = -1;
    private long _farSince = -1;
    private long _askedMoveOverAt = -1;
    private long _confirmedAt;
    private long _policeStoppedSince = -1;
    private long _passedSince = -1;

    public PursuitTimeline(long startedAt, bool aiPolice = false)
    {
        StartedAt = startedAt;
        AiPolice = aiPolice;
    }

    public long StartedAt { get; }
    public bool AiPolice { get; }
    public PursuitPhase Phase { get; private set; } = PursuitPhase.Requested;
    /// <summary>When the stop was confirmed (Stopped)</summary>
    public long ConfirmedAt => _confirmedAt;

    /// <summary>The police car stands this close (m, any direction) to count as standing behind the player</summary>
    public static float ReachMeters(PoliceParams p) => p.StopBehindMeters + 30;

    /// <summary>How long the player has been standing in place towards StopConfirmSeconds (Requested), 0 if not</summary>
    public long HoldMilliseconds(long now) => Phase == PursuitPhase.Requested && _stoppedSince >= 0 ? Math.Max(0, now - _stoppedSince) : 0;

    /// <summary>
    /// The countdown of the stop banner (ms): the time left to comply (Requested), then until the ticket at the latest
    /// (Stopped; AI police: until it is cancelled, the ticket once it stands behind)
    /// </summary>
    public (long Left, long Total) TimeLeft(long now, PoliceParams p)
    {
        long total, elapsed;
        if (Phase == PursuitPhase.Requested)
        {
            total = (long)(p.ComplyTimeoutSeconds * 1000);
            elapsed = now - StartedAt;
        }
        else if (AiPolice && _policeStoppedSince >= 0)
        {
            total = (long)(p.TicketSeconds * 1000);
            elapsed = now - _policeStoppedSince;
        }
        else
        {
            total = (long)((AiPolice ? p.ArriveTimeoutSeconds : p.TicketMaxWaitSeconds) * 1000);
            elapsed = now - _confirmedAt;
        }

        return (Math.Clamp(total - elapsed, 0, total), total);
    }

    public PursuitEvent Update(long now, in PursuitInput input, PoliceParams p)
    {
        if (Phase == PursuitPhase.Done) return PursuitEvent.None;
        if (!input.TargetPresent || !input.PoliceAlive) return End(PursuitEvent.Lost);

        // AI police past the slowing or standing player: it can't turn back
        if (AiPolice && input.TargetSpeedKph < p.DriveOffKph && input.PoliceBehindMeters < -ReachMeters(p))
        {
            if (_passedSince < 0) _passedSince = now;
            if (now - _passedSince >= PassedMilliseconds) return End(PursuitEvent.Cancelled);
        }
        else
        {
            _passedSince = -1;
        }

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

        // Stopped: the ticket once the police car stands behind; police players also after the longest wait, AI police
        // that don't come cancel the stop
        if (input.TargetSpeedKph > p.DriveOffKph) return End(PursuitEvent.Escaped);

        if (input.PoliceStopped)
        {
            if (_policeStoppedSince < 0) _policeStoppedSince = now;
        }
        else
        {
            _policeStoppedSince = -1;
        }

        if (_policeStoppedSince >= 0 && now - _policeStoppedSince >= (long)(p.TicketSeconds * 1000)) return End(PursuitEvent.Ticket);
        if (AiPolice)
            return _policeStoppedSince < 0 && now - _confirmedAt >= (long)(p.ArriveTimeoutSeconds * 1000) ? End(PursuitEvent.Cancelled) : PursuitEvent.None;
        return now - _confirmedAt >= (long)(p.TicketMaxWaitSeconds * 1000) ? End(PursuitEvent.Ticket) : PursuitEvent.None;
    }

    private PursuitEvent End(PursuitEvent e)
    {
        Phase = PursuitPhase.Done;
        return e;
    }
}
