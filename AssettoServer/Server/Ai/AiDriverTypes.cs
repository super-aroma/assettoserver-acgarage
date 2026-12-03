using System;
using System.Collections.Generic;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Server.Ai;

/// <summary>AI driver types (ACGarage, DriverTypeParams). Normal is the default.</summary>
public enum AiDriverType
{
    Normal,
    Reserved,
    Fast,
    Sunday,
    Jerk,
    /// <summary>Unmarked police car (Driving.Police, official servers only), never picked by share: tag its slots with police alone</summary>
    Police,
    /// <summary>
    /// Work vehicle of the roadworks (Driving.Closures, official servers only): a slot tag, tag its slots with work alone.
    /// They drive as Normal traffic until a lane closure takes them
    /// </summary>
    Work
}

/// <summary>Pure helpers for driver types, kept apart from AiState for unit tests.</summary>
public static class AiDriverTypes
{
    /// <summary>Lower case name, as in the entry list (AI_DRIVER_TYPES) and the trace</summary>
    public static string Name(AiDriverType type) => type switch
    {
        AiDriverType.Reserved => "reserved",
        AiDriverType.Fast => "fast",
        AiDriverType.Sunday => "sunday",
        AiDriverType.Jerk => "jerk",
        AiDriverType.Police => "police",
        AiDriverType.Work => "work",
        _ => "normal"
    };

    /// <summary>"reserved,normal" → the types; unknown names are skipped, duplicates removed. Empty or null → none.</summary>
    public static IReadOnlyList<AiDriverType> Parse(string? text)
    {
        var types = new List<AiDriverType>();
        if (string.IsNullOrWhiteSpace(text)) return types;

        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            AiDriverType? type = part.ToLowerInvariant() switch
            {
                "normal" => AiDriverType.Normal,
                "reserved" => AiDriverType.Reserved,
                "fast" => AiDriverType.Fast,
                "sunday" => AiDriverType.Sunday,
                "jerk" => AiDriverType.Jerk,
                "police" => AiDriverType.Police,
                "work" => AiDriverType.Work,
                _ => null
            };
            if (type is { } t && !types.Contains(t)) types.Add(t);
        }

        return types;
    }

    /// <summary>
    /// One of the allowed types, weighted by their shares. None allowed → Normal; all allowed shares zero → equal chances.
    /// <paramref name="random01"/> is uniform in [0, 1).
    /// </summary>
    public static AiDriverType Pick(IReadOnlyList<AiDriverType> allowed, DriverTypeParams p, float random01)
    {
        if (allowed.Count == 0) return AiDriverType.Normal;

        float total = 0;
        foreach (var type in allowed) total += MathF.Max(0, p.Get(type).Share);
        if (total <= 0) return allowed[Math.Clamp((int)(random01 * allowed.Count), 0, allowed.Count - 1)];

        float x = random01 * total;
        foreach (var type in allowed)
        {
            x -= MathF.Max(0, p.Get(type).Share);
            if (x < 0) return type;
        }

        return allowed[^1];
    }

    /// <summary>
    /// Police only where it stops players (official servers, Driving.Police): elsewhere a police slot is Normal traffic.
    /// A work vehicle is Normal traffic (a lane closure takes it, ClosureService)
    /// </summary>
    public static AiDriverType Effective(AiDriverType type, bool policeEnabled) =>
        (type == AiDriverType.Police && !policeEnabled) || type == AiDriverType.Work ? AiDriverType.Normal : type;

    /// <summary>
    /// Desired speed while a car behind presses (m/s): rises by <paramref name="kphPerSecond"/> from
    /// <paramref name="baseSpeed"/>, by at most <paramref name="boostKph"/>, and not above <paramref name="capKph"/>.
    /// A car already at or above the cap keeps its speed.
    /// </summary>
    public static float PressedDesiredSpeed(float baseSpeed, float pressedSeconds, float boostKph, float kphPerSecond, float capKph)
    {
        float cap = capKph / 3.6f;
        if (baseSpeed >= cap || boostKph <= 0 || pressedSeconds <= 0) return baseSpeed;

        float boost = MathF.Min(boostKph, MathF.Max(0, kphPerSecond) * pressedSeconds) / 3.6f;
        return MathF.Min(baseSpeed + boost, cap);
    }
}

/// <summary>
/// Overtaking a car that holds this one up (DriverTypeParams): when, into which lane, and the gaps it needs.
/// Pure helpers kept apart from AiState for unit tests. Speeds in m/s.
/// </summary>
public static class AiOvertaking
{
    /// <summary>The leader is markedly slower than the desired speed (SlowLeaderMarginKph)</summary>
    public static bool IsMarkedlySlower(float desiredSpeed, float leaderSpeed, DriverTypeParams p) =>
        leaderSpeed <= desiredSpeed - p.SlowLeaderMarginKph / 3.6f;

    /// <summary>Held up this long the car wants to overtake: the time of its type, behind a markedly slower car at most SlowLeaderOvertakeAfterSeconds</summary>
    public static float OvertakeAfterSeconds(float typeSeconds, bool markedlySlower, DriverTypeParams p) =>
        markedlySlower ? MathF.Min(typeSeconds, p.SlowLeaderOvertakeAfterSeconds) : typeSeconds;

