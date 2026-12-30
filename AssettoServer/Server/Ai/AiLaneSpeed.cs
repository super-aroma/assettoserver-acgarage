using System;
using System.Collections.Generic;

namespace AssettoServer.Server.Ai;

/// <summary>Desired speed by lane: how much of RightLaneOffsetKph a lane gets, and the limit of heavy vehicles.</summary>
public static class AiLaneSpeed
{
    /// <summary>0 for the slowest lane, 1 for the fastest lane. Lane counts not listed get an even gradient.</summary>
    public static float Fraction(int index, int count, IReadOnlyDictionary<int, List<float>> fractions)
    {
        if (count <= 1 || index < 0 || index >= count) return 0;
        if (fractions.TryGetValue(count, out var list) && list.Count == count) return list[index];
        return (float)index / (count - 1);
    }

    /// <summary>Moves a value to its target at most <paramref name="rate"/> per second; at once with a rate of 0</summary>
    public static float Approach(float value, float target, float rate, float seconds)
    {
        if (rate <= 0) return target;
        float step = rate * seconds;
        return value < target ? MathF.Min(target, value + step) : MathF.Max(target, value - step);
    }

    /// <summary>Accelerating builds up gradually. Less acceleration and braking apply at once.</summary>
    public static float LimitJerk(float acceleration, float lastAcceleration, float maxJerk, float seconds) =>
        maxJerk <= 0 ? acceleration : MathF.Min(acceleration, MathF.Max(lastAcceleration, 0) + maxJerk * seconds);

    public static bool IsHeavy(string model, IReadOnlyList<string> heavyModels)
    {
        foreach (var part in heavyModels)
        {
            if (part.Length > 0 && model.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static float CapHeavy(float speed, float laneFraction, float slowLaneMax, float fastLaneMax) =>
        MathF.Min(speed, slowLaneMax + (fastLaneMax - slowLaneMax) * Math.Clamp(laneFraction, 0, 1));
}
