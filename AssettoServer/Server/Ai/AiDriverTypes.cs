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
    Police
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

    /// <summary>Police only where it stops players (official servers, Driving.Police): elsewhere a police slot is Normal traffic</summary>
    public static AiDriverType Effective(AiDriverType type, bool policeEnabled) =>
        type == AiDriverType.Police && !policeEnabled ? AiDriverType.Normal : type;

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
/// Jerk: the timeline while held up by the same car — flashing, honking, then passing on the slow lane side.
/// The leader is any object that identifies the car ahead (AiState or EntryCar of a player).
/// </summary>
public struct AiTailgate
{
    private object? _leader;
    private long _since;

    public readonly object? Leader => _leader;

    /// <summary>Call every obstacle detection tick with the car holding this one up, null if none</summary>
    public void Update(long now, object? heldUpBy)
    {
        if (heldUpBy == null)
        {
            _leader = null;
            _since = 0;
            return;
        }

        if (!ReferenceEquals(heldUpBy, _leader))
        {
            _leader = heldUpBy;
            _since = now;
        }
    }

    public readonly float Seconds(long now) => _leader == null ? 0 : (now - _since) / 1000.0f;

    /// <summary>High beam on: from FlashAfterSeconds, every FlashRepeatSeconds two short flashes</summary>
    public readonly bool HighBeam(long now, TailgatingParams p)
    {
        float t = Seconds(now) - p.FlashAfterSeconds;
        if (_leader == null || t < 0) return false;

        float inCycle = p.FlashRepeatSeconds > 0 ? t % p.FlashRepeatSeconds : t;
        return inCycle < 0.25f || (inCycle >= 0.5f && inCycle < 0.75f);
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
