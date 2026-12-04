using System.Numerics;
using System.Text.Json;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>Surface streets: which roads are streets, turns at intersections, leaving and joining the expressway</summary>
public class NaviStreetTests
{
    private static readonly Vector3 East = new(1, 0, 0);
    private static readonly Vector3 South = new(0, 0, 1);

    private static NaviService Navi(RoadGraph graph, NaviAnnotationFile? names = null) => new(new NaviParams { Enabled = true }, "test_track", false, graph, names, []);

    private static NaviRoute Route(NaviService navi, Vector3 from, Vector3 heading, Vector3 to)
    {
        var answer = navi.Route(from, true, heading, to, false, false);
        Assert.That(answer.Route, Is.Not.Null, $"{answer.Error}\n{NaviGraphTests.Describe(navi.Graph!)}");
        return answer.Route!;
    }

    private static string Kinds(NaviRoute route) => string.Join(" ", route.Manoeuvres.Select(m => $"{NaviJson.KindName(m.Kind)}:{NaviJson.SideName(m.Side)}"));

    /// <summary>The southbound street, north of the intersection</summary>
    private static readonly Vector3 OnTheStreet = P(1601.5f, 200);
    private static readonly Vector3 OnTheExpressway = P(100, 1.5f, 10);

    [Test]
    public void Streets_AreTheRoadsThatCrossAtGrade()
    {
        var g = NaviRoads.Interchange(junction: true).Graph();
        var classes = RoadClasses.Of(g);
        int Edge(float x, float z, float y = 0) => g.SnapAll(P(x, z, y), 3, 2)[0].Edge;

        Assert.Multiple(() =>
        {
            Assert.That(classes.Crossings, Is.GreaterThanOrEqualTo(4), "two streets each way, and the turns over the lanes");
            Assert.That(classes.Surface[Edge(1601.5f, 600)], Is.True, "the southbound street");
            Assert.That(classes.Surface[Edge(1300, 298.5f)], Is.True, "the eastbound street");
            Assert.That(classes.Surface[Edge(2000, 298.5f)], Is.True);
            Assert.That(classes.Intersection[g.EdgeTo[Edge(1601.5f, 200)]], Is.True, "the street parts 10 m before it crosses the other");
            // The expressways cross the streets and each other, but 10 or more metres above
            Assert.That(classes.Surface[Edge(500, 0, 10)], Is.False);
            Assert.That(classes.Surface[Edge(3500, 0, 10)], Is.False);
            Assert.That(classes.Surface[Edge(1500, 1500, 25)], Is.False);
            Assert.That(classes.Surface[Edge(2300, 60, 14)], Is.False, "the branch to the other expressway");
            Assert.That(classes.Surface[Edge(1050, 4.5f, 10)], Is.False, "the exit lane beside the expressway");
        });
    }

    [Test]
    public void LeavingTheExpressway_IsAnExit_AndTheTurnAtTheIntersectionIsALeftTurn()
    {
        var navi = Navi(NaviRoads.Interchange().Graph());
        var route = Route(navi, OnTheExpressway, East, P(2000, 298.5f));

        // Without streets the ramp that leads on was a fork to the right, and the corner a fork to the left
        Assert.That(Kinds(route), Is.EqualTo("exit:right turn:left arrive:ahead"));
        var (exit, turn) = (route.Manoeuvres[0], route.Manoeuvres[1]);
        Assert.Multiple(() =>
        {
            Assert.That(exit.Clips, Is.EqualTo(new[] { "dir.right_mid", "br.exit" }), "まもなく、右方向、出口です。");
            Assert.That(exit.Surface, Is.False);
            Assert.That(turn.Surface, Is.True);
            Assert.That(turn.Angle, Is.InRange(-100, -80));
            Assert.That(turn.Distance - exit.Distance, Is.InRange(600, 800));
            // 「およそ300メートル先、交差点を、左折です。」 / 「まもなく、左折です。」; the first pack says 「左方向です。」
            Assert.That(turn.Template, Is.EqualTo(NaviClips.TemplateCall));
            Assert.That(turn.Clips, Is.EqualTo(new[] { "br.cross", "dir.turn_left" }));
            Assert.That(turn.Short, Is.EqualTo(new[] { "dir.turn_left" }));
            Assert.That(turn.Fallback, Is.EqualTo(new[] { "dir.left" }));
        });
    }

