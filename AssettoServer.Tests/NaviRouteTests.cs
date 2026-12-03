using System.Numerics;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>Routes on the road graph and the manoeuvres along them, without any names (the generic guidance)</summary>
public class NaviRouteTests
{
    private static readonly Vector3 East = new(1, 0, 0);

    internal static NaviService Navi(RoadGraph graph, NaviAnnotationFile? names = null, List<NaviLandmark>? landmarks = null, NaviParams? p = null, bool official = false) =>
        new(p ?? new NaviParams { Enabled = true }, "test_track", official, graph, names, landmarks ?? []);

    /// <summary>A route for a car at <paramref name="from"/> heading east to a pin</summary>
    private static NaviRoute Route(RoadGraph graph, Vector3 from, Vector3 to, bool exact = false)
    {
        var answer = Navi(graph).Route(from, true, East, to, false, exact);
        Assert.That(answer.Route, Is.Not.Null, $"{answer.Error}\n{NaviGraphTests.Describe(graph)}");
        return answer.Route!;
    }

    private static string Kinds(NaviRoute route) => string.Join(" ", route.Manoeuvres.Select(m => $"{NaviJson.KindName(m.Kind)}:{NaviJson.SideName(m.Side)}"));

    [Test]
    public void Route_FollowsTheRoadAndEndsAtThePin()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        var route = Route(g, P(100, 3), P(1500, 0));

