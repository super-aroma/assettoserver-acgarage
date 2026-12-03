using System.Numerics;
using System.Runtime.InteropServices;
using AssettoServer.Server.Ai.Configuration;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Navi;

namespace AssettoServer.Tests;

/// <summary>
/// Roads for the navi tests: lanes as lists of points 2 m apart, joined like the lane files of a track (junctions and
/// ConnectEnd of the AI config.yml, closed loops). Built with the server's own MutableAiSpline, so the points and
/// junctions are what the server has after loading a track. x is east, z is south: a car driving along +x has its
/// left at smaller z.
/// </summary>
internal sealed class TestRoad
{
    public const float Spacing = 2;
    public const float LaneWidth = 3;

    private readonly Dictionary<string, FastLane> _lanes = new();
    private readonly Dictionary<string, SplineConfiguration> _config = new();
    private int _nextId;

    public static Vector3 P(float x, float z, float y = 0) => new(x, y, z);

    /// <summary>A lane through the waypoints, straight between them</summary>
    public TestRoad Lane(string name, params Vector3[] waypoints)
    {
        var points = new List<Vector3> { waypoints[0] };
        for (int w = 1; w < waypoints.Length; w++)
        {
            float length = Vector3.Distance(waypoints[w - 1], waypoints[w]);
            int steps = Math.Max(1, (int)MathF.Round(length / Spacing));
            for (int s = 1; s <= steps; s++) points.Add(Vector3.Lerp(waypoints[w - 1], waypoints[w], (float)s / steps));
        }

        return Add(name, points, false);
    }

    /// <summary>A lane with exactly these points</summary>
    public TestRoad Points(string name, IEnumerable<Vector3> points) => Add(name, points.ToList(), false);

    /// <summary>A closed circular lane around the origin; clockwise on the map (x east, z south) or the other way</summary>
    public TestRoad Ring(string name, float radius, bool clockwise, float y = 0, float startDegrees = 0)
    {
        int count = (int)MathF.Round(2 * MathF.PI * radius / Spacing);
        var points = new List<Vector3>();
        for (int i = 0; i < count; i++)
        {
            float angle = startDegrees * MathF.PI / 180 + (clockwise ? 1 : -1) * 2 * MathF.PI * i / count;
            points.Add(new Vector3(radius * MathF.Cos(angle), y, radius * MathF.Sin(angle)));
        }

        return Add(name, points, true);
    }

    private TestRoad Add(string name, List<Vector3> positions, bool closed)
    {
        var points = new SplinePoint[positions.Count];
        for (int i = 0; i < points.Length; i++)
        {
            bool isLast = i == points.Length - 1;
            points[i] = new SplinePoint
            {
                Id = _nextId + i,
                Position = positions[i],
                Radius = 1000,
                Length = isLast ? (closed ? Vector3.Distance(positions[i], positions[0]) : 1) : Vector3.Distance(positions[i], positions[i + 1]),
                JunctionStartId = -1,
                JunctionEndId = -1,
                PreviousId = i > 0 ? _nextId + i - 1 : closed ? _nextId + points.Length - 1 : -1,
                NextId = !isLast ? _nextId + i + 1 : closed ? _nextId : -1,
                LeftId = -1,
                RightId = -1,
                LanesId = -1
            };
        }

        _lanes.Add(name, new FastLane { Name = name, Points = points });
        _nextId += points.Length;
        return this;
    }

    private SplineConfiguration Config(string lane)
    {
        if (!_config.TryGetValue(lane, out var config)) _config[lane] = config = new SplineConfiguration { Name = lane };
        return config;
    }

    /// <summary>Index of the lane's point nearest to a position</summary>
    public int IndexAt(string lane, Vector3 position)
    {
        var points = _lanes[lane].Points;
        int best = 0;
        for (int i = 1; i < points.Length; i++)
        {
            if (Vector3.DistanceSquared(points[i].Position, position) < Vector3.DistanceSquared(points[best].Position, position)) best = i;
        }

        return best;
    }

    /// <summary>A junction of the AI config: cars of <paramref name="from"/> can leave at the point nearest to <paramref name="at"/> for the start of <paramref name="to"/></summary>
    public TestRoad Junction(string from, Vector3 at, string to)
    {
        Config(from).Junctions.Add(new JunctionRecord { Name = $"{from}-{to}", Start = IndexAt(from, at), End = $"{to}@0", Probability = 0.5f });
        return this;
    }