    [Test]
    public void BranchOntoAnotherExpressway_StaysAFork()
    {
        var navi = Navi(NaviRoads.Interchange(junction: true).Graph());
        var route = Route(navi, OnTheExpressway, East, P(1497, 1500, 25));
        // Past the exit to the streets first: staying on the road, not said
        var branch = route.Manoeuvres.First(m => m.Announce);

        Assert.That(Kinds(route), Does.StartWith("fork:keep fork:right"));
        Assert.That(branch.Kind, Is.EqualTo(ManoeuvreKind.Fork), Kinds(route));
        Assert.That(branch.Side, Is.EqualTo(ManoeuvreSide.Right));
        Assert.That(branch.Clips, Is.EqualTo(new[] { "br.fork", "dir.right" }), "分岐を、右方向です。");
    }

    [Test]
    public void RightTurn_AndStraightOnWithTheStreet()
    {
        var navi = Navi(NaviRoads.Interchange().Graph());
        var right = Route(navi, OnTheStreet, South, P(1300, 301.5f));
        var straight = Route(navi, OnTheStreet, South, P(1601.5f, 600));

        Assert.Multiple(() =>
        {
            Assert.That(Kinds(right), Is.EqualTo("turn:right arrive:ahead"));
            Assert.That(right.Manoeuvres[0].Clips, Is.EqualTo(new[] { "br.cross", "dir.turn_right" }));
            Assert.That(right.Manoeuvres[0].Fallback, Is.EqualTo(new[] { "dir.right" }));
            // Straight on with the street past the turns is nothing to say; the merges and crossings neither
            Assert.That(Kinds(straight), Is.EqualTo("arrive:ahead"));
            // Streets are driven at 40 km/h
            Assert.That(straight.Seconds, Is.EqualTo(straight.Length / (RoadClasses.SurfaceKph / 3.6f)).Within(1));
        });
    }

    [Test]
    public void FromTheStreetsOntoTheExpressway_IsAnEntrance()
    {
        var navi = Navi(NaviRoads.Interchange().Graph());
        var route = Route(navi, OnTheStreet, South, P(3500, 1.5f, 10));

        Assert.That(Kinds(route), Does.StartWith("turn:left enter:left join:left"));
        var enter = route.Manoeuvres[1];
        Assert.Multiple(() =>
        {
            Assert.That(enter.Surface, Is.True);
            Assert.That(enter.Clips, Is.EqualTo(new[] { "dir.left_mid", "br.entrance" }), "左方向、入口です。");
            Assert.That(enter.Fallback, Is.EqualTo(new[] { "dir.left" }));
        });
    }

    /// <summary>
    /// A street crossed at grade at x = 1600 ("e"/"w" east-west, "s"/"n" north-south), and a slip road that leaves the
    /// eastbound lane at x = 2400 at a shallow angle, with no intersection there, and climbs onto an expressway to the
    /// north ("ea", "eb" at z = 0 and 3, 10 m up)
    /// </summary>
    private static TestRoad SlipRoad() => new TestRoad()
        .Lane("e", P(0, 298.5f), P(4000, 298.5f))
        .Lane("w", P(4000, 301.5f), P(0, 301.5f))
        .Lane("s", P(1601.5f, 0), P(1601.5f, 1000))
        .Lane("n", P(1598.5f, 1000), P(1598.5f, 0))
        .Lane("ea", P(0, 0, 10), P(6000, 0, 10))
        .Lane("eb", P(0, 3, 10), P(6000, 3, 10))
        .Lane("r", P(2402, 297.5f), P(2600, 288, 0.5f), P(3000, 200, 4), P(3400, 60, 9), P(3600, 8, 10), P(3700, 5, 10), P(3760, 3.5f, 10))
        .Junction("e", P(2400, 298.5f), "r")
        .ConnectEnd("r", "eb");

