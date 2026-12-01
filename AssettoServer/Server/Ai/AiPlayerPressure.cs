using System;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Ai;

/// <summary>
/// Yielding to players (YieldParams): tracks whether a player has been following an AI car closely for long enough.
/// While active the car drives a little faster and prefers a lane change towards the slow lane, see AiState.
/// Pure state machine without references to the server, so it can be unit tested.
/// </summary>
public struct AiPlayerPressure
{
    private bool _pressed;
    private long _pressedSince;
    private bool _active;
    private long _activeUntil;

    /// <summary>The car is yielding: pressure lasted long enough, or ended less than HoldSeconds ago</summary>
    public readonly bool IsActive(long now) => _active && now < _activeUntil;

    public void Reset()
    {
        _pressed = false;
        _pressedSince = 0;
        _active = false;
        _activeUntil = 0;
    }

    /// <summary>
    /// Whether a car in this lane yields at all. It needs a slower lane it can move over to. With
    /// <paramref name="passingLaneOnly"/> only the passing lane yields (no lane on the fast side): in Japan only the
    /// rightmost lane is for passing, the middle lane of three is a normal lane.
    /// </summary>
    public static bool CanYieldInLane(bool slowerLaneUsable, bool fasterLaneExists, bool passingLaneOnly) =>
        slowerLaneUsable && (!passingLaneOnly || !fasterLaneExists);

    /// <summary>
    /// A player counts as pressing when it is the nearest car behind in the same lane, closer than its time gap
    /// (but never further than MaxGapMeters) and not clearly slower than this car.
    /// </summary>
    public static bool IsPressing(bool playerBehind, float gap, float playerSpeed, float ownSpeed, YieldParams yieldParams)
    {
        if (!playerBehind) return false;

        float maxGap = MathF.Min(yieldParams.MaxGapMeters, MathF.Max(yieldParams.MinGapMeters, playerSpeed * yieldParams.TimeGapSeconds));
        return gap <= maxGap && playerSpeed >= ownSpeed * yieldParams.MinPlayerSpeedRatio;
    }

    /// <summary>
    /// Call at a fixed interval. Returns true on the update where the car starts yielding.
    /// </summary>
    public bool Update(long now, bool playerBehind, float gap, float playerSpeed, float ownSpeed, YieldParams yieldParams)
    {
        if (!IsPressing(playerBehind, gap, playerSpeed, ownSpeed, yieldParams))
        {
            _pressed = false;
            if (_active && now >= _activeUntil) _active = false;
            return false;
        }

        if (!_pressed)
        {
            _pressed = true;
            _pressedSince = now;
        }

        if (now - _pressedSince < (long)(yieldParams.MinSecondsBehind * 1000)) return false;

        bool wasActive = IsActive(now);
        _active = true;
        _activeUntil = now + (long)(yieldParams.HoldSeconds * 1000);
        return !wasActive;
    }
}