        Assert.Multiple(() =>
        {
            Assert.That(route.Length, Is.EqualTo(1400).Within(2));
            Assert.That(route.Path.Edges, Is.EqualTo(new[] { NaviGraphTests.EdgeAt(g, 100, 0), NaviGraphTests.EdgeAt(g, 1500, 0) }));
            Assert.That(route.Line[0].X, Is.EqualTo(100).Within(0.5f), "the line starts beside the car, on the middle of the road");
            Assert.That(route.Line[0].Z, Is.EqualTo(3).Within(0.1f));
            Assert.That(route.Line[^1].X, Is.EqualTo(1500).Within(0.5f));
            Assert.That(route.LineDistance[^1], Is.EqualTo(route.Length));
            Assert.That(route.EdgeDistance, Has.Length.EqualTo(2));
            // 80 km/h on the road
            Assert.That(route.Seconds, Is.EqualTo(1400 / (80 / 3.6f)).Within(1));
            Assert.That(route.Manoeuvres[^1].Kind, Is.EqualTo(ManoeuvreKind.Arrive));
            Assert.That(route.Manoeuvres[^1].Distance, Is.EqualTo(route.Length));
        });
    }

    [TestCase(-60, "left", "dir.left")]
    [TestCase(63, "right", "dir.right")]
    public void Fork_IsCalledByItsSide(float z, string side, string clip)
    {
        var g = NaviRoads.Fork().Graph();
        var route = Route(g, P(100, 0), P(1500, z));

        Assert.That(Kinds(route), Is.EqualTo($"fork:{side} arrive:ahead"));
        var fork = route.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            // The roads part a few metres after x = 500; the car started at x = 100
            Assert.That(fork.Distance, Is.InRange(403, 415));
            Assert.That(fork.Position.X, Is.InRange(503, 515));
            Assert.That(fork.Node, Is.EqualTo(g.EdgeTo[NaviGraphTests.EdgeAt(g, 100, 0)]));
            Assert.That(fork.Edge, Is.EqualTo(NaviGraphTests.EdgeAt(g, 1500, z)));
            Assert.That(fork.LanesBefore, Is.EqualTo(2));
            Assert.That(fork.Lanes, Is.EqualTo(1));
            Assert.That(fork.LanesTaken, Is.EqualTo(1));
            Assert.That(fork.Announce, Is.True);
            Assert.That(fork.Template, Is.EqualTo("call"));
            // 「(およそ300メートル先、) 分岐を、右方向です。」 and at the last call 「(まもなく、) 右方向です。」
            Assert.That(fork.Clips, Is.EqualTo(new[] { "br.fork", clip }));
            Assert.That(fork.Short, Is.EqualTo(new[] { clip }));
            Assert.That(fork.Fallback, Is.EqualTo(fork.Clips));
            Assert.That(route.Length, Is.EqualTo(fork.Distance + 998).Within(8), "300 m of the slanted piece and 700 m more to x = 1500");
        });
    }

    [Test]
    public void StayingOnTheRoadPastASingleLaneLeaving_IsListedButNotSaid()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        var route = Route(g, P(100, 0), P(2500, 0));

        Assert.That(Kinds(route), Is.EqualTo("fork:keep arrive:ahead"));
        var keep = route.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            Assert.That(keep.Announce, Is.False);
            Assert.That(keep.Clips, Is.EqualTo(new[] { "br.fork", "dir.keep" }));
            Assert.That(keep.LanesBefore, Is.EqualTo(3));
            Assert.That(keep.Lanes, Is.EqualTo(2));
            Assert.That(keep.LanesTaken, Is.EqualTo(2), "the two left lanes go on");
        });
    }

    [Test]
    public void TakingTheSingleLane_IsAForkToItsSide()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        var route = Route(g, P(100, 0), P(2500, 66));

        Assert.That(Kinds(route), Is.EqualTo("fork:right arrive:ahead"));
        Assert.That(route.Manoeuvres[0].LanesTaken, Is.EqualTo(1));
        Assert.That(route.Manoeuvres[0].LanesBefore, Is.EqualTo(3));
        // The ramp is driven at 50 km/h, the road before it at 80
        float onRoad = route.Manoeuvres[0].Distance;
        Assert.That(route.Seconds, Is.EqualTo(onRoad / (80 / 3.6f) + (route.Length - onRoad) / (50 / 3.6f)).Within(1));
    }

    [Test]
    public void RouteStartingAtTheEndOfItsFirstEdge_HasTheNextEdgeAtItsStart()
    {
        // The car stands exactly where the first edge ends: the line has one vertex of that edge. The next edge starts
        // there (the same vertex) or a sideways step away, never at its own far end
        int sameVertex = 0;
        TestRoad[] roads = [NaviRoads.Fork(), NaviRoads.ForkOfThree(), NaviRoads.Exit(true), NaviRoads.OnRamp(), NaviRoads.OnRamp(true), NaviRoads.LaneDrop(true), NaviRoads.Rings(), NaviRoads.RingWithAShortCut()];
        foreach (var road in roads)
        {
            var g = road.Graph();
            for (int x = 0; x < g.EdgeCount; x++)
            {
                foreach (int y in g.Out(x))
                {
                    if (y == x || g.EdgeLength[y] < 20) continue;
                    var from = new RoadSnap(-1, x, g.EdgeLength[x], 0);
                    var to = new RoadSnap(-1, y, g.EdgeLength[y], 0);
                    var route = NaviGuidance.Build(g, new RoutePath([x, y], from, to, 0), g.EdgeLine[y][^1]);

                    float step = Vector3.Distance(g.EdgeLine[x][^1], g.EdgeLine[y][0]);
                    if (step < 0.01f) sameVertex++;
                    Assert.That(route.EdgeDistance[1], Is.EqualTo(step).Within(0.5f), $"edge {x} to {y}\n{NaviGraphTests.Describe(g)}");
                    Assert.That(route.Length, Is.EqualTo(g.EdgeLength[y]).Within(step + 2));
                }
            }
        }

        Assert.That(sameVertex, Is.GreaterThan(0), "some edges of the test roads start at the last vertex of the edge before");
    }

    [Test]
    public void ExitThatEnds_IsAnExitAndPassingItIsNothing()
    {
        var g = NaviRoads.Exit().Graph();

        var leaving = Route(g, P(100, 0), P(1450, 20));
        Assert.That(Kinds(leaving), Is.EqualTo("exit:right arrive:ahead"));
        var exit = leaving.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            // The gore, not the place of the junction record 100 m before it
            Assert.That(exit.Position.X, Is.InRange(1095, 1110));
            Assert.That(exit.Distance, Is.EqualTo(exit.Position.X - 100).Within(3));
            // 「まもなく、右方向、出口です。」
            Assert.That(exit.Clips, Is.EqualTo(new[] { "dir.right_mid", "br.exit" }));
            Assert.That(exit.Short, Is.EqualTo(exit.Clips));
            Assert.That(exit.LanesBefore, Is.EqualTo(3), "the road and the exit lane beside it");
            Assert.That(exit.LanesTaken, Is.EqualTo(1));
        });

        var passing = Route(g, P(100, 0), P(2500, 0));
        Assert.That(Kinds(passing), Is.EqualTo("arrive:ahead"), "a stub the route does not take is not worth a word");
    }

    [Test]
    public void ExitThatLeadsOn_IsAFork()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        Assert.That(Kinds(Route(g, P(100, 0), P(3500, 20))), Is.EqualTo("fork:right arrive:ahead"));
        var passing = Route(g, P(100, 0), P(2500, 0));
        Assert.That(Kinds(passing), Is.EqualTo("fork:keep arrive:ahead"));
        Assert.That(passing.Manoeuvres[0].Announce, Is.False);
    }

    [TestCase(false, "right", "mg.from_right")]
    [TestCase(true, "left", "mg.from_left")]
    public void OnRamp_IsACautionOnTheRoad(bool fromLeft, string side, string clip)
    {
        var g = NaviRoads.OnRamp(fromLeft).Graph();
        var route = Route(g, P(100, 0), P(2500, 0));

        // The lane that ends 190 m after the merge is the end of that merge: no second sentence
        Assert.That(Kinds(route), Is.EqualTo($"merge-caution:{side} arrive:ahead"));
        var merge = route.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            // Where the ramp comes alongside, not where its lane ends 190 m later
            Assert.That(merge.Position.X, Is.InRange(855, 880));
            Assert.That(merge.Distance, Is.EqualTo(merge.Position.X - 100).Within(3));
            Assert.That(merge.Template, Is.EqualTo("whole"));
            Assert.That(merge.Clips, Is.EqualTo(new[] { clip }));
            Assert.That(merge.Fallback, Is.EqualTo(new[] { clip }));
            Assert.That(merge.Announce, Is.True);
            Assert.That(merge.LanesBefore, Is.EqualTo(2));
            Assert.That(merge.Lanes, Is.EqualTo(3));
        });
    }

    [TestCase(false, "left", "mg.join_left")]
    [TestCase(true, "right", "mg.join_right")]
    public void OnRamp_JoinsTheRoadOnTheOtherSide(bool fromLeft, string side, string clip)
    {
        var g = NaviRoads.OnRamp(fromLeft).Graph();
        var route = Route(g, P(550, fromLeft ? -24 : 27), P(2500, 0));

        Assert.That(Kinds(route), Is.EqualTo($"join:{side} arrive:ahead"));
        var join = route.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            Assert.That(join.Clips, Is.EqualTo(new[] { clip }));
            // The first voice pack has 「この先、本線に合流します。」 only
            Assert.That(join.Fallback, Is.EqualTo(new[] { "mg.join" }));
            Assert.That(join.LanesBefore, Is.EqualTo(1));
            Assert.That(join.Position.X, Is.InRange(855, 880));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LaneDrop_NamesTheSideThatEnds(bool connect)
    {
        var g = NaviRoads.LaneDrop(connect).Graph();
        var route = Route(g, P(100, 0), P(2500, 0));

        Assert.That(Kinds(route), Is.EqualTo("lane-drop:right arrive:ahead"));
        var drop = route.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            Assert.That(drop.Distance, Is.EqualTo(900).Within(5));
            Assert.That(drop.Clips, Is.EqualTo(new[] { "ln.reduce_right" }));
            Assert.That(drop.Fallback, Is.Empty, "the first voice pack has no sentence for it: the panel only");
            Assert.That(drop.LanesBefore, Is.EqualTo(3));
            Assert.That(drop.Lanes, Is.EqualTo(2));
        });
    }

    [Test]
    public void MergeRightAfterAFork_IsNotSaid()
    {
        // The left road of a fork gets an on-ramp from its left 200 m later
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(500, 0), P(600, -20), P(2500, -20))
            .Lane("b", P(0, 3), P(500, 3), P(600, 23), P(2500, 23))
            .Lane("r", P(400, -80), P(650, -32), P(720, -23.5f), P(800, -23.5f), P(860, -20.5f))
            .ConnectEnd("r", "a")
            .Graph();
        var route = Route(g, P(100, 0), P(2000, -20));

        Assert.That(Kinds(route), Is.EqualTo("fork:left merge-caution:left arrive:ahead"), NaviGraphTests.Describe(g));
        Assert.That(route.Manoeuvres[1].Distance - route.Manoeuvres[0].Distance, Is.InRange(100, NaviGuidance.QuietAfterForkMeters));
        Assert.That(route.Manoeuvres[0].Announce, Is.True);
        Assert.That(route.Manoeuvres[1].Announce, Is.False, "the driver is busy with the fork");
    }

    /// <summary>The way along the lane split through the left or the right lane: from x = 100 to 2500</summary>
    private static NaviRoute ThroughTheSplit(RoadGraph g, bool right)
    {
        int before = NaviGraphTests.EdgeAt(g, 500, 0), lane = NaviGraphTests.EdgeAt(g, 1075, right ? 9 : -6), after = NaviGraphTests.EdgeAt(g, 2500, 0);
        var from = new RoadSnap(-1, before, g.Project(before, P(100, 1.5f)).Offset, 0);
        var to = new RoadSnap(-1, after, g.Project(after, P(2500, 1.5f)).Offset, 0);
        return NaviGuidance.Build(g, new RoutePath([before, lane, after], from, to, 0), P(2500, 1.5f));
    }

    [Test]
    public void LanesThatPartAndMeetAgain_AreNeitherAForkNorAMerge()
    {
        var g = NaviRoads.LaneSplit().Graph();
        int before = NaviGraphTests.EdgeAt(g, 500, 0), left = NaviGraphTests.EdgeAt(g, 1075, -6), right = NaviGraphTests.EdgeAt(g, 1075, 9);
        Assert.That(g.Out(before).ToArray(), Is.EquivalentTo(new[] { left, right }), $"the lines part into two edges\n{NaviGraphTests.Describe(g)}");
        Assert.That(g.EdgeTo[left], Is.EqualTo(g.EdgeTo[right]), "and meet again at one node");

        Assert.Multiple(() =>
        {
            // Whichever lane the route is drawn through (the router takes one of the two), nothing to say
            Assert.That(Kinds(ThroughTheSplit(g, right: false)), Is.EqualTo("arrive:ahead"));
            Assert.That(Kinds(ThroughTheSplit(g, right: true)), Is.EqualTo("arrive:ahead"));
            Assert.That(Kinds(Route(g, P(100, 0), P(2500, 0))), Is.EqualTo("arrive:ahead"));
            // A car between the two lines: where they meet again, nobody joins the road
            Assert.That(Kinds(Route(g, P(1075, 9), P(2500, 3))), Is.EqualTo("arrive:ahead"));
            Assert.That(Kinds(Route(g, P(1075, -6), P(2500, 0))), Is.EqualTo("arrive:ahead"));
            // A destination between them: the route ends in one of the lanes, so which one is said
            Assert.That(Kinds(Route(g, P(100, 0), P(1100, 9), exact: true)), Is.EqualTo("fork:right arrive:ahead"));
        });

        // The right lane ends 200 m after the lines meet again: the end of the lane that was drawn apart, as after a merge
        var drop = new TestRoad()
            .Lane("a", P(0, 0), P(1000, 0), P(1030, -6), P(1120, -6), P(1150, 0), P(4000, 0))
            .Lane("b", P(0, 3), P(1000, 3), P(1030, 9), P(1120, 9), P(1150, 3), P(1350, 3))
            .Graph();
        Assert.That(Kinds(Route(drop, P(100, 0), P(2500, 0))), Is.EqualTo("arrive:ahead"), NaviGraphTests.Describe(drop));
    }

    [Test]
    public void LanesThatPart_AreAForkOnlyWhenApartForLongOrNamed()
    {
        var names = NaviAnnotationFile.Parse("""
            track: test_track
            version: 3
            names:
              heiwajima: { ja: 平和島, kana: へいわじま, en: Heiwajima }
            junctions:
              - at: [1008, 1.5]
                kind: jct
                name: heiwajima
            """);
        var g = NaviRoads.LaneSplit().Graph();
        var named = Navi(g, names).Annotations!;
        Assert.That(named.Junctions.Keys, Is.EqualTo(new[] { g.EdgeTo[NaviGraphTests.EdgeAt(g, 500, 0)] }), string.Join("\n", named.Report));
        // Apart for 600 m: farther than lanes of one road go apart (RejoinMeters), two roads that meet again
        var far = NaviRoads.LaneSplit(600).Graph();

        Assert.Multiple(() =>
        {
            Assert.That(Kinds(ThroughTheSplit(g, right: true)), Is.EqualTo("arrive:ahead"));

            // What the annotation names is said, a split or not
            var namedSplit = NaviGuidance.Build(g, ThroughTheSplit(g, right: true).Path, P(2500, 1.5f), named);
            Assert.That(Kinds(namedSplit), Is.EqualTo("fork:right merge-caution:left arrive:ahead"));
            Assert.That(namedSplit.Manoeuvres[0].Name?.Ja, Is.EqualTo("平和島"));
            Assert.That(namedSplit.Manoeuvres[1].Announce, Is.False, "the merge right after the fork is not said");

            var longSplit = ThroughTheSplit(far, right: true);
            Assert.That(Kinds(longSplit), Is.EqualTo("fork:right merge-caution:left arrive:ahead"));
            Assert.That(longSplit.Manoeuvres[0].Announce, Is.True);
            Assert.That(longSplit.Manoeuvres[1].Announce, Is.True, "the other road joins 600 m after the fork");
        });
    }

    [Test]
    public void OneWay_ARouteGoesAroundTheRingNotBack()
    {
        var g = NaviRoads.Rings().Graph();
        int inner = NaviGraphTests.EdgeAt(g, 0, 200);
        float lap = g.EdgeLength[inner];
        // The inner carriageway runs clockwise: east, south, west, north. From the south to the east is three quarters of a lap
        var navi = Navi(g);
        var around = navi.Route(P(0, 200), true, new Vector3(-1, 0, 0), P(200, 0), false, true).Route!;
        var ahead = navi.Route(P(200, 0), true, new Vector3(0, 0, 1), P(0, 200), false, true).Route!;

        Assert.Multiple(() =>
        {
            Assert.That(ahead.Length, Is.EqualTo(lap / 4).Within(5));
            Assert.That(ahead.Path.Edges, Is.EqualTo(new[] { inner }));
            Assert.That(around.Length, Is.EqualTo(lap * 3 / 4).Within(5));
            // Past the place where the loop's lane file starts and ends: the same edge twice
            Assert.That(around.Path.Edges, Is.EqualTo(new[] { inner, inner }));
            Assert.That(around.Manoeuvres.Select(m => m.Kind), Is.EqualTo(new[] { ManoeuvreKind.Arrive }));
            Assert.That(around.Line.Min(p => p.X), Is.LessThan(-195), "by the west side");
            Assert.That(around.LineDistance[^1], Is.EqualTo(around.Length));
        });
    }

    [Test]
    public void RingWithAShortCut_RoutesByTheCarriagewayOfTheDirection()
    {
        var g = NaviRoads.RingWithAShortCut().Graph();
        var navi = Navi(g);
        NaviRoute To(float fromRadius, float fromDegrees, float toRadius, float toDegrees)
        {
            var answer = navi.Route(NaviRoads.Polar(fromRadius, fromDegrees), true, null, NaviRoads.Polar(toRadius, toDegrees), false, true);
            Assert.That(answer.Route, Is.Not.Null, answer.Error);
            return answer.Route!;
        }

        Assert.Multiple(() =>
        {
            // Clockwise inside, from 30 to 240 degrees: on the ring (the cut is one slow lane), past the exit and the on-ramp
            var inner = To(300, 30, 300, 240);
            Assert.That(inner.Length, Is.EqualTo(2 * MathF.PI * 301.6f * 210 / 360).Within(8));
            Assert.That(Kinds(inner), Is.EqualTo("fork:keep merge-caution:right arrive:ahead"));
            Assert.That(inner.Manoeuvres[0].Announce, Is.False);
            Assert.That(inner.Manoeuvres[1].Distance, Is.EqualTo(2 * MathF.PI * 301.6f * 190 / 360).Within(25), "the on-ramp comes alongside at about 220 degrees");

            // To a place on the cut: off to the right where the single lane leaves
            var onCut = To(300, 30, 250, 62);
            Assert.That(Kinds(onCut), Is.EqualTo("fork:right arrive:ahead"));
            Assert.That(onCut.Manoeuvres[0].Distance, Is.EqualTo(2 * MathF.PI * 300 * 22 / 360).Within(15), "the gore is at about 52 degrees");

            // From the cut back onto the ring: the ring is on the left of the lane that joins it
            var back = To(250, 62, 300, 300);
            Assert.That(Kinds(back), Is.EqualTo("join:left arrive:ahead"));

            // The outer carriageway runs the other way: from 30 to 300 degrees is a quarter, not three
            var outer = To(315.25f, 30, 315.25f, 300);
            Assert.That(outer.Length, Is.EqualTo(2 * MathF.PI * 313.6f / 4).Within(8));
            Assert.That(Kinds(outer), Is.EqualTo("arrive:ahead"), "nothing to say where one lane file ends and the next starts");
        });
    }

    [Test]
    public void OneWay_ThePlaceBehindOnARoadThatDoesNotLoopHasNoRoute()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        var answer = Navi(g).Route(P(1500, 0), true, East, P(100, 0), false, true);

        Assert.That(answer.Route, Is.Null);
        Assert.That(answer.Error, Is.EqualTo(NaviRouteAnswer.NoRoute));
    }

    [Test]
    public void SeparatePiece_HasNoRoute()
    {
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(1000, 0))
            .Lane("far", P(0, 500), P(1000, 500))
            .Graph();
        var navi = Navi(g);

        Assert.That(navi.Route(P(100, 0), true, East, P(800, 500), false, false).Error, Is.EqualTo(NaviRouteAnswer.NoRoute));
        Assert.That(navi.Route(P(100, 0), true, East, P(800, 0), false, false).Route, Is.Not.Null);
        Assert.That(navi.Route(P(100, 0), true, East, P(800, 5000), false, false).Error, Is.EqualTo(NaviRouteAnswer.NoRoadAtDestination), "5 km from every lane");
        Assert.That(navi.Route(P(100, 5000), true, East, P(800, 0), false, false).Error, Is.EqualTo(NaviRouteAnswer.NoRoadAtStart));
    }

    [Test]
    public void Pin_TakesTheCarriagewayThatCanBeReached()
    {
        // Two carriageways 15 m apart that never meet; the pin is on the one going the other way
        var g = new TestRoad()
            .Lane("east", P(0, 0), P(2000, 0))
            .Lane("west", P(2000, 15), P(0, 15))
            .Graph();
        var navi = Navi(g);
        var pin = navi.Route(P(100, 0), true, East, P(1500, 15), false, false);
        var place = navi.Route(P(100, 0), true, East, P(1500, 15), false, true);

        Assert.That(pin.Route, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(pin.Route!.Length, Is.EqualTo(1400).Within(2));
            Assert.That(pin.Route.Path.To.Distance, Is.EqualTo(15).Within(0.5f));
            // The pin is across the road, to the right of a car heading east
            Assert.That(pin.Route.Manoeuvres[^1].Side, Is.EqualTo(ManoeuvreSide.Right));
            Assert.That(pin.Route.Manoeuvres[^1].Clips, Is.EqualTo(new[] { "ar.soon", "ar.right" }));
            Assert.That(pin.Route.Manoeuvres[^1].Short, Is.EqualTo(new[] { "ar.done" }));
            Assert.That(place.Error, Is.EqualTo(NaviRouteAnswer.NoRoute), "a landmark is a place: only its own lane counts");
        });
    }

    [Test]
    public void StartOnALaneThatLeadsNowhere_StartsOnTheRoadBesideIt()
    {
        // A car at the end of the exit's lane (it ends at x = 1500, as the lane a parking area ends in), 17 m from the
        // road: the road takes it on, as the car can drive onto it
        var g = NaviRoads.Exit().Graph();
        var navi = Navi(g);
        int road = NaviGraphTests.EdgeAt(g, 2500, 0), exit = NaviGraphTests.EdgeAt(g, 1400, 20);
        Assert.That(g.Out(exit).Length, Is.Zero, NaviGraphTests.Describe(g));

        Assert.Multiple(() =>
        {
            foreach (Vector3? heading in new Vector3?[] { null, East })
            {
                var answer = navi.Route(P(1400, 20), true, heading, P(2500, 0), false, true);
                Assert.That(answer.Route, Is.Not.Null, answer.Error);
                Assert.That(answer.Route!.Path.Edges[0], Is.EqualTo(road));
                Assert.That(answer.Route.Path.From.Distance, Is.EqualTo(17).Within(0.5f));
                Assert.That(answer.Route.Length, Is.EqualTo(1100).Within(2));
            }

            // Where the road beside can't get there either, there is still no route
            Assert.That(navi.Route(P(1400, 20), true, null, P(100, 0), false, true).Error, Is.EqualTo(NaviRouteAnswer.NoRoute));
        });

        // Only a lane that runs the same way: not the other carriageway
        var oneWay = new TestRoad()
            .Lane("stub", P(1000, 0), P(1500, 0))
            .Lane("west", P(3000, 12), P(0, 12))
            .Graph();
        Assert.That(Navi(oneWay).Route(P(1400, 0), true, null, P(100, 12), false, true).Error, Is.EqualTo(NaviRouteAnswer.NoRoute));
    }

    [Test]
    public void PlaceOnALaneThatNoRoadReaches_IsReachedOnTheRoadBesideIt()
    {
        // A lane that starts beside the road at x = 1500 and joins it (as the lane a junction's traffic starts on), a
        // place on it: no road leads onto that lane, the road beside it stands in
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("s", P(1500, 12), P(1700, 12), P(1800, 6), P(1860, 3.5f))
            .ConnectEnd("s", "b")
            .Graph();
        var navi = Navi(g);
        var answer = navi.Route(P(100, 0), true, East, P(1600, 12), false, true);

        Assert.That(answer.Route, Is.Not.Null, $"{answer.Error}\n{NaviGraphTests.Describe(g)}");
        Assert.Multiple(() =>
        {
            Assert.That(answer.Route!.Path.To.Edge, Is.EqualTo(NaviGraphTests.EdgeAt(g, 1600, 3)));
            Assert.That(answer.Route.Path.To.Distance, Is.EqualTo(9).Within(0.5f));
            Assert.That(answer.Route.Length, Is.EqualTo(1500).Within(2));
            Assert.That(answer.Route.Manoeuvres[^1].Side, Is.EqualTo(ManoeuvreSide.Right), "the place is beside the road");
        });
    }

    [Test]
    public void Pin_OnARoadStaysOnThatRoad()
    {
        // The pin is on the exit ramp, the road passes 17 m from it: the ramp is what was clicked
        var g = NaviRoads.Exit().Graph();
        var route = Route(g, P(100, 0), P(1400, 20));

        Assert.That(route.Path.Edges[^1], Is.EqualTo(NaviGraphTests.EdgeAt(g, 1400, 20)));
        Assert.That(route.Manoeuvres[^1].Side, Is.EqualTo(ManoeuvreSide.Ahead));
    }

    [TestCase(-20, ManoeuvreSide.Left)]
    [TestCase(30, ManoeuvreSide.Right)]
    [TestCase(4, ManoeuvreSide.Ahead)]
    public void Arrival_SaysTheSideOfThePlace(float z, ManoeuvreSide side)
    {
        // A parking slot beside a three-lane road (lanes at z = 0, 3 and 6)
        var g = NaviRoads.ForkOfThree().Graph();
        var route = Navi(g).Route(P(100, 0), true, East, P(300, z, 0.5f), true, true).Route!;

        Assert.That(route.Manoeuvres[^1].Side, Is.EqualTo(side));
        Assert.That(route.Length, Is.EqualTo(200).Within(2));
    }

    [Test]
    public void Start_UsesTheHeadingOnlyWhereALaneRunsThatWay()
    {
        var g = NaviRoads.Rings().Graph();
        int inner = NaviGraphTests.EdgeAt(g, 0, 200), outer = NaviGraphTests.EdgeAt(g, 0, 210);
        var navi = Navi(g);
        var between = P(205, 0);

        Assert.Multiple(() =>
        {
            Assert.That(navi.Route(between, true, new Vector3(0, 0, 1), P(-200, 0), false, false).Route!.Path.Edges[0], Is.EqualTo(inner));
            Assert.That(navi.Route(between, true, new Vector3(0, 0, -1), P(-200, 0), false, false).Route!.Path.Edges[0], Is.EqualTo(outer));
            // Across the road (a car spun round): the nearest lane
            Assert.That(navi.Route(P(203, 0), true, East, P(-200, 0), false, false).Route!.Path.Edges[0], Is.EqualTo(inner));
            // In a parking area 100 m from the road
            Assert.That(navi.Route(P(310, 0), true, null, P(-200, 0), false, false).Route!.Path.Edges[0], Is.EqualTo(outer));
        });
    }

    [Test]
    public void Router_TakesTheQuickerOfTwoWays()
    {
        // A loop off the road and back: 3 lanes all the way on the road, 400 m longer through the loop
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("e", P(1002, 3), P(1100, 9), P(1200, 200), P(1800, 200), P(1900, 9), P(2000, 6), P(2060, 3.5f))
            .Junction("b", P(1000, 3), "e")
            .ConnectEnd("e", "b")
            .Graph();
        var route = Route(g, P(100, 0), P(2800, 0));

        Assert.That(route.Length, Is.EqualTo(2700).Within(3), NaviGraphTests.Describe(g));
        Assert.That(route.Path.Edges, Does.Not.Contain(NaviGraphTests.EdgeAt(g, 1500, 200)));
        // Staying on the road past the lane that leaves, then that lane coming back from the right
        Assert.That(Kinds(route), Is.EqualTo("fork:keep merge-caution:right arrive:ahead"));
    }

    [Test]
    public void RouteAnswer_NamesTheClipsOfTheStart()
    {
        var g = NaviRoads.ForkOfThree().Graph();
        var answer = Navi(g).Route(P(100, 0), true, East, P(2900, 0), false, false);
        using var json = System.Text.Json.JsonDocument.Parse(NaviJson.Route(answer));
        var say = json.RootElement.GetProperty("say");

        Assert.Multiple(() =>
        {
            Assert.That(say.GetProperty("start").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "sys.start", "sys.caution" }));
            // 2.8 km: 「目的地まで、およそ3キロです。」 2 minutes at 80 km/h
            Assert.That(say.GetProperty("remaining").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "rem.lead", "rem.km.3" }));
            Assert.That(say.GetProperty("eta").EnumerateArray().Select(c => c.GetString()), Is.EqualTo(new[] { "eta.lead", "eta.min.2" }));
        });
    }

    [Test]
    public void Clips_ForDistancesAndTimesAreTheNearestThereIs()
    {
        Assert.Multiple(() =>
        {
            Assert.That(NaviClips.Remaining(300), Is.Empty);
            Assert.That(NaviClips.Remaining(12_400), Is.EqualTo(new[] { "rem.lead", "rem.km.10" }));
            Assert.That(NaviClips.Remaining(13_000), Is.EqualTo(new[] { "rem.lead", "rem.km.15" }));
            Assert.That(NaviClips.Remaining(180_000), Is.EqualTo(new[] { "rem.lead", "rem.km.50" }));
            Assert.That(NaviClips.Eta(10), Is.Empty);
            Assert.That(NaviClips.Eta(7 * 60), Is.EqualTo(new[] { "eta.lead", "eta.min.5" }));
            Assert.That(NaviClips.Eta(3 * 3600), Is.EqualTo(new[] { "eta.lead", "eta.min.60" }));
        });
    }
}
