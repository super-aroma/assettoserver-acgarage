using System.Diagnostics;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Navi;

namespace AssettoServer.Tests;

/// <summary>The navi on splines of the size of a real track: how long the graph takes to build, how long a route, how big the answer</summary>
public class NaviLargeTests
{
    private static SplinePoint Point(int id, Vector3 position, int next) => new()
    {
        Id = id,
        Position = position,
        Radius = 1000,
        Length = 1,
        JunctionStartId = -1,
        JunctionEndId = -1,
        PreviousId = -1,
        NextId = next,
        LeftId = -1,
        RightId = -1,
        LanesId = -1
    };

    /// <summary>
    /// A town of one-way streets, two lanes each, a point every metre: <paramref name="streets"/> run east or west in
    /// turn, as many south or north. At every crossing a car can turn from either street into the other (junction
    /// records between the left lanes, 10 m before and after the middle of the crossing).
    /// </summary>
    internal static (SplinePoint[] Points, SplineJunction[] Junctions) Town(int streets, int lengthMeters)
    {
        int perLane = lengthMeters + 1;
        var points = new SplinePoint[streets * 2 * 2 * perLane];
        float block = (float)lengthMeters / streets;

        // Street s: 0..streets-1 run along x, the rest along z; lane 0 is the left one
        Vector3 At(int street, int lane, int i)
        {
            bool alongX = street < streets;
            int index = alongX ? street : street - streets;
            bool forward = index % 2 == 0;
            float along = forward ? i : lengthMeters - i;
            float across = (index + 0.5f) * block;
            // Left of east is north (smaller z), left of south is east (larger x)
            float side = (lane == 0 ? -1.5f : 1.5f) * (forward ? 1 : -1);
            return alongX ? new Vector3(along, 0, across + side) : new Vector3(across - side, 0, along);
        }

        int First(int street, int lane) => (street * 2 + lane) * perLane;

        for (int street = 0; street < streets * 2; street++)
        for (int lane = 0; lane < 2; lane++)
        {
            int first = First(street, lane);
            for (int i = 0; i < perLane; i++) points[first + i] = Point(first + i, At(street, lane, i), i < perLane - 1 ? first + i + 1 : -1);
        }

        // Where street a (along x) and street b (along z) cross, as an index into each
        var junctions = new List<SplineJunction>();
        for (int a = 0; a < streets; a++)
        for (int b = 0; b < streets; b++)
        {
            int ia = (int)MathF.Round(a % 2 == 0 ? (b + 0.5f) * block : lengthMeters - (b + 0.5f) * block);
            int ib = (int)MathF.Round(b % 2 == 0 ? (a + 0.5f) * block : lengthMeters - (a + 0.5f) * block);
            if (ia < 12 || ib < 12 || ia > lengthMeters - 12 || ib > lengthMeters - 12) continue;
            junctions.Add(new SplineJunction { Id = junctions.Count, StartPointId = First(a, 0) + ia - 10, EndPointId = First(streets + b, 0) + ib + 10, Probability = 0.3f });
            junctions.Add(new SplineJunction { Id = junctions.Count, StartPointId = First(streets + b, 0) + ib - 10, EndPointId = First(a, 0) + ia + 10, Probability = 0.3f });
        }

        return (points, junctions.ToArray());
    }

    /// <summary>
    /// Curvy roads of the length of the Shutoko: closed two-lane loops with radii from 100 m to 900 m, a point every
    /// two metres, each lane in files of about 140 m joined end to end (so the graph has about as many edges as a real
    /// network of that size has between its junctions).
    /// </summary>
    private static SplinePoint[] Loops(float totalMeters, out float carriagewayMeters)
    {
        var points = new List<SplinePoint>();
        carriagewayMeters = 0;
        for (int ring = 0; carriagewayMeters < totalMeters; ring++)
        {
            float radius = 100 + ring * 37 % 800;
            float circumference = 2 * MathF.PI * radius;
            int pieces = Math.Max(2, (int)MathF.Round(circumference / 140));
            int perPiece = (int)MathF.Round(circumference / pieces / 2);
            var centre = new Vector3(ring % 10 * 2500, ring % 3 * 6, ring / 10 * 2500);
            int ringFirst = points.Count;
            for (int piece = 0; piece < pieces; piece++)
            for (int lane = 0; lane < 2; lane++)
            {
                for (int i = 0; i < perPiece; i++)
                {
                    float angle = 2 * MathF.PI * (piece * perPiece + i) / (pieces * perPiece);
                    float r = radius + lane * 3.25f;
                    int id = points.Count;
                    // The last point of a file leads to the first point of the next file of the same lane
                    int next = i < perPiece - 1 ? id + 1 : ringFirst + ((piece + 1) % pieces * 2 + lane) * perPiece;
                    points.Add(Point(id, centre + new Vector3(r * MathF.Cos(angle), 0, r * MathF.Sin(angle)), next));
                }
            }

            carriagewayMeters += circumference;
        }

        return points.ToArray();
    }