    /// <summary>ConnectEnd of the AI config: the lane ends in the point of <paramref name="to"/> nearest to its last point</summary>
    public TestRoad ConnectEnd(string from, string to)
    {
        Config(from).ConnectEnd = $"{to}@{IndexAt(to, _lanes[from].Points[^1].Position)}";
        return this;
    }

    public MutableAiSpline Spline() => new(_lanes, LaneWidth, false, new TrafficConfiguration { Splines = _config.Values.ToList() });

    public RoadGraph Graph()
    {
        var spline = Spline();
        return RoadGraphBuilder.Build(spline.Points, CollectionsMarshal.AsSpan(spline.Junctions), LaneWidth);
    }
}

/// <summary>The roads the navi tests share. All run along +x at first: left is smaller z</summary>
internal static class NaviRoads
{
    private static Vector3 P(float x, float z, float y = 0) => TestRoad.P(x, z, y);

    /// <summary>Two lanes that drift apart at x = 500 into a road to the left and one to the right; no junction record</summary>
    public static TestRoad Fork() => new TestRoad()
        .Lane("a", P(0, 0), P(500, 0), P(800, -60), P(2500, -60))
        .Lane("b", P(0, 3), P(500, 3), P(800, 63), P(2500, 63));

    /// <summary>Three lanes; at x = 500 the right one leaves, the other two go on</summary>
    public static TestRoad ForkOfThree() => new TestRoad()
        .Lane("a", P(0, 0), P(3000, 0))
        .Lane("b", P(0, 3), P(3000, 3))
        .Lane("c", P(0, 6), P(500, 6), P(800, 66), P(3000, 66));

    /// <summary>
    /// Two lanes and an exit to the right: a junction record at x = 1000 from the right lane to a lane file that starts
    /// on top of it and leaves. The exit ends after 500 m (a stub), or with <paramref name="leadsOn"/> goes on for 3 km.
    /// </summary>
    public static TestRoad Exit(bool leadsOn = false) => new TestRoad()
        .Lane("a", P(0, 0), P(3000, 0))
        .Lane("b", P(0, 3), P(3000, 3))
        .Lane("e", P(1002, 3), P(1100, 9), P(1200, 20), P(leadsOn ? 4200 : 1500, 20))
        .Junction("b", P(1000, 3), "e");

    /// <summary>Two lanes and an on-ramp that comes alongside at about x = 880 and ends at x = 1060 (ConnectEnd)</summary>
    public static TestRoad OnRamp(bool fromLeft = false) => fromLeft
        ? new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("r", P(500, -27), P(800, -9), P(900, -3), P(1000, -3), P(1060, -0.5f))
            .ConnectEnd("r", "a")
        : new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("r", P(500, 30), P(800, 12), P(900, 6), P(1000, 6), P(1060, 3.5f))
            .ConnectEnd("r", "b");

    /// <summary>Three lanes, the right one ends at x = 1000: just so, or tapering into the middle lane (ConnectEnd)</summary>
    public static TestRoad LaneDrop(bool connect)
    {
        var road = new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3));
        return connect
            ? road.Lane("c", P(0, 6), P(940, 6), P(1000, 3.5f)).ConnectEnd("c", "b")
            : road.Lane("c", P(0, 6), P(1000, 6));
    }

    /// <summary>A ring road: the inner carriageway runs clockwise, the outer one the other way, 10 m apart</summary>
    public static TestRoad Rings() => new TestRoad()
        .Ring("inner", 200, true)
        .Ring("outer", 210, false);

    public static Vector3 Polar(float radius, float degrees) => new(radius * MathF.Cos(degrees * MathF.PI / 180), 0, radius * MathF.Sin(degrees * MathF.PI / 180));

    /// <summary>
    /// A ring road as a track has it: two lanes each way (clockwise inside), every lane a file that starts somewhere
    /// else on the ring and with as many points as its radius gives. A single lane leaves the inner carriageway to its
    /// right at 46 degrees (junction record), crosses the middle and joins it again at 224 degrees (ConnectEnd).
    /// </summary>
    public static TestRoad RingWithAShortCut() => new TestRoad()
        .Ring("in_right", 300, true)
        .Ring("in_left", 303.25f, true, startDegrees: 120)
        .Ring("out_left", 312, false, startDegrees: 200)
        .Ring("out_right", 315.25f, false)
        .Lane("cut", Polar(300, 46), Polar(296, 52), Polar(285, 58), Polar(250, 62), Polar(240, 215), Polar(285, 215), Polar(296, 220), Polar(299.5f, 224))
        .Junction("in_right", Polar(300, 45.6f), "cut")
        .ConnectEnd("cut", "in_right");
}
