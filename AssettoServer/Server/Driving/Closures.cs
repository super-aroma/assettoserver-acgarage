using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Driving;

public enum ClosureKind : byte
{
    Breakdown = 1,
    Roadworks = 2
}

public enum ClosurePhase
{
    /// <summary>The cars drive to their places (traffic doesn't know about the closure yet)</summary>
    Arriving,
    /// <summary>All cars stand: AI traffic leaves the lane and slows down, players get the notice, cones are shown</summary>
    Placed,
    /// <summary>Over: the cones are gone, the cars indicate and drive off</summary>
    Leaving,
    Done
}

/// <summary>An AI car of a lane closure: where it stops and when it drives off (read by AiState on the AI threads)</summary>
public sealed class ClosureCar
{
    private long _stoppedAt;
    private long _leaveAt;

    public ClosureCar(Closure closure, int stopPointId, bool shoulder, float hazardsMeters)
    {
        Closure = closure;
        StopPointId = stopPointId;
        Shoulder = shoulder;
        HazardsMeters = hazardsMeters;
    }

    public Closure Closure { get; }
    /// <summary>Point of the closed lane where the car's centre stops</summary>
    public int StopPointId { get; }
    /// <summary>Moves towards the edge of the road once stopped (a broken-down car)</summary>
    public bool Shoulder { get; }
    /// <summary>The hazards come on this far before the place (m), and stay on while it stands</summary>
    public float HazardsMeters { get; }
    public AiState? State { get; internal set; }
    public byte Spawn { get; internal set; }
    /// <summary>Server time the car stood at its place, 0 = not yet (written by AiState)</summary>
    public long StoppedAt { get => Volatile.Read(ref _stoppedAt); set => Volatile.Write(ref _stoppedAt, value); }
    /// <summary>Server time the closure ended, 0 = not yet: hazards off, indicating towards the open lane, then it drives off</summary>
    public long LeaveAt { get => Volatile.Read(ref _leaveAt); set => Volatile.Write(ref _leaveAt, value); }

    /// <summary>The state still drives for this closure (not despawned or reused)</summary>
    public bool Alive => State is { Initialized: true } s && s.SpawnCounter == Spawn && s.Closure == this;
}

/// <summary>
/// A lane closure: the edge lane of a cross-section is blocked from <see cref="SitePointId"/> on for
/// <see cref="LengthMeters"/>. Distances along the road are measured to the site: + before it, - beside the blocked part
/// </summary>
public sealed class Closure
{
    public required int Id { get; init; }
    public required ClosureKind Kind { get; init; }
    /// <summary>Point of the closed lane where the blocked part starts (upstream end)</summary>
    public required int SitePointId { get; init; }
    /// <summary>The closed lane is the rightmost lane (else the leftmost)</summary>
    public required bool Right { get; init; }
    public required float LengthMeters { get; init; }
    public required Vector3 Position { get; init; }
    public required Vector3 Forward { get; init; }
    /// <summary>Points of the closed lane → distance to the site</summary>
    public required IReadOnlyDictionary<int, float> ClosedLane { get; init; }
    /// <summary>Points of all lanes of the road there → distance to the site</summary>
    public required IReadOnlyDictionary<int, float> Section { get; init; }
    public List<ClosureCar> Cars { get; } = new();
    public long StartedAt { get; init; }
    public long Duration { get; init; }
    public ClosurePhase Phase { get; set; }
    public long PlacedAt { get; set; }
    public long EndedAt { get; set; }
    /// <summary>Cones (roadworks): positions on the road, upstream first, and the arrow board</summary>
    public Vector3[] Cones { get; set; } = [];
    public Vector3 Arrow { get; set; }

    /// <summary>The blocked part and the zone after it in which traffic still passes slowly</summary>
    public bool IsBeside(float distance, float afterMeters) => distance <= 0 && distance >= -(LengthMeters + afterMeters);
}

/// <summary>A closure seen from a spline point: its distance to the site (m, + before it) and whether the point is in the closed lane</summary>
public readonly record struct ClosureAhead(Closure? Closure, float Distance, bool ClosedLane)
{
    public bool Found => Closure != null;
}

/// <summary>Where lane closures may go (ClosureParams), pure for unit tests</summary>
public static class ClosureSites
{
    private const int MaxSteps = 20000;
    private const float RadiusSampleMeters = 20;

    /// <summary>
    /// Why the lane of <paramref name="pointId"/> can't be closed from there on for <paramref name="lengthMeters"/>, null
    /// when it can: an edge lane of two or more lanes, the same lanes from <paramref name="beforeMeters"/> before to
    /// AwayFromJunctionsMeters after, no junction, merge or end of the lanes there, and nearly straight
    /// </summary>
    public static string? Reject(AiSpline spline, AiMerges? merges, int pointId, float lengthMeters, float beforeMeters, ClosureParams p)
    {
        var points = spline.Points;
        if (pointId < 0 || pointId >= points.Length) return "point";
        var lanes = spline.GetLanes(pointId);
        int count = lanes.Length;
        if (count < 2) return "lanes";
        int index = lanes.IndexOf(pointId);
        if (index != 0 && index != count - 1) return "edge";

        float after = lengthMeters + p.AwayFromJunctionsMeters;
        if (Check(spline, merges, pointId, count, index) is { } reason) return reason;
        // Before the site
        int current = pointId;
        float distance = 0;
        for (int steps = 0; distance < beforeMeters; steps++)
        {
            int previous = points[current].PreviousId;
            if (previous < 0 || steps > MaxSteps) return "end";
            distance += points[previous].Length;
            current = previous;
            if (Check(spline, merges, current, count, index) is { } r) return r;
        }

        // The site and after it
        current = pointId;
        distance = 0;
        for (int steps = 0; distance < after; steps++)
        {
            int next = points[current].NextId;
            if (next < 0 || steps > MaxSteps) return "end";
            distance += points[current].Length;
            current = next;
            if (Check(spline, merges, current, count, index) is { } r) return r;
        }

        // Nearly straight where the cars stand and the traffic passes (the approach may bend)
        float straightBefore = MathF.Min(beforeMeters, 150);
        if (MinRadius(spline, pointId, straightBefore, lengthMeters + 50) < p.MinRadiusMeters) return "curve";
        return null;
    }