    [Test]
    public void HalfAMillionPoints_GraphInSecondsAndARouteInMilliseconds()
    {
        var (points, junctions) = Town(streets: 16, lengthMeters: 8000);
        Assert.That(points.Length, Is.GreaterThan(500_000));

        var graph = RoadGraphBuilder.Build(points, junctions, 3);
        var buildWatch = Stopwatch.StartNew();
        var navi = NaviRouteTests.Navi(graph);
        var classes = navi.Classes!;
        int bytes = navi.GraphAnswer(false, false)!.Bytes.Length;
        buildWatch.Stop();

        // From the west end of the first street (eastbound, z = 250) to the west end of the last one (westbound, z = 7750):
        // right into the first street going south, 15 blocks down it, right again
        var from = new Vector3(20, 0, 250 - 1.5f);
        var to = new Vector3(100, 0, 7750 + 1.5f);
        NaviRouteAnswer? answer = null;
        double best = double.MaxValue;
        for (int run = 0; run < 8; run++)
        {
            var watch = Stopwatch.StartNew();
            answer = navi.Route(from, true, new Vector3(1, 0, 0), to, false, false);
            NaviJson.Route(answer);
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
        }

        TestContext.Out.WriteLine($"{points.Length} points, {junctions.Length} junctions: graph in {graph.BuildMilliseconds} ms, {graph.EdgeCount} edges, {graph.NodeCount} nodes, " +
                                  $"{graph.TotalLengthMeters / 1000:F0} km; answer {bytes / 1024} KB in {buildWatch.ElapsedMilliseconds} ms; route {answer!.Route?.Length / 1000:F1} km, " +
                                  $"{answer.Route?.Path.Edges.Length} edges, {answer.Route?.Manoeuvres.Count} manoeuvres in {best:F2} ms; {classes.Crossings} crossings, {classes.Intersections} intersections");

        Assert.Multiple(() =>
        {
            Assert.That(graph.EdgeLanes, Is.All.EqualTo(2));
            // 32 streets of 8 km
            Assert.That(graph.TotalLengthMeters, Is.EqualTo(32 * 8000).Within(600));
            Assert.That(graph.BuildMilliseconds, Is.LessThan(30_000), "once at the start of the server");
            Assert.That(answer.Route, Is.Not.Null, answer.Error);
            // 230 m east, 7500 m south, 150 m west; the turns cut the corners a little
            Assert.That(answer.Route!.Length, Is.InRange(7800, 7900));
            Assert.That(answer.Route.Path.Edges.Length, Is.GreaterThan(30), "an edge between any two crossings");
            // Streets that cross at grade: the two turns are 右折 at intersections, and straight on with the street
            // at the fifteen crossings between them is nothing to say
            Assert.That(classes.Crossings, Is.EqualTo(16 * 16), "one crossing per pair of streets");
            Assert.That(answer.Route.Manoeuvres.Where(m => m.Kind != ManoeuvreKind.Arrive).Select(m => (m.Kind, m.Side)).ToArray(),
                Is.EqualTo(new[] { (ManoeuvreKind.Turn, ManoeuvreSide.Right), (ManoeuvreKind.Turn, ManoeuvreSide.Right) }));
            Assert.That(answer.Route.Manoeuvres[0].Clips, Is.EqualTo(new[] { "br.cross", "dir.turn_right" }));
            Assert.That(best, Is.LessThan(50), "a route request, with its answer written");
        });
    }

    [Test]
    public void ShutokoSizedNetwork_IsAnAnswerOfAboutTwoHundredKilobytes()
    {
        var points = Loops(280_000, out float carriageway);
        var graph = RoadGraphBuilder.Build(points, ReadOnlySpan<SplineJunction>.Empty, 3);
        var navi = NaviRouteTests.Navi(graph);
        var json = navi.GraphAnswer(false, false)!;
        var lua = navi.GraphAnswer(true, false)!;
        var parts = navi.GraphAnswer(true, true)!;
        int vertices = graph.EdgeLine.Sum(l => l.Length);
        int coarse = graph.EdgeLineLevel.Sum(l => l.Count(v => v == 2));

        TestContext.Out.WriteLine($"{points.Length} points, {carriageway / 1000:F0} km of carriageway: graph in {graph.BuildMilliseconds} ms, {graph.EdgeCount} edges, {graph.NodeCount} nodes, " +
                                  $"{vertices} vertices ({coarse} at the coarsest level); JSON {json.Bytes.Length / 1024} KB ({json.Gzip.Length / 1024} KB gzip), " +
                                  $"Lua {lua.Bytes.Length / 1024} KB ({lua.Gzip.Length / 1024} KB gzip)");

        Assert.Multiple(() =>
        {
            Assert.That(graph.TotalLengthMeters, Is.EqualTo(carriageway * (1 + 1.6f / 500)).Within(carriageway * 0.01), "the line is the middle of the two lanes");
            Assert.That(graph.EdgeLanes, Is.All.EqualTo(2));
            Assert.That(graph.EdgeCount, Is.InRange(1500, 2500));
            Assert.That(json.Bytes.Length, Is.LessThan(300_000));
            Assert.That(json.Gzip.Length, Is.LessThan(100_000));
            Assert.That(lua.Bytes.Length, Is.LessThan(300_000));
            Assert.That(coarse, Is.LessThan(vertices * 0.7), "the level for the whole map is much lighter");
            Assert.That(navi.Classes!.SurfaceEdges, Is.Zero, "expressway loops never cross at grade: no streets");

            // In parts: no line of the answer is too long for a frame of the script
            var lines = System.Text.Encoding.UTF8.GetString(parts.Bytes).Split('\n');
            Assert.That(lines.Length, Is.GreaterThan(2));
            Assert.That(lines.Max(l => l.Length), Is.LessThanOrEqualTo(NaviJson.PartBytes));
        });
    }
}