    [Test]
    public void SlipRoadOffTheStreet_IsAnEntrance_CalledAtTheStreetsDistances()
    {
        var navi = Navi(SlipRoad().Graph());
        var route = Route(navi, P(2000, 298.5f), East, P(5000, 1.5f, 10));
        var enter = route.Manoeuvres.First(m => m.Kind == ManoeuvreKind.Enter);

        Assert.Multiple(() =>
        {
            Assert.That(Kinds(route), Does.StartWith("enter:left"));
            Assert.That(navi.Classes!.Intersection[enter.Node], Is.False, "the slip road leaves the street where nothing crosses");
            Assert.That(enter.Surface, Is.True, "leaving a street: the script calls it at the distances of the streets");
            Assert.That(enter.Clips, Is.EqualTo(new[] { "dir.left_mid", "br.entrance" }), "左方向、入口です。");
        });
    }

    /// <summary>
    /// The southbound street parts in a Y 100 m before it crosses the other street; the left way leaves it at about
    /// 15° and bends east about 60 m after the ways part, within the same lane, with no node at the bend
    /// </summary>
    private static TestRoad YWithABendInTheLane() => new TestRoad()
        .Lane("e", P(0, 298.5f), P(4000, 298.5f))
        .Lane("w", P(4000, 301.5f), P(0, 301.5f))
        .Lane("s", P(1601.5f, 0), P(1601.5f, 1000))
        .Lane("n", P(1598.5f, 1000), P(1598.5f, 0))
        .Lane("y", P(1602, 202), P(1622.5f, 280), P(1630, 282), P(2400, 282))
        .Junction("s", P(1601.5f, 200), "y");

    [Test]
    public void YWhoseWayBendsWithinTheLane_IsStillATurn()
    {
        var navi = Navi(YWithABendInTheLane().Graph());
        var route = Route(navi, P(1601.5f, 100), South, P(2200, 282));
        var turn = route.Manoeuvres.FirstOrDefault(m => m.Kind == ManoeuvreKind.Turn);

        Assert.Multiple(() =>
        {
            Assert.That(Kinds(route), Does.StartWith("turn:left"), "the way bends left 60 m on: the turn is said at the Y, not left out");
            Assert.That(turn?.Distance, Is.EqualTo(124).Within(5), "where the ways part, before the bend (about 180 m)");
            Assert.That(turn?.Angle, Is.LessThan(-60), "the bend's angle, not the Y's");
        });
    }

    [Test]
    public void NamedIntersection_IsSaidWithItsNameAndSigns()
    {
        var names = new NaviAnnotationFile
        {
            Names = { ["ekimae"] = new NaviNameEntry { Ja = "駅前", Kana = "えきまえ", En = "Ekimae" }, ["minato"] = new NaviNameEntry { Ja = "港", Kana = "みなと", En = "Minato" } },
            Junctions =
            [
                new NaviJunctionEntry
                {
                    At = [1600, 300], Kind = "cross", Name = "ekimae", Clip = "cr.ekimae",
                    Branches = [new NaviBranchEntry { Toward = [1800, 298.5f], Signs = ["minato"] }]
                }
            ]
        };
        var navi = Navi(NaviRoads.Interchange().Graph(), names);
        var turn = Route(navi, OnTheStreet, South, P(2000, 298.5f)).Manoeuvres[0];

        Assert.Multiple(() =>
        {
            Assert.That(navi.Annotations!.Report, Has.Some.StartsWith("matched: junction 0 (ekimae) -> 2 nodes"), string.Join("\n", navi.Annotations.Report));
            Assert.That(turn.Kind, Is.EqualTo(ManoeuvreKind.Turn));
            Assert.That(turn.Name?.Ja, Is.EqualTo("駅前"));
            // 「駅前交差点を、左折、港、方面です。」
            Assert.That(turn.Clips, Is.EqualTo(new[] { "cr.ekimae", "dir.turn_left_mid", "tw.minato", "br.toward" }));
            Assert.That(turn.Short, Is.EqualTo(new[] { "dir.turn_left" }));
        });
    }

