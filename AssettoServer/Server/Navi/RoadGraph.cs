using System;
using System.Collections.Generic;
using System.Numerics;

namespace AssettoServer.Server.Navi;

public enum RoadNodeKind : byte
{
    /// <summary>One road in, one out, the same lane count (two lane files joined end to end, a closed loop)</summary>
    Pass,
    /// <summary>The same road, the lane count changes</summary>
    Lanes,
    Diverge,
    Merge,
    /// <summary>Several roads in and several out</summary>
    Cross,
    End,
    Start
}

[Flags]
public enum RoadEdgeFlags : byte
{
    None = 0,
    /// <summary>One lane that leaves or joins a wider road</summary>
    Ramp = 1,
    /// <summary>Every way on from here ends within <see cref="RoadGraphBuilder.StubMeters"/>: a stub that leaves the network</summary>
    DeadEnd = 2,
    /// <summary>A surface street (<see cref="RoadClasses"/>): set in the graph answer, never by the builder</summary>
    Surface = 4
}

/// <summary>A position on the graph: the lane point it was snapped to, the edge of that lane and the distance along the edge's line</summary>
public readonly record struct RoadSnap(int Point, int Edge, float Offset, float Distance);

/// <summary>
/// ACGarage (Navi): the road network of the AI spline for the in-game navigation. An edge is a carriageway piece: the
/// lanes that run side by side in one direction, between two places where that set changes (a lane starts or ends, a
/// road leaves or joins). Edges are connected the way their lanes are (NextId and junctions), so a route never goes
/// against the traffic. Built once by <see cref="RoadGraphBuilder"/>; everything is in flat arrays.
/// </summary>
public sealed class RoadGraph
{
    /// <summary>Changes when the builder or the format of the graph answer does: part of the hash the client caches by</summary>
    public const int Version = 2;

    /// <summary>Douglas-Peucker tolerances of the line levels (m): 0 is the line itself, 1 and 2 are subsets for wider zooms</summary>
    public static readonly float[] LevelTolerances = [1f, 5f, 25f];

    public int EdgeCount => EdgeLength.Length;
    public int NodeCount => NodeKind.Length;
    public int PointCount => PointPosition.Length;

    // Edges
    /// <summary>Length of the edge's line (m)</summary>
    public float[] EdgeLength { get; init; } = [];
    public byte[] EdgeLanes { get; init; } = [];
    public RoadEdgeFlags[] EdgeFlags { get; init; } = [];
    public int[] EdgeFrom { get; init; } = [];
    public int[] EdgeTo { get; init; } = [];
    /// <summary>Centre line of the lanes, simplified to <see cref="LevelTolerances"/>[0]</summary>
    public Vector3[][] EdgeLine { get; init; } = [];
    /// <summary>Distance along the line at each of its vertices</summary>
    public float[][] EdgeLineDistance { get; init; } = [];
    /// <summary>Per vertex: the highest level that still has it (0..2)</summary>
    public byte[][] EdgeLineLevel { get; init; } = [];
    /// <summary>The longest way from the end of the edge to where the road ends (m), infinite when it does not end</summary>
    public float[] EdgeTail { get; init; } = [];
    /// <summary>Lanes at the left and right side of the edge that end with it (a lane drop, the end of an on-ramp's lane)</summary>
    public byte[] EdgeEndsLeft { get; init; } = [];
    public byte[] EdgeEndsRight { get; init; } = [];

    // Edge to edge (lane topology), as two CSR lists
    public int[] OutStart { get; init; } = [0];
    public int[] OutEdge { get; init; } = [];
    /// <summary>Lanes of the source edge that lead to that edge: how many, and the first and last of them counted from the left (0-based)</summary>
    public byte[] OutLaneCount { get; init; } = [];
    public byte[] OutLaneFirst { get; init; } = [];
    public byte[] OutLaneLast { get; init; } = [];
    public int[] InStart { get; init; } = [0];
    public int[] InEdge { get; init; } = [];

    // Nodes
    public RoadNodeKind[] NodeKind { get; init; } = [];
    public Vector3[] NodePosition { get; init; } = [];

    // Lane points (for snapping a position to a lane)
    public Vector3[] PointPosition { get; init; } = [];
    public int[] PointSegment { get; init; } = [];
    public int[] SegmentFirst { get; init; } = [];
    public int[] SegmentLast { get; init; } = [];
    public int[] SegmentEdge { get; init; } = [];
    /// <summary>Lane of the segment in its edge, from the left (0-based)</summary>
    public byte[] SegmentLane { get; init; } = [];
    internal PointGrid Grid { get; init; } = PointGrid.Empty;

    public float LaneWidth { get; init; } = 3;
    public double TotalLengthMeters { get; init; }
    public long BuildMilliseconds { get; init; }