    /// <summary>
    /// Overtaking into a lane towards the slow side (passing on the inside): only behind a markedly slower car, with
    /// PassOnSlowSide, and not for drivers with their own way of doing it (Jerk) or none (Police).
    /// </summary>
    public static bool MayPassOnSlowSide(AiDriverType type, bool markedlySlower, DriverTypeParams p) =>
        p.PassOnSlowSide && markedlySlower && type is not (AiDriverType.Jerk or AiDriverType.Police);

    // Passing takes at least this speed difference to the holder (m/s), else it would never end
    private const float MinPassSpeedDifference = 1.5f;
    // Gap to the car ahead in the new lane once past the holder (m)
    private const float PassEndGapMeters = 2.0f;
    // Passing: it gets to the holder's speed plus this share of the difference to its desired speed, accelerating at about
    // this rate (m/s^2, the following model accelerates less and less towards the desired speed)
    private const float PassSpeedShare = 0.75f;
    private const float PassAccelerationMs2 = 1.0f;

    /// <summary>
    /// A neighbour lane gets the car past the one holding it up: it gets PassAheadMeters ahead of the holder's front before it
    /// catches up with the car ahead in that lane. It moves over at the holder's speed for <paramref name="startSeconds"/>,
    /// then accelerates towards <paramref name="desiredSpeed"/> (PassSpeedShare of the difference, PassAccelerationMs2).
    /// Gaps are from this car's front, speeds in m/s.
    /// </summary>
    /// <param name="holderFront">Gap to the holder plus its length: where its front is</param>
    public static bool LaneLetsPass(bool hasLeader, float leaderGap, float leaderSpeed, float holderFront, float holderSpeed, float desiredSpeed,
        float startSeconds, DriverTypeParams p)
    {
        if (!hasLeader) return true;

        float speedDifference = MathF.Max(MinPassSpeedDifference, (desiredSpeed - holderSpeed) * PassSpeedShare);
        // Distance to gain on the holder, and what it gains while accelerating
        float gain = MathF.Max(0, holderFront) + p.PassAheadMeters;
        float accelerationGain = speedDifference * speedDifference / (2 * PassAccelerationMs2);
        float passSeconds = MathF.Max(0, startSeconds) + (accelerationGain >= gain
            ? MathF.Sqrt(2 * gain / PassAccelerationMs2)
            : speedDifference / PassAccelerationMs2 + (gain - accelerationGain) / speedDifference);
        // Past the holder it is gain further than the holder has driven; the car ahead must still be in front then
        return leaderGap >= (holderSpeed - leaderSpeed) * passSeconds + gain + PassEndGapMeters;
    }

    /// <summary>
    /// Moving to the slow lane behind a car there that is slower than the desired speed (HeldUpMarginKph) and that it would
    /// catch up with within <paramref name="minSeconds"/>: it would only have to overtake again. 0 = never.
    /// </summary>
    public static bool WouldSoonBeHeldUp(float leaderGap, float leaderSpeed, float desiredSpeed, float minSeconds, DriverTypeParams p)
    {
        float closing = desiredSpeed - leaderSpeed;
        return minSeconds > 0 && closing > p.HeldUpMarginKph / 3.6f && leaderGap < closing * minSeconds;
    }

    /// <summary>
    /// Minimum gap between two cars for a lane change: standstill gap plus <paramref name="gapSeconds"/> at the speed of the
    /// rear car. With <paramref name="openingSeconds"/> a gap that opens up (front car faster) only needs that size after
    /// this time, never less than the standstill gap.
    /// </summary>
    public static float MinLaneChangeGap(float standstillGap, float rearSpeed, float frontSpeed, float gapSeconds, float openingSeconds)
    {
        float gap = standstillGap + MathF.Max(0, rearSpeed) * gapSeconds;
        if (openingSeconds > 0 && frontSpeed > rearSpeed) gap -= (frontSpeed - rearSpeed) * openingSeconds;
        return MathF.Max(standstillGap, gap);
    }
}

/// <summary>
/// Horn and headlight flashes of one player, from its status flags sampled at the obstacle detection rate.
/// Edges counted as a flash, as RaceChallengePlugin does: lights coming on, or the high beam going off;
/// also the high beam coming on (CSP setups that flash from low beam).
/// </summary>
public struct AiSignalDetector
{
    private CarStatusFlags _last;
    private bool _sampled;

    /// <summary>Server time of the last horn or flash, 0 if none</summary>
    public long LastSignal { get; private set; }

    public void Sample(long now, CarStatusFlags flags)
    {
        const CarStatusFlags lights = CarStatusFlags.LightsOn, lowBeam = CarStatusFlags.HighBeamsOff;
        if (_sampled)
        {
            bool lightsOn = (_last & lights) == 0 && (flags & lights) != 0;
            bool highBeamOff = (_last & lowBeam) == 0 && (flags & lowBeam) != 0;
            bool highBeamOn = (flags & lights) != 0 && (flags & lowBeam) == 0 && !((_last & lights) != 0 && (_last & lowBeam) == 0);
            if (lightsOn || highBeamOff || highBeamOn) LastSignal = now;
        }
        if ((flags & CarStatusFlags.Horn) != 0) LastSignal = now;

        _last = flags;
        _sampled = true;
    }

