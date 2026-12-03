using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Navi;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>The road graph the navi builds from the AI spline: which lanes are one road, where roads part and join</summary>
public class NaviGraphTests
{
    internal static string Describe(RoadGraph g)
    {
        var lines = new List<string>();
        for (int e = 0; e < g.EdgeCount; e++)
        {
            lines.Add($"edge {e}: node {g.EdgeFrom[e]} -> {g.EdgeTo[e]}, {g.EdgeLanes[e]} lanes, {g.EdgeLength[e]:F0} m, {g.EdgeFlags[e]}, out [{string.Join(",", g.Out(e).ToArray())}], " +
                      $"from {g.EdgeLine[e][0]} to {g.EdgeLine[e][^1]}");
        }

        for (int v = 0; v < g.NodeCount; v++) lines.Add($"node {v}: {g.NodeKind[v]} at {g.NodePosition[v]}");
        return string.Join("\n", lines);
    }

    /// <summary>The edge of the lane at a position</summary>
    internal static int EdgeAt(RoadGraph g, float x, float z, float y = 0)
    {
        Assert.That(g.TrySnap(new Vector3(x, y, z), 1.5f, 2, null, out var snap), Is.True, $"no lane at {x}, {z}\n{Describe(g)}");
        return snap.Edge;
    }

    private static int[] Out(RoadGraph g, int edge) => g.Out(edge).ToArray();

    [Test]
    public void StraightRoad_IsOneEdgeWithItsLanes()
    {
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(1000, 0))
            .Lane("b", P(0, 3), P(1000, 3))
            .Lane("c", P(0, 6), P(1000, 6))
            .Graph();