    [Test]
    public void Areas_OverrideTheGeometry()
    {
        // An expressway fork made a street (a Y where the road parts), and the intersection made an expressway's
        var surface = new NaviAnnotationFile { Areas = [new NaviAreaEntry { At = [500, 0], Radius = 100, Road = "surface" }] };
        var expressway = new NaviAnnotationFile { Areas = [new NaviAreaEntry { At = [1600, 300], Radius = 60, Road = "expressway" }] };
        var fork = Route(Navi(NaviRoads.Fork().Graph(), surface), P(100, 0), East, P(1500, -60));
        var noStreets = Route(Navi(NaviRoads.Interchange().Graph(), expressway), OnTheStreet, South, P(2000, 298.5f));

        Assert.Multiple(() =>
        {
            Assert.That(Kinds(fork), Is.EqualTo("turn:bear-left arrive:ahead"));
            Assert.That(fork.Manoeuvres[0].Clips, Is.EqualTo(new[] { "br.cross", "dir.bear_left" }), "交差点を、斜め左方向です。");
            Assert.That(noStreets.Manoeuvres[0].Kind, Is.Not.EqualTo(ManoeuvreKind.Turn), Kinds(noStreets));
            Assert.That(noStreets.Manoeuvres[0].Surface, Is.False);
        });
    }

