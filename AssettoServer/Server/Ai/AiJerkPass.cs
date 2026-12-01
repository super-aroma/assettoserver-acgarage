using System;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Ai;

/// <summary>Jerk: the show against the car it passed on the slow side (TailgatingParams)</summary>
public enum AiJerkShow
{
    None,
    /// <summary>幅寄せ: moves towards the car while alongside it, keeping SqueezeMinClearanceMeters</summary>
    Squeeze,
    /// <summary>Brakes in front of the car after cutting back in</summary>
    BrakeCheck
}

/// <summary>The car a Jerk passes, as far as the show is concerned. Speed in m/s</summary>
public readonly record struct AiJerkTarget(bool IsPlayer, bool IsPolice, float Speed);

/// <summary>
/// Jerk passing the car it tailgated (TailgatingParams). <see cref="Begin"/> when it moves out to the slow side; AiState
/// then cuts back in front of that car as soon as it is past it, and with ShowChance there is one show: a squeeze while
/// alongside or a brake check after cutting back in. Each kind has its own cooldown, kept from pass to pass, so a car
/// doesn't do it again and again. Shows only against players, never against police or a car below ShowMinSpeedKph.
/// Pure: time and random numbers come from the caller, for unit tests.
/// </summary>
public struct AiJerkPass
{
    private long _until;
    private long _cutInAt;
    private long _squeezeUntil;
    private long _squeezeReadyAt;
    private long _brakeCheckReadyAt;

    /// <summary>The car being passed (AiState or EntryCar of a player), null if none</summary>
    public object? Target { get; private set; }

    /// <summary>The show still to come in this pass</summary>
    public AiJerkShow Show { get; private set; }

    public readonly bool IsActive(long now) => Target != null && now < _until;

    /// <summary>Has cut back in front of the target</summary>
    public readonly bool HasCutIn => _cutInAt > 0;

    public readonly bool IsSqueezing(long now) => now < _squeezeUntil;

    /// <summary>A show against this car is allowed: a player, not police, not stopped or crawling</summary>
    public static bool CanShow(in AiJerkTarget target, TailgatingParams p) =>
        target.IsPlayer && !target.IsPolice && target.Speed >= p.ShowMinSpeedKph / 3.6f;

    /// <summary>
    /// Starts passing <paramref name="target"/> and picks the show: with ShowChance (<paramref name="chanceRoll"/>) a
    /// squeeze or, by SqueezeShare (<paramref name="kindRoll"/>), a brake check; none if that kind is still cooling down.
    /// Rolls are uniform in [0, 1).
    /// </summary>
    public void Begin(long now, object target, in AiJerkTarget info, TailgatingParams p, float chanceRoll, float kindRoll)
    {
        Target = target;
        _until = now + (long)(p.PassMemorySeconds * 1000);
        _cutInAt = 0;
        _squeezeUntil = 0;
        Show = AiJerkShow.None;
        if (!CanShow(info, p) || chanceRoll >= p.ShowChance) return;

        var kind = kindRoll < p.SqueezeShare ? AiJerkShow.Squeeze : AiJerkShow.BrakeCheck;
        long readyAt = kind == AiJerkShow.Squeeze ? _squeezeReadyAt : _brakeCheckReadyAt;
        if (now >= readyAt) Show = kind;
    }

    /// <summary>Squeeze: starts once the Jerk is alongside the target (the caller decides). True when it starts</summary>
    public bool TryStartSqueeze(long now, bool alongside, in AiJerkTarget info, TailgatingParams p)
    {
        if (Show != AiJerkShow.Squeeze || !IsActive(now) || HasCutIn || !alongside || !CanShow(info, p)) return false;

        Show = AiJerkShow.None;
        _squeezeUntil = now + (long)(p.SqueezeSeconds * 1000);
        _squeezeReadyAt = now + (long)(p.SqueezeCooldownSeconds * 1000);
        return true;
    }

    /// <summary>Ends a squeeze early (the target slowed down or is no longer beside it)</summary>
    public void StopSqueeze() => _squeezeUntil = 0;

    /// <summary>The lane change back in front of the target has ended. A squeeze that never found the target alongside is dropped</summary>
    public void OnCutIn(long now)
    {
        if (Target == null) return;
        _cutInAt = now;
        _squeezeUntil = 0;
        if (Show == AiJerkShow.Squeeze) Show = AiJerkShow.None;
    }

    /// <summary>
    /// Brake check after cutting back in: once the target right behind (<paramref name="targetBehind"/>) has a time gap of
    /// BrakeCheckMinGapSeconds, within BrakeCheckWindowSeconds of the cut-in. True when it starts.
    /// </summary>
    public bool TryStartBrakeCheck(long now, bool targetBehind, float gap, in AiJerkTarget info, TailgatingParams p)
    {
        if (Show != AiJerkShow.BrakeCheck || !IsActive(now) || !HasCutIn) return false;
        if (now > _cutInAt + (long)(p.BrakeCheckWindowSeconds * 1000))
        {
            Show = AiJerkShow.None;
            return false;
        }

        if (!targetBehind || !CanShow(info, p) || gap < info.Speed * p.BrakeCheckMinGapSeconds) return false;

        Show = AiJerkShow.None;
        _brakeCheckReadyAt = now + (long)(p.BrakeCheckCooldownSeconds * 1000);
        return true;
    }

    /// <summary>The pass is over: cut back in with no show left, or the target forgotten</summary>
    public readonly bool IsDone(long now) => Target != null && (now >= _until || (HasCutIn && Show == AiJerkShow.None && !IsSqueezing(now)));

    /// <summary>Forgets the target; the cooldowns stay</summary>
    public void End()
    {
        Target = null;
        Show = AiJerkShow.None;
        _until = 0;
        _cutInAt = 0;
        _squeezeUntil = 0;
    }

    /// <summary>
    /// Squeeze: how far to move towards the target (m, from the own lane centre) so that SqueezeMinClearanceMeters stays
    /// between the bodies. <paramref name="lateralFromLaneCentre"/>: target centre from the own lane centre, both cars
    /// <paramref name="carWidth"/> wide. 0 if the target is already that close.
    /// </summary>
    public static float SqueezeOffset(float lateralFromLaneCentre, float carWidth, TailgatingParams p) =>
        Math.Clamp(MathF.Abs(lateralFromLaneCentre) - carWidth - p.SqueezeMinClearanceMeters, 0, p.SqueezeMeters);

    /// <summary>Squeeze: speed that keeps the Jerk alongside: the target's speed, corrected by the distance along the road (target ahead = positive, m)</summary>
    public static float PaceSpeed(float targetSpeed, float longitudinal) => MathF.Max(0, targetSpeed + 0.5f * Math.Clamp(longitudinal, -6, 6));
}