        Assert.That(g.EdgeCount, Is.EqualTo(1), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(g.EdgeLanes[0], Is.EqualTo(3));
            Assert.That(g.EdgeLength[0], Is.EqualTo(1000).Within(1));
            Assert.That(g.EdgeLine[0], Has.Length.EqualTo(2), "a straight line needs its two ends only");
            Assert.That(g.EdgeLine[0][0].Z, Is.EqualTo(3).Within(0.01f), "the line is the middle of the lanes");
            Assert.That(g.NodeCount, Is.EqualTo(2));
            Assert.That(g.NodeKind[g.EdgeFrom[0]], Is.EqualTo(RoadNodeKind.Start));
            Assert.That(g.NodeKind[g.EdgeTo[0]], Is.EqualTo(RoadNodeKind.End));
            Assert.That(g.Out(0).Length, Is.EqualTo(0));
            Assert.That(g.TotalLengthMeters, Is.EqualTo(1000).Within(1));
        });
    }

    [Test]
    public void LanesDriftingApart_AreAForkWithoutAJunctionRecord()
    {
        var g = NaviRoads.Fork().Graph();
        int before = EdgeAt(g, 100, 0), left = EdgeAt(g, 1500, -60), right = EdgeAt(g, 1500, 63);

        Assert.That(g.EdgeCount, Is.EqualTo(3), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(EdgeAt(g, 100, 3), Is.EqualTo(before), "both lanes are one road before the fork");
            Assert.That(g.EdgeLanes[before], Is.EqualTo(2));
            Assert.That(Out(g, before), Is.EquivalentTo(new[] { left, right }));
            Assert.That(g.EdgeLanes[left], Is.EqualTo(1));
            Assert.That(g.EdgeLanes[right], Is.EqualTo(1));
            Assert.That(g.NodeKind[g.EdgeTo[before]], Is.EqualTo(RoadNodeKind.Diverge));
            // The lanes are 3 m apart and part by 0.4 m per metre: 6 m apart, and no longer one road, at about x = 508
            Assert.That(g.NodePosition[g.EdgeTo[before]].X, Is.InRange(503, 515));
            Assert.That(g.EdgeFrom[left], Is.EqualTo(g.EdgeTo[before]));
            Assert.That(g.EdgeFrom[right], Is.EqualTo(g.EdgeTo[before]));
            Assert.That(g.EdgeFlags[left] & RoadEdgeFlags.Ramp, Is.EqualTo(RoadEdgeFlags.None), "two equal roads: neither is a ramp");
            // The lanes of the road before that lead to each: one each, the left lane to the left road
            Assert.That(g.OutLaneFirst[g.OutIndex(before, left)], Is.EqualTo(0));
            Assert.That(g.OutLaneFirst[g.OutIndex(before, right)], Is.EqualTo(1));
            Assert.That(g.OutLaneCount[g.OutIndex(before, left)], Is.EqualTo(1));
        });
    }

    [Test]
    public void ThreeLanes_BecomeTwoAndOne()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        int before = EdgeAt(g, 100, 0), main = EdgeAt(g, 1500, 0), branch = EdgeAt(g, 1500, 66);

        Assert.That(g.EdgeCount, Is.EqualTo(3), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(g.EdgeLanes[before], Is.EqualTo(3));
            Assert.That(g.EdgeLanes[main], Is.EqualTo(2));
            Assert.That(g.EdgeLanes[branch], Is.EqualTo(1));
            Assert.That(EdgeAt(g, 1500, 3), Is.EqualTo(main));
            Assert.That(Out(g, before), Is.EquivalentTo(new[] { main, branch }));
            Assert.That(g.OutLaneCount[g.OutIndex(before, main)], Is.EqualTo(2), "two of the three lanes go on");
            Assert.That(g.OutLaneFirst[g.OutIndex(before, branch)], Is.EqualTo(2), "the right lane leaves");
            Assert.That(g.EdgeFlags[branch] & RoadEdgeFlags.Ramp, Is.EqualTo(RoadEdgeFlags.Ramp), "one lane leaving a wider road is a ramp");
            Assert.That(g.EdgeFlags[main] & RoadEdgeFlags.Ramp, Is.EqualTo(RoadEdgeFlags.None));
        });
    }

    [Test]
    public void Exit_IsALaneMoreAlongItsTaperThenADiverge()
    {
        var g = NaviRoads.Exit().Graph();
        int before = EdgeAt(g, 500, 0), taper = EdgeAt(g, 1050, 0), main = EdgeAt(g, 2000, 0), ramp = EdgeAt(g, 1400, 20);

        Assert.That(g.EdgeCount, Is.EqualTo(4), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(Out(g, before), Is.EqualTo(new[] { taper }));
            Assert.That(g.NodeKind[g.EdgeTo[before]], Is.EqualTo(RoadNodeKind.Lanes), "where the junction record is, the exit lane starts");
            Assert.That(g.NodePosition[g.EdgeTo[before]].X, Is.EqualTo(1002).Within(3));
            Assert.That(EdgeAt(g, 1050, 3 + 6 * 48 / 98f), Is.EqualTo(taper), "the exit lane is part of the road while it is beside it");
            Assert.That(g.EdgeLanes[taper], Is.EqualTo(3));
            Assert.That(Out(g, taper), Is.EquivalentTo(new[] { main, ramp }));
            Assert.That(g.NodeKind[g.EdgeTo[taper]], Is.EqualTo(RoadNodeKind.Diverge));
            // The gore: where the exit lane is two lane widths from the lane it left (6 m, at x = 1100)
            Assert.That(g.NodePosition[g.EdgeTo[taper]].X, Is.InRange(1095, 1110));
            Assert.That(g.EdgeLanes[main], Is.EqualTo(2));
            Assert.That(g.EdgeLanes[ramp], Is.EqualTo(1));
            Assert.That(g.EdgeFlags[ramp], Is.EqualTo(RoadEdgeFlags.Ramp | RoadEdgeFlags.DeadEnd), "500 m and then nothing: a stub");
            Assert.That(g.EdgeFlags[main] & RoadEdgeFlags.DeadEnd, Is.EqualTo(RoadEdgeFlags.None), "2 km of road is not a stub even if it ends");
            Assert.That(g.OutLaneFirst[g.OutIndex(taper, ramp)], Is.EqualTo(2), "the rightmost lane is the exit's");
            Assert.That(g.EdgeLength[before] + g.EdgeLength[taper] + g.EdgeLength[main], Is.EqualTo(3000).Within(2), "the pieces of the road add up");
        });
    }

    [Test]
    public void ExitThatLeadsOn_IsNotAStub()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        int ramp = EdgeAt(g, 1400, 20);
        Assert.That(g.EdgeFlags[ramp], Is.EqualTo(RoadEdgeFlags.Ramp));
        Assert.That(g.EdgeTail[ramp], Is.EqualTo(0), "the longest way on from its end");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OnRamp_IsAMergeWhereItComesAlongsideThenALaneLess(bool fromLeft)
    {
        var g = NaviRoads.OnRamp(fromLeft).Graph();
        int before = EdgeAt(g, 300, 0), ramp = EdgeAt(g, 550, fromLeft ? -24 : 27), beside = EdgeAt(g, 950, 0), after = EdgeAt(g, 2000, 0);

        Assert.That(g.EdgeCount, Is.EqualTo(4), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(Out(g, before), Is.EqualTo(new[] { beside }));
            Assert.That(Out(g, ramp), Is.EqualTo(new[] { beside }));
            Assert.That(g.In(beside).ToArray(), Is.EquivalentTo(new[] { before, ramp }));
            Assert.That(g.NodeKind[g.EdgeFrom[beside]], Is.EqualTo(RoadNodeKind.Merge));
            // The ramp is 5 m from the road's lane (a lane width and 2 m) at about x = 867
            Assert.That(g.NodePosition[g.EdgeFrom[beside]].X, Is.InRange(855, 880));
            Assert.That(EdgeAt(g, 950, fromLeft ? -3 : 6), Is.EqualTo(beside), "the ramp's lane is a lane of the road until it ends");
            Assert.That(g.EdgeLanes[beside], Is.EqualTo(3));
            Assert.That(g.NodeKind[g.EdgeTo[beside]], Is.EqualTo(RoadNodeKind.Lanes));
            Assert.That(g.NodePosition[g.EdgeTo[beside]].X, Is.EqualTo(1060).Within(3));
            Assert.That(Out(g, beside), Is.EqualTo(new[] { after }));
            Assert.That(g.EdgeLanes[after], Is.EqualTo(2));
            Assert.That(g.EdgeFlags[ramp] & RoadEdgeFlags.Ramp, Is.EqualTo(RoadEdgeFlags.Ramp));
            Assert.That(g.EdgeEndsLeft[beside], Is.EqualTo(fromLeft ? 1 : 0), "the lane that ends is the ramp's");
            Assert.That(g.EdgeEndsRight[beside], Is.EqualTo(fromLeft ? 0 : 1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LaneDrop_IsALanesNode(bool connect)
    {
        var g = NaviRoads.LaneDrop(connect).Graph();
        int before = EdgeAt(g, 500, 0), after = EdgeAt(g, 2000, 0);

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(g.EdgeLanes[before], Is.EqualTo(3));
            Assert.That(g.EdgeLanes[after], Is.EqualTo(2));
            Assert.That(Out(g, before), Is.EqualTo(new[] { after }));
            Assert.That(g.NodeKind[g.EdgeTo[before]], Is.EqualTo(RoadNodeKind.Lanes));
            Assert.That(g.NodePosition[g.EdgeTo[before]].X, Is.EqualTo(1000).Within(4));
            Assert.That(g.EdgeEndsRight[before], Is.EqualTo(1));
            Assert.That(g.EdgeEndsLeft[before], Is.EqualTo(0));
        });
    }

    [Test]
    public void RingRoad_HasACarriagewayPerDirection()
    {
        var g = NaviRoads.Rings().Graph();
        int inner = EdgeAt(g, 0, 200), outer = EdgeAt(g, 0, 210);

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(inner, Is.Not.EqualTo(outer), "10 m apart and opposite ways: two roads");
            Assert.That(Out(g, inner), Is.EqualTo(new[] { inner }), "a closed loop leads to itself");
            Assert.That(Out(g, outer), Is.EqualTo(new[] { outer }));
            Assert.That(g.EdgeLength[inner], Is.EqualTo(2 * MathF.PI * 200).Within(3));
            Assert.That(g.EdgeLength[outer], Is.EqualTo(2 * MathF.PI * 210).Within(3));
            Assert.That(g.EdgeTail[inner], Is.EqualTo(float.PositiveInfinity), "a loop never ends");
            Assert.That(g.EdgeFlags[inner], Is.EqualTo(RoadEdgeFlags.None));
        });
    }

    [Test]
    public void LanesOfARing_StartingAtDifferentPlaces_AreOneRoad()
    {
        // Lane files of the same carriageway don't start at the same place on a real track
        var g = new TestRoad()
            .Ring("a", 200, true)
            .Ring("b", 203, true, startDegrees: 90)
            .Graph();

        Assert.That(g.EdgeLanes, Is.All.EqualTo(2), Describe(g));
        Assert.That(g.TotalLengthMeters, Is.EqualTo(2 * MathF.PI * 201.5f).Within(8));
        for (int e = 0; e < g.EdgeCount; e++) Assert.That(g.Out(e).Length, Is.EqualTo(1));
        Assert.That(EdgeAt(g, 0, 200), Is.EqualTo(EdgeAt(g, 0, 203)));
    }

    [Test]
    public void CurvedRoadOfSeveralLaneFiles_HasNodesOnlyWhereSomethingHappens()
    {
        var g = NaviRoads.RingWithAShortCut().Graph();
        Vector3 At(float radius, float degrees) => NaviRoads.Polar(radius, degrees);
        int Edge(float radius, float degrees) => EdgeAt(g, At(radius, degrees).X, At(radius, degrees).Z);
        int cut = Edge(250, 62), taper = Edge(300, 49), beforeMerge = Edge(300, 200), beside = Edge(300, 223);

        Assert.Multiple(() =>
        {
            // The inner carriageway: cut where its lane files start (0 and 120 degrees), at the exit (twice) and at the on-ramp (twice)
            Assert.That(g.EdgeCount, Is.EqualTo(9), Describe(g));
            Assert.That(g.CountNodes(RoadNodeKind.Pass), Is.EqualTo(4), "where a lane file of a carriageway starts, nothing else");
            Assert.That(g.CountNodes(RoadNodeKind.Diverge), Is.EqualTo(1));
            Assert.That(g.CountNodes(RoadNodeKind.Merge), Is.EqualTo(1));
            Assert.That(g.CountNodes(RoadNodeKind.Lanes), Is.EqualTo(2));
            Assert.That(g.NodeCount, Is.EqualTo(8));
            Assert.That(Edge(303.25f, 10), Is.EqualTo(Edge(300, 10)), "lanes of one carriageway");
            Assert.That(Edge(312, 10), Is.EqualTo(Edge(315.25f, 10)));
            Assert.That(Edge(312, 10), Is.Not.EqualTo(Edge(303.25f, 10)), "the carriageway the other way is another road");
            Assert.That(g.EdgeLanes[Edge(300, 10)], Is.EqualTo(2));
            Assert.That(g.EdgeLanes[taper], Is.EqualTo(3));
            Assert.That(g.EdgeLanes[beside], Is.EqualTo(3));
            Assert.That(g.EdgeLanes[cut], Is.EqualTo(1));
            Assert.That(g.EdgeFlags[cut], Is.EqualTo(RoadEdgeFlags.Ramp));
            Assert.That(Out(g, taper), Is.EquivalentTo(new[] { Edge(300, 90), cut }));
            Assert.That(g.In(beside).ToArray(), Is.EquivalentTo(new[] { beforeMerge, cut }));
            // Both carriageways all the way round and the cut
            double expected = 2 * Math.PI * 301.6 + 2 * Math.PI * 313.6 + g.EdgeLength[cut];
            Assert.That(g.TotalLengthMeters, Is.EqualTo(expected).Within(expected * 0.005));
        });
    }

    [Test]
    public void OpposingLanesSideBySide_StayTwoRoads()
    {
        var g = new TestRoad()
            .Lane("east", P(0, 0), P(1000, 0))
            .Lane("west", P(1000, 3), P(0, 3))
            .Graph();

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.That(g.EdgeLanes, Is.All.EqualTo(1));
        Assert.That(EdgeAt(g, 500, 0), Is.Not.EqualTo(EdgeAt(g, 500, 3)));
    }

    [Test]
    public void RoadAboveARoad_IsNotTheSameRoad()
    {
        // A double-deck section: the same line 8 m higher
        var g = new TestRoad()
            .Lane("lower", P(0, 0), P(1000, 0))
            .Lane("upper", P(0, 0.5f, 8), P(1000, 0.5f, 8))
            .Graph();

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.That(g.TrySnap(new Vector3(500, 8, 0), 25, 4, null, out var upper), Is.True);
        Assert.That(g.TrySnap(new Vector3(500, 0, 0), 25, 4, null, out var lower), Is.True);
        Assert.That(upper.Edge, Is.Not.EqualTo(lower.Edge), "a position is snapped to the deck at its height");
        Assert.That(g.PointPosition[upper.Point].Y, Is.EqualTo(8));
    }

    [Test]
    public void LaneFilesJoinedEndToEnd_AreTheSameRoadGoingOn()
    {
        // A long lane is often several files, each ending in the start of the next (ConnectEnd)
        var g = new TestRoad()
            .Lane("a1", P(0, 0), P(1000, 0))
            .Lane("b", P(0, 3), P(2000, 3))
            .Lane("a2", P(1002, 0), P(2000, 0))
            .ConnectEnd("a1", "a2")
            .Graph();
        int first = EdgeAt(g, 500, 0), second = EdgeAt(g, 1500, 0);

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(g.EdgeLanes, Is.All.EqualTo(2));
            Assert.That(Out(g, first), Is.EqualTo(new[] { second }));
            Assert.That(g.NodeKind[g.EdgeTo[first]], Is.EqualTo(RoadNodeKind.Pass));
            Assert.That(g.EdgeEndsLeft[first], Is.EqualTo(0), "the lane goes on in the next file: it does not end");
            Assert.That(g.EdgeLength[first] + g.EdgeLength[second], Is.EqualTo(2000).Within(2));
        });
    }

    [Test]
    public void LaneWobblingAway_IsStillTheSameRoad()
    {
        // The right lane is too far away for 16 m (7 m, where 6 m is the most): lane widths are not exact on a track
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(1000, 0))
            .Lane("b", P(0, 3), P(490, 3), P(496, 7), P(512, 7), P(518, 3), P(1000, 3))
            .Graph();

        Assert.That(g.EdgeCount, Is.EqualTo(1), Describe(g));
        Assert.That(g.EdgeLanes[0], Is.EqualTo(2));
    }

    [Test]
    public void UnevenLanes_AreStillOneRoadWithItsExit()
    {
        // Lanes as recorded by driving them: 3.4 m apart (the server's lane width says 3), each wandering 0.35 m to
        // either side, each with points at its own distance. The exit leaves the right lane at x = 1000
        static IEnumerable<Vector3> Driven(float z, float spacing, float from, float to, Func<float, float>? leave = null)
        {
            for (int i = 0; from + i * spacing <= to; i++)
            {
                float x = from + i * spacing;
                yield return new Vector3(x, 0.3f * MathF.Sin(x / 90), z + 0.35f * MathF.Sin(i * 0.7f + z) + (leave?.Invoke(x) ?? 0));
            }
        }

        var g = new TestRoad()
            .Points("a", Driven(0, 1.7f, 0, 3000))
            .Points("b", Driven(3.4f, 2, 0, 3000))
            .Points("c", Driven(6.8f, 2.4f, 0, 3000))
            .Points("e", Driven(6.8f, 1.3f, 1002, 1600, x => MathF.Min(40, (x - 1002) * (x - 1002) / 900)))
            .Junction("c", P(1000, 6.8f), "e")
            .Graph();
        int before = EdgeAt(g, 500, 0), taper = EdgeAt(g, 1030, 0), main = EdgeAt(g, 2000, 0);

        Assert.That(g.EdgeCount, Is.EqualTo(4), Describe(g));
        Assert.Multiple(() =>
        {
            Assert.That(g.EdgeLanes[before], Is.EqualTo(3));
            Assert.That(g.EdgeLanes[main], Is.EqualTo(3));
            Assert.That(Out(g, before), Is.EqualTo(new[] { taper }));
            Assert.That(Out(g, taper), Has.Length.EqualTo(2).And.Contain(main));
            Assert.That(g.CountNodes(RoadNodeKind.Diverge), Is.EqualTo(1));
            Assert.That(g.CountNodes(RoadNodeKind.Lanes) + g.CountNodes(RoadNodeKind.Pass), Is.EqualTo(1), "where the exit lane starts");
            // 6 m from its lane where (x - 1002)^2 / 900 = 6: at x = 1075, give or take the wandering
            Assert.That(g.NodePosition[g.EdgeTo[taper]].X, Is.InRange(1060, 1090));
            Assert.That(g.EdgeLength[before] + g.EdgeLength[taper] + g.EdgeLength[main], Is.EqualTo(3000).Within(6));
        });
    }

    [Test]
    public void SeparatePiece_IsNotConnected()
    {
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(1000, 0))
            .Lane("far", P(0, 500), P(1000, 500))
            .Graph();

        Assert.That(g.EdgeCount, Is.EqualTo(2), Describe(g));
        Assert.That(g.OutEdge, Is.Empty);
    }

    [Test]
    public void Lines_AreSimplifiedInThreeNestedLevels()
    {
        var g = NaviRoads.Rings().Graph();
        var line = g.EdgeLine[0];
        var level = g.EdgeLineLevel[0];
        int[] count = [level.Count(l => l >= 0), level.Count(l => l >= 1), level.Count(l => l >= 2)];

        Assert.Multiple(() =>
        {
            // A circle of 200 m radius: a chord 1 m off the arc is 80 m long, 5 m off 178 m, 25 m off 387 m
            Assert.That(count[0], Is.InRange(16, 70), "1 m");
            Assert.That(count[1], Is.InRange(8, 20), "5 m");
            Assert.That(count[2], Is.InRange(4, 9), "25 m");
            Assert.That(level[0], Is.EqualTo(2), "the ends are in every level");
            Assert.That(level[^1], Is.EqualTo(2));
            Assert.That(g.EdgeLineDistance[0][^1], Is.EqualTo(g.EdgeLength[0]));
        });

        // No point of the lane is farther from the line than the tolerance (and half a metre for the lane's own corners)
        for (int p = g.SegmentFirst[0]; p <= g.SegmentLast[0]; p += 7)
        {
            Assert.That(g.Project(0, g.PointPosition[p]).Distance, Is.LessThan(RoadGraph.LevelTolerances[0] + 0.5f));
        }

        Assert.That(line[0], Is.EqualTo(line[^1]), "a closed loop's line ends where it starts");
    }

    [Test]
    public void Snap_FindsTheLaneThatRunsTheCarsWay()
    {
        var g = NaviRoads.Rings().Graph();
        int inner = EdgeAt(g, 0, 200), outer = EdgeAt(g, 0, 210);
        // Half way between the carriageways at the east side: the inner one runs south there (+z), the outer one north
        var between = new Vector3(205, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.That(g.TrySnap(between, 25, 4, new Vector3(0, 0, 1), out var south) ? south.Edge : -1, Is.EqualTo(inner));
            Assert.That(g.TrySnap(between, 25, 4, new Vector3(0, 0, -1), out var north) ? north.Edge : -1, Is.EqualTo(outer));
            Assert.That(g.TrySnap(new Vector3(500, 0, 0), 25, 4, null, out _), Is.False, "nothing within 25 m");
            Assert.That(g.TrySnapAnywhere(new Vector3(500, 0, 0), true, out var far) ? far.Edge : -1, Is.EqualTo(outer));
            Assert.That(far.Distance, Is.EqualTo(290).Within(1));
            Assert.That(g.SnapAll(between, 60).Select(s => s.Edge), Is.EquivalentTo(new[] { inner, outer }));
        });

        // The distance along the edge of a snapped position: a quarter of the way round
        Assert.That(g.TrySnap(new Vector3(0, 0, 200), 5, 4, null, out var quarter), Is.True);
        Assert.That(quarter.Offset, Is.EqualTo(g.EdgeLength[inner] / 4).Within(3));
    }

    [Test]
    public void Graph_FromTheServersSplineFile_IsTheSame()
    {
        var road = NaviRoads.Exit();
        var expected = road.Graph();

        string path = Path.Combine(Path.GetTempPath(), $"acg_navi_{Guid.NewGuid():N}.aic1");
        try
        {
            new AiSplineWriter().ToFile(road.Spline(), path);
            using var spline = new AiSpline(path);
            var g = RoadGraphBuilder.Build(spline, LaneWidth);

            Assert.That(Describe(g), Is.EqualTo(Describe(expected)));
            Assert.That(g.PointCount, Is.EqualTo(spline.Points.Length));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void EmptySpline_IsAnEmptyGraph()
    {
        var g = RoadGraphBuilder.Build(ReadOnlySpan<SplinePoint>.Empty, ReadOnlySpan<SplineJunction>.Empty, 3);
        Assert.That(g.EdgeCount, Is.EqualTo(0));
        Assert.That(g.TrySnap(Vector3.Zero, 25, null, null, out _), Is.False);
        Assert.That(g.TrySnapAnywhere(Vector3.Zero, false, out _), Is.False);
    }
}