    [Test]
    public void GraphAnswer_MarksTheStreets()
    {
        var navi = Navi(NaviRoads.Interchange().Graph());
        using var json = JsonDocument.Parse(navi.GraphAnswer(false, false)!.Bytes);
        var root = json.RootElement;
        var flags = root.GetProperty("edges").EnumerateArray().Select(e => e[3].GetInt32()).ToList();
        var classes = navi.Classes!;

        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("edgeFlags").GetProperty("surface").GetInt32(), Is.EqualTo(4));
            for (int e = 0; e < flags.Count; e++) Assert.That((flags[e] & 4) != 0, Is.EqualTo(classes.Surface[e]), $"edge {e}");
            Assert.That(flags.Count(f => (f & 4) != 0), Is.GreaterThan(4));
            Assert.That(flags.Count(f => (f & 4) == 0), Is.GreaterThan(2));
        });

        using var info = JsonDocument.Parse(navi.Info());
        Assert.That(info.RootElement.GetProperty("graph").GetProperty("intersections").GetInt32(), Is.EqualTo(classes.Intersections));
    }

    [Test]
    public void RouteAnswer_CarriesTheTurn()
    {
        var navi = Navi(NaviRoads.Interchange().Graph());
        var answer = navi.Route(OnTheStreet, true, South, P(2000, 298.5f), false, false);
        using var json = JsonDocument.Parse(NaviJson.Route(answer));
        var turn = json.RootElement.GetProperty("manoeuvres")[0];

        Assert.Multiple(() =>
        {
            Assert.That(turn.GetProperty("kind").GetString(), Is.EqualTo("turn"));
            Assert.That(turn.GetProperty("side").GetString(), Is.EqualTo("left"));
            Assert.That(turn.GetProperty("surface").GetBoolean(), Is.True);
            Assert.That(turn.GetProperty("angle").GetInt32(), Is.InRange(-100, -80));
        });
    }

    [Test]
    public void Chime_IsAToneOfItsOwn()
    {
        var wav = NaviChime.Wav;
        var samples = NaviChime.Samples();
        double Rms(int from, int to) => Math.Sqrt(samples[from..to].Select(s => s * s).Average());
        double Db(double v) => 20 * Math.Log10(v);
        // The strength of a frequency over the first 200 ms (Goertzel)
        double Tone(double hz)
        {
            int n = NaviChime.Rate / 5;
            double k = 2 * Math.Cos(2 * Math.PI * hz / NaviChime.Rate), s1 = 0, s2 = 0;
            for (int i = 0; i < n; i++) (s1, s2) = (samples[i] + k * s1 - s2, s1);
            return Math.Sqrt(s1 * s1 + s2 * s2 - k * s1 * s2) / n;
        }

        Assert.Multiple(() =>
        {
            Assert.That(System.Text.Encoding.ASCII.GetString(wav, 0, 4), Is.EqualTo("RIFF"));
            Assert.That(BitConverter.ToInt32(wav, 24), Is.EqualTo(24_000), "24 kHz");
            Assert.That(BitConverter.ToInt16(wav, 34), Is.EqualTo(16), "16 bit");
            Assert.That(BitConverter.ToInt32(wav, 40), Is.EqualTo(samples.Length * 2));
            Assert.That(samples.Length, Is.EqualTo(NaviChime.Rate * NaviChime.Milliseconds / 1000));
            Assert.That(Db(samples.Max(Math.Abs)), Is.EqualTo(-7.5).Within(0.2), "peak");
            Assert.That(Math.Abs(samples[0]), Is.LessThan(0.01), "a soft start");
            Assert.That(Math.Abs(samples[^1]), Is.LessThan(0.001), "and a silent end");
            // A bell-like B flat: the fundamental strong, the octave and the double octave about 30 dB under it
            Assert.That(Db(Tone(466.16) / Tone(932.3)), Is.InRange(22, 40));
            Assert.That(Db(Tone(466.16) / Tone(1864.6)), Is.InRange(22, 40));
            Assert.That(Db(Tone(466.16) / Tone(700)), Is.GreaterThan(30), "nothing between");
            // Dies away: more than 20 dB down when the voice starts
            int lead = NaviChime.Rate * NaviChime.LeadMilliseconds / 1000;
            Assert.That(Db(Rms(lead - 2400, lead) / Rms(0, 2400)), Is.LessThan(-20));
            Assert.That(NaviChime.LeadMilliseconds, Is.LessThan(NaviChime.Milliseconds));
            Assert.That(NaviChime.Revision, Has.Length.EqualTo(16));
        });
    }

    [Test]
    public void StartChime_IsAHighNoteThenTheChimesNote()
    {
        var wav = NaviStartChime.Wav;
        var samples = NaviStartChime.Samples();
        int ms = NaviChime.Rate / 1000;
        int second = NaviStartChime.SecondMilliseconds * ms;
        double Rms(int from, int to) => Math.Sqrt(samples[from..to].Select(s => s * s).Average());
        double Db(double v) => 20 * Math.Log10(v);
        // The strength of a frequency over 200 ms from a sample on (Goertzel)
        double Tone(double hz, int from)
        {
            int n = NaviChime.Rate / 5;
            double k = 2 * Math.Cos(2 * Math.PI * hz / NaviChime.Rate), s1 = 0, s2 = 0;
            for (int i = from; i < from + n; i++) (s1, s2) = (samples[i] + k * s1 - s2, s1);
            return Math.Sqrt(s1 * s1 + s2 * s2 - k * s1 * s2) / n;
        }

        Assert.Multiple(() =>
        {
            Assert.That(System.Text.Encoding.ASCII.GetString(wav, 0, 4), Is.EqualTo("RIFF"));
            Assert.That(BitConverter.ToInt32(wav, 24), Is.EqualTo(24_000), "24 kHz");
            Assert.That(BitConverter.ToInt16(wav, 34), Is.EqualTo(16), "16 bit");
            Assert.That(BitConverter.ToInt32(wav, 40), Is.EqualTo(samples.Length * 2));
            Assert.That(samples.Length, Is.EqualTo(NaviStartChime.Milliseconds * ms));
            Assert.That(Db(samples.Max(Math.Abs)), Is.EqualTo(-7.5).Within(0.2), "the peak of the chime");
            Assert.That(Math.Abs(samples[0]), Is.LessThan(0.01), "a soft start");
            Assert.That(Math.Abs(samples[^1]), Is.LessThan(0.001), "and a silent end");
            // "ピン": D alone before the second note, a major third over the chime's B flat
            double interval = NaviStartChime.High / NaviChime.Fundamental;
            Assert.That(interval, Is.EqualTo(Math.Pow(2, 4 / 12.0)).Within(0.001), "a major third");
            Assert.That(Db(Tone(587.33, 50 * ms) / Tone(466.16, 50 * ms)), Is.GreaterThan(30), "the high note first");
            Assert.That(Db(Tone(587.33, 50 * ms) / Tone(1174.7, 50 * ms)), Is.InRange(22, 40), "with the chime's faint octave");
            // Short: down more than 10 dB when the second note strikes, gone 120 ms after it
            Assert.That(Db(Rms(second - 30 * ms, second) / Rms(0, 30 * ms)), Is.LessThan(-10));
            Assert.That(Db(Tone(466.16, second + 150 * ms) / Tone(587.33, second + 150 * ms)), Is.GreaterThan(30), "then the chime's note alone");
            // "ポーン": the chime's own note, as loud, and dying away as it does
            Assert.That(Db(samples[second..(second + 50 * ms)].Max(Math.Abs) / samples[..second].Max(Math.Abs)), Is.InRange(0, 3), "the second note a little louder");
            int lead = NaviStartChime.LeadMilliseconds * ms;
            Assert.That(Db(Rms(lead - 100 * ms, lead) / Rms(second, second + 100 * ms)), Is.LessThan(-20), "more than 20 dB down when the voice starts");
            Assert.That(NaviStartChime.LeadMilliseconds, Is.EqualTo(1300).And.LessThan(NaviStartChime.Milliseconds));
            Assert.That(NaviStartChime.Revision, Has.Length.EqualTo(16).And.Not.EqualTo(NaviChime.Revision));
            Assert.That(NaviChime.Revision, Is.EqualTo("C78A5984D4642E8E"), "the chime itself has not changed");
        });
    }

    [Test]
    public void Info_NamesTheChime()
    {
        var navi = Navi(NaviRoads.Fork().Graph());
        using var info = JsonDocument.Parse(navi.Info());
        var chime = info.RootElement.GetProperty("chime");
        var start = chime.GetProperty("start");

        Assert.Multiple(() =>
        {
            Assert.That(chime.GetProperty("url").GetString(), Is.EqualTo("/acg/navi/chime.wav"));
            Assert.That(chime.GetProperty("rev").GetString(), Is.EqualTo(NaviChime.Revision));
            Assert.That(chime.GetProperty("ms").GetInt32(), Is.EqualTo(1100));
            Assert.That(chime.GetProperty("lead").GetInt32(), Is.EqualTo(1000));
            // The start's tone in the chime's entry: a script before it reads the fields above only
            Assert.That(start.GetProperty("url").GetString(), Is.EqualTo("/acg/navi/start.wav"));
            Assert.That(start.GetProperty("rev").GetString(), Is.EqualTo(NaviStartChime.Revision));
            Assert.That(start.GetProperty("ms").GetInt32(), Is.EqualTo(1400));
            Assert.That(start.GetProperty("lead").GetInt32(), Is.EqualTo(1300));
        });
    }
}