    public ReadOnlySpan<int> Out(int edge) => OutEdge.AsSpan(OutStart[edge], OutStart[edge + 1] - OutStart[edge]);
    public ReadOnlySpan<int> In(int edge) => InEdge.AsSpan(InStart[edge], InStart[edge + 1] - InStart[edge]);

    public int OutIndex(int from, int to)
    {
        for (int i = OutStart[from]; i < OutStart[from + 1]; i++)
        {
            if (OutEdge[i] == to) return i;
        }

        return -1;
    }

    public int CountNodes(RoadNodeKind kind)
    {
        int count = 0;
        foreach (var k in NodeKind)
        {
            if (k == kind) count++;
        }

        return count;
    }

    /// <summary>Direction of travel of a lane point (unit vector in x/z), zero for a lane of one point</summary>
    public Vector3 PointDirection(int point)
    {
        int segment = PointSegment[point];
        int a = point, b = point + 1;
        if (b > SegmentLast[segment])
        {
            a = point - 1;
            b = point;
        }

        if (a < SegmentFirst[segment]) return Vector3.Zero;
        var d = PointPosition[b] - PointPosition[a];
        d.Y = 0;
        float length = d.Length();
        return length > 1e-4f ? d / length : Vector3.Zero;
    }

    /// <summary>Position on an edge's line at a distance from its start</summary>
    public Vector3 PositionAt(int edge, float offset)
    {
        var line = EdgeLine[edge];
        var distance = EdgeLineDistance[edge];
        if (line.Length == 1 || offset <= 0) return line[0];
        if (offset >= distance[^1]) return line[^1];
        int i = SegmentIndex(distance, offset);
        float span = distance[i + 1] - distance[i];
        return span > 1e-6f ? Vector3.Lerp(line[i], line[i + 1], (offset - distance[i]) / span) : line[i];
    }

    /// <summary>Direction of an edge's line (unit vector in x/z) between two distances from its start</summary>
    public Vector3 DirectionBetween(int edge, float from, float to)
    {
        float length = EdgeLength[edge];
        from = Math.Clamp(from, 0, length);
        to = Math.Clamp(to, 0, length);
        var d = PositionAt(edge, to) - PositionAt(edge, from);
        d.Y = 0;
        if (d.Length() < 0.05f)
        {
            // Too short a piece: the whole line
            d = EdgeLine[edge][^1] - EdgeLine[edge][0];
            d.Y = 0;
        }

        float l = d.Length();
        return l > 1e-4f ? d / l : Vector3.Zero;
    }

    /// <summary>Index of the line piece that holds the distance: distance[i] &lt;= offset &lt; distance[i + 1]</summary>
    internal static int SegmentIndex(float[] distance, float offset)
    {
        int lo = 0, hi = distance.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (distance[mid] <= offset) lo = mid;
            else hi = mid - 1;
        }

