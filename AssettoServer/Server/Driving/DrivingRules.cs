using System;
using System.Collections.Generic;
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
    /// <summary>Car tiers bought with money (later)</summary>
    public List<string> Tiers { get; set; } = new();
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

    /// <summary>The player is in the lane on the slow side or beyond it (shoulder), from its distance towards the slow side from that lane's centre</summary>
    public static bool IsPullOverPlace(bool singleLane, float lateralTowardsSlowSide, float laneWidth) =>
        singleLane || lateralTowardsSlowSide >= -laneWidth / 2;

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