    public readonly bool SignalledSince(long since) => LastSignal > 0 && LastSignal >= since;
}

/// <summary>
/// The timeline while held up by the same car (overtaking; Jerk: flashing, honking, then passing on the slow lane side).
/// The leader is any object that identifies the car ahead (AiState or EntryCar of a player). A leader that doesn't hold the
/// car up for a moment (the following model at the edge of following it) keeps its timeline for GraceMilliseconds.
/// </summary>
public struct AiTailgate
{
    public const long GraceMilliseconds = 1500;

    private object? _leader;
    private long _since;
    private long _lastSeen;

    public readonly object? Leader => _leader;

    /// <summary>Call every obstacle detection tick with the car holding this one up, null if none</summary>
    public void Update(long now, object? heldUpBy)
    {
        if (heldUpBy == null)
        {
            if (_leader != null && now - _lastSeen > GraceMilliseconds)
            {
                _leader = null;
                _since = 0;
            }
            return;
        }

        if (!ReferenceEquals(heldUpBy, _leader))
        {
            _leader = heldUpBy;
            _since = now;
        }
        _lastSeen = now;
    }

    public readonly float Seconds(long now) => _leader == null ? 0 : (now - _since) / 1000.0f;

    /// <summary>
    /// High beam on, rapid flashing in bursts (鬼パッシング): from FlashAfterSeconds a round every FlashRepeatSeconds of
    /// FlashBurstsPerRound bursts, FlashBurstGapSeconds apart, each FlashBurstCount flashes of FlashOnSeconds with
    /// FlashOffSeconds between them; dark for the rest of the round. Sampled at every status update of the car.
    /// </summary>
    public readonly bool HighBeam(long now, TailgatingParams p)
    {
        if (!TryGetFlashRound(now, p, out long inRound)) return false;

        var f = new FlashTiming(p);
        long burstIndex = inRound / (f.Burst + f.Gap);
        if (burstIndex >= f.Bursts) return false;

        long inBurst = inRound - burstIndex * (f.Burst + f.Gap);
        return inBurst < f.Burst && inBurst % (f.On + f.Off) < f.On;
    }

    /// <summary>
    /// In the flashing part of a round, from its first flash to the end of its last, the pauses between the bursts
    /// included: for the car ahead, which looks at the obstacle detection rate and could miss a single short flash
    /// </summary>
    public readonly bool Flashing(long now, TailgatingParams p) =>
        TryGetFlashRound(now, p, out long inRound) && inRound < new FlashTiming(p).Round;

    /// <summary>Time since the start of the current flash round (ms), false before FlashAfterSeconds or without a leader</summary>
    private readonly bool TryGetFlashRound(long now, TailgatingParams p, out long inRound)
    {
        inRound = now - _since - Milliseconds(p.FlashAfterSeconds);
        if (_leader == null || inRound < 0) return false;

        long repeat = Milliseconds(p.FlashRepeatSeconds);
        if (repeat > 0) inRound %= repeat;
        return true;
    }

    private static long Milliseconds(float seconds) => (long)MathF.Round(seconds * 1000);

    /// <summary>The flash pattern in whole milliseconds, so the windows are exact</summary>
    private readonly struct FlashTiming
    {
        public readonly long On, Off, Gap, Burst, Round;
        public readonly int Bursts;

        public FlashTiming(TailgatingParams p)
        {
            On = Math.Max(1, Milliseconds(p.FlashOnSeconds));
            Off = Math.Max(0, Milliseconds(p.FlashOffSeconds));
            Gap = Math.Max(0, Milliseconds(p.FlashBurstGapSeconds));
            Bursts = Math.Max(1, p.FlashBurstsPerRound);
            int count = Math.Max(1, p.FlashBurstCount);
            // First flash on to the end of the last one
            Burst = count * On + (count - 1) * Off;
            Round = Bursts * Burst + (Bursts - 1) * Gap;
        }
    }

    /// <summary>Horn on: from HornAfterSeconds, half a second every HornRepeatSeconds</summary>
    public readonly bool Horn(long now, TailgatingParams p)
    {
        float t = Seconds(now) - p.HornAfterSeconds;
        if (_leader == null || t < 0) return false;

        float inCycle = p.HornRepeatSeconds > 0 ? t % p.HornRepeatSeconds : t;
        return inCycle < 0.5f;
    }

    /// <summary>Signalled the leader (flash or horn) at least once</summary>
    public readonly bool HasSignalled(long now, TailgatingParams p) =>
        _leader != null && Seconds(now) >= MathF.Min(p.FlashAfterSeconds, p.HornAfterSeconds);

    public readonly bool WantsUndertake(long now, TailgatingParams p) => _leader != null && Seconds(now) >= p.UndertakeAfterSeconds;
}