        return Math.Max(0, lo);
    }

    /// <summary>The place on an edge's line that is closest to a position: distance from the start of the edge, and how far off the line</summary>
    public (float Offset, float Distance) Project(int edge, Vector3 position)
    {
        var line = EdgeLine[edge];
        var distance = EdgeLineDistance[edge];
        if (line.Length == 1) return (0, Vector3.Distance(line[0], position));

        float best = float.MaxValue, bestOffset = 0;
        for (int i = 0; i < line.Length - 1; i++)
        {
            var a = line[i];
            var ab = line[i + 1] - a;
            float lengthSquared = ab.LengthSquared();
            float t = lengthSquared > 1e-9f ? Math.Clamp(Vector3.Dot(position - a, ab) / lengthSquared, 0, 1) : 0;
            float d = Vector3.DistanceSquared(position, a + ab * t);
            if (d < best)
            {
                best = d;
                bestOffset = distance[i] + (distance[i + 1] - distance[i]) * t;
            }
        }

        return (bestOffset, MathF.Sqrt(best));
    }

    private RoadSnap SnapOf(int point, float distance)
    {
        int edge = SegmentEdge[PointSegment[point]];
        return new RoadSnap(point, edge, Project(edge, PointPosition[point]).Offset, distance);
    }

    /// <summary>
    /// The nearest lane point within <paramref name="radius"/> (in x/z). With <paramref name="maxHeight"/> only lanes
    /// at about that height (double-deck roads); with a <paramref name="heading"/> only lanes that run within 60
    /// degrees of it.
    /// </summary>
    public bool TrySnap(Vector3 position, float radius, float? maxHeight, Vector3? heading, out RoadSnap snap)
    {
        snap = default;
        if (PointCount == 0) return false;

        var h = heading ?? Vector3.Zero;
        h.Y = 0;
        bool useHeading = h.LengthSquared() > 1e-6f;
        if (useHeading) h = Vector3.Normalize(h);

        int best = -1;
        float bestSquared = radius * radius;
        int reach = (int)MathF.Ceiling(radius / Grid.CellSize);
        var (cx, cz) = Grid.CellOf(position);
        for (int dx = -reach; dx <= reach; dx++)
        for (int dz = -reach; dz <= reach; dz++)
        {
            foreach (int p in Grid.Cell(cx + dx, cz + dz))
            {
                var q = PointPosition[p];
                float ddx = q.X - position.X, ddz = q.Z - position.Z;
                float d = ddx * ddx + ddz * ddz;
                if (d > bestSquared) continue;
                if (maxHeight.HasValue && MathF.Abs(q.Y - position.Y) > maxHeight.Value) continue;
                if (useHeading && Vector3.Dot(PointDirection(p), h) < 0.5f) continue;
                bestSquared = d;
                best = p;
            }
        }

        if (best < 0) return false;
        snap = SnapOf(best, MathF.Sqrt(bestSquared));
        return true;
    }

    /// <summary>The nearest lane point wherever it is (a car in a parking area, a pin far from every road)</summary>
    public bool TrySnapAnywhere(Vector3 position, bool useHeight, out RoadSnap snap)
    {
        snap = default;
        int best = -1;
        float bestSquared = float.MaxValue;
        for (int p = 0; p < PointPosition.Length; p++)
        {
            var q = PointPosition[p];
            float ddx = q.X - position.X, ddz = q.Z - position.Z;
            float d = ddx * ddx + ddz * ddz;
            if (useHeight)
            {
                float ddy = q.Y - position.Y;
                d += ddy * ddy;
            }

            if (d < bestSquared)
            {
                bestSquared = d;
                best = p;
            }
        }

        if (best < 0) return false;
        snap = SnapOf(best, MathF.Sqrt(bestSquared));
        return true;
    }

    /// <summary>Every edge with a lane point within <paramref name="radius"/> (in x/z), each at its nearest point, nearest edge first</summary>
    public List<RoadSnap> SnapAll(Vector3 position, float radius, float? maxHeight = null)
    {
        var nearest = new Dictionary<int, (int Point, float Squared)>();
        float radiusSquared = radius * radius;
        int reach = (int)MathF.Ceiling(radius / Grid.CellSize);
        var (cx, cz) = Grid.CellOf(position);
        for (int dx = -reach; dx <= reach; dx++)
        for (int dz = -reach; dz <= reach; dz++)
        {
            foreach (int p in Grid.Cell(cx + dx, cz + dz))
            {
                var q = PointPosition[p];
                float ddx = q.X - position.X, ddz = q.Z - position.Z;
                float d = ddx * ddx + ddz * ddz;
                if (d > radiusSquared) continue;
                if (maxHeight.HasValue && MathF.Abs(q.Y - position.Y) > maxHeight.Value) continue;
                int edge = SegmentEdge[PointSegment[p]];
                if (!nearest.TryGetValue(edge, out var known) || d < known.Squared) nearest[edge] = (p, d);
            }
        }

        var result = new List<RoadSnap>(nearest.Count);
        foreach (var (_, (point, squared)) in nearest) result.Add(SnapOf(point, MathF.Sqrt(squared)));
        result.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return result;
    }

    /// <summary>
    /// Left of the direction of travel is positive. AC's ground plane is x (east) and z (south): the left of a car
    /// heading (dx, dz) is (dz, -dx), the same side AdjacentLaneDetector calls LeftId.
    /// </summary>
    public static float Lateral(Vector3 direction, Vector3 offset) => offset.X * direction.Z - offset.Z * direction.X;
}

/// <summary>Spline points by cell of a square grid in x/z, for "what is near this position"</summary>
internal sealed class PointGrid
{
    public static readonly PointGrid Empty = new([], 8);

    private readonly Dictionary<long, long> _cells = new();
    private readonly int[] _sorted;

    public float CellSize { get; }

    public PointGrid(ReadOnlySpan<Vector3> positions, float cellSize)
    {
        CellSize = cellSize;
        var keys = new long[positions.Length];
        _sorted = new int[positions.Length];
        for (int i = 0; i < positions.Length; i++)
        {
            var (cx, cz) = CellOf(positions[i]);
            keys[i] = Key(cx, cz);
            _sorted[i] = i;
        }

        Array.Sort(keys, _sorted);
        int start = 0;
        for (int i = 1; i <= keys.Length; i++)
        {
            if (i < keys.Length && keys[i] == keys[start]) continue;
            _cells[keys[start]] = ((long)start << 32) | (uint)(i - start);
            start = i;
        }
    }

    private static long Key(int x, int z) => ((long)x << 32) ^ (uint)z;

    public (int X, int Z) CellOf(Vector3 position) => ((int)MathF.Floor(position.X / CellSize), (int)MathF.Floor(position.Z / CellSize));

    public ReadOnlySpan<int> Cell(int x, int z) =>
        _cells.TryGetValue(Key(x, z), out long range) ? _sorted.AsSpan((int)(range >> 32), (int)(range & 0xFFFFFFFF)) : ReadOnlySpan<int>.Empty;
}