    /// <summary>The cross-section of a point: as many lanes as at the site, the closed lane still at the edge, no junction or merge</summary>
    private static string? Check(AiSpline spline, AiMerges? merges, int id, int count, int index)
    {
        var section = spline.GetLanes(id);
        if (section.Length != count) return "lane_count";
        if (section.IndexOf(id) != index) return "edge";
        var points = spline.Points;
        foreach (int lane in section)
        {
            ref readonly var point = ref points[lane];
            if (point.JunctionStartId >= 0 || point.JunctionEndId >= 0) return "junction";
            if (merges is { Enabled: true } && merges.SegmentOf(lane) >= 0) return "merge";
        }
        return null;
    }

    /// <summary>Smallest radius of the lane (circles through points RadiusSampleMeters apart) from <paramref name="before"/> before to <paramref name="after"/> after the point</summary>
    public static float MinRadius(AiSpline spline, int pointId, float before, float after)
    {
        var points = spline.Points;
        int start = Walk(spline, pointId, -before, out _);
        var samples = new List<Vector3> { points[start].Position };
        float sinceSample = 0, total = 0;
        int current = start;
        for (int steps = 0; total < before + after && steps < MaxSteps; steps++)
        {
            int next = points[current].NextId;
            if (next < 0) break;
            sinceSample += points[current].Length;
            total += points[current].Length;
            current = next;
            if (sinceSample >= RadiusSampleMeters)
            {
                samples.Add(points[current].Position);
                sinceSample = 0;
            }
        }

        float min = float.PositiveInfinity;
        for (int i = 2; i < samples.Count; i++)
        {
            min = MathF.Min(min, Circumradius(samples[i - 2], samples[i - 1], samples[i]));
        }
        return min;
    }

    /// <summary>Radius of the circle through three points (horizontal and vertical bends alike), infinite on a line</summary>
    public static float Circumradius(Vector3 a, Vector3 b, Vector3 c)
    {
        float ab = Vector3.Distance(a, b), bc = Vector3.Distance(b, c), ca = Vector3.Distance(c, a);
        float area2 = Vector3.Cross(b - a, c - a).Length();
        return area2 < 1e-6f ? float.PositiveInfinity : ab * bc * ca / (2 * area2);
    }

    /// <summary>
    /// The point <paramref name="meters"/> along the lane from <paramref name="pointId"/> (negative: back), as far as the
    /// lane goes; <paramref name="walked"/> the distance actually covered (same sign)
    /// </summary>
    public static int Walk(AiSpline spline, int pointId, float meters, out float walked)
    {
        var points = spline.Points;
        int current = pointId;
        walked = 0;
        for (int steps = 0; steps < MaxSteps; steps++)
        {
            if (meters >= 0)
            {
                if (walked >= meters) break;
                int next = points[current].NextId;
                if (next < 0) break;
                walked += points[current].Length;
                current = next;
            }
            else
            {
                if (walked <= meters) break;
                int previous = points[current].PreviousId;
                if (previous < 0) break;
                walked -= points[previous].Length;
                current = previous;
            }
        }
        return current;
    }

    /// <summary>
    /// Distances to the site of the points of one lane, from <paramref name="beforeMeters"/> before the point to
    /// <paramref name="afterMeters"/> after it (the point itself at 0)
    /// </summary>
    public static void MapLane(AiSpline spline, int pointId, float beforeMeters, float afterMeters, Dictionary<int, float> into)
    {
        var points = spline.Points;
        into[pointId] = 0;
        int current = pointId;
        float distance = 0;
        for (int steps = 0; steps < MaxSteps && distance < beforeMeters; steps++)
        {
            int previous = points[current].PreviousId;
            if (previous < 0) break;
            distance += points[previous].Length;
            current = previous;
            into[current] = distance;
        }

        current = pointId;
        distance = 0;
        for (int steps = 0; steps < MaxSteps && distance < afterMeters; steps++)
        {
            int next = points[current].NextId;
            if (next < 0) break;
            distance += points[current].Length;
            current = next;
            into[current] = -distance;
        }
    }

    /// <summary>Kilometres of road (each cross-section once): sets how many closures there may be at a time</summary>
    public static double RoadKm(AiSpline spline)
    {
        var points = spline.Points;
        double meters = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var lanes = spline.GetLanes(i);
            if (lanes.Length > 0 ? lanes[0] == i : true) meters += points[i].Length;
        }
        return meters / 1000;
    }

    /// <summary>Closures at a time: one per KmPerClosure of road, 1 to MaxClosures</summary>
    public static int Target(double roadKm, ClosureParams p) => Math.Clamp((int)Math.Ceiling(roadKm / p.KmPerClosure), 1, p.MaxClosures);
}
