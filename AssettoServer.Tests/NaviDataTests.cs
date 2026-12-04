using System.Numerics;
using System.Text.Json;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>What the navi reads besides the lanes: names (annotation file), landmarks, the teleport rule, and the clip ids it answers</summary>
public class NaviDataTests
{
    private static readonly Vector3 East = new(1, 0, 0);

    // The road of NaviRoads.Exit: two lanes, the exit lane leaves to the right at about x = 1100
    private const string Names = """
        track: test_track
        version: 3
        frame: { scale: 1.0, note: "x east, z south" }
        names:
          hakozaki: { ja: 箱崎, kana: はこざき, en: Hakozaki }
          ginza:    { ja: 銀座, kana: ぎんざ, en: Ginza }
          ueno:     { ja: 上野, kana: うえの, en: Ueno }
          haneda:   { ja: 羽田, kana: はねだ, en: Haneda }
          kiba:     { ja: 木場, kana: きば, en: Kiba }
          shiodome: { ja: 汐留, kana: しおどめ, en: Shiodome }
        routes:
          - id: c1_in
            ja: 都心環状線 内回り
            line: c1
            shield: C1
            clip: rt.c1_in
            speed: 50
            path: [[1200, 1], [2900, 1]]
          - id: r1
            ja: 1号羽田線
            clip: rt.r1
            path: [[1300, 20], [4000, 20]]
        junctions:
          - at: [1090, 5, 0]
            kind: jct
            name: hakozaki
            clip: jct.hakozaki
            branches:
              - toward: [1300, 1]
                route: c1_in
                signs: [ginza, ueno, kiba, shiodome]
              - toward: [1300, 20]
                route: r1
                signs: [haneda]
        tolls:
          - at: [2000, 1]
        landmarks:
          "Shibaura PA": { ja: 芝浦PA, kana: しばうらパーキングエリア, clip: lm.shibaura_pa, kind: pa }
        """;

    private static NaviRoute Route(NaviService navi, Vector3 from, Vector3 to)
    {
        var answer = navi.Route(from, true, East, to, false, false);
        Assert.That(answer.Route, Is.Not.Null, answer.Error);
        return answer.Route!;
    }

    private static string Kinds(NaviRoute route) => string.Join(" ", route.Manoeuvres.Select(m => $"{NaviJson.KindName(m.Kind)}:{NaviJson.SideName(m.Side)}"));

    [Test]
    public void AnnotationFile_IsReadAsTheDesignWritesIt()
    {
        var file = NaviAnnotationFile.Parse(Names);

        Assert.Multiple(() =>
        {
            Assert.That(file.Track, Is.EqualTo("test_track"));
            Assert.That(file.Version, Is.EqualTo(3));
            Assert.That(file.Frame.Scale, Is.EqualTo(1));
            Assert.That(file.Names["hakozaki"].Ja, Is.EqualTo("箱崎"));
            Assert.That(file.Names["hakozaki"].Kana, Is.EqualTo("はこざき"));
            Assert.That(file.Routes[0].Speed, Is.EqualTo(50));
            Assert.That(file.Routes[0].Path, Has.Count.EqualTo(2));
            Assert.That(file.Routes[0].Line, Is.EqualTo("c1"));
            Assert.That(file.Routes[0].Shield, Is.EqualTo("C1"));
            Assert.That(file.Routes[1].Shield, Is.Null, "a road without a number");
            Assert.That(file.Junctions[0].At, Is.EqualTo(new[] { 1090f, 5, 0 }));
            Assert.That(file.Junctions[0].Branches[0].Signs, Has.Count.EqualTo(4));
            Assert.That(file.Merges, Is.Empty);
            Assert.That(file.Tolls, Has.Count.EqualTo(1));
            Assert.That(file.Landmarks["Shibaura PA"].Clip, Is.EqualTo("lm.shibaura_pa"));
        });
        Assert.That(NaviAnnotationFile.Parse("").Junctions, Is.Empty, "an empty file is no names");

        // Keys with nothing under them, as a half-written file has
        var sparse = NaviAnnotationFile.Parse("track: x\nnames:\nroutes:\n  - id: r\n    path:\njunctions:\n  - name: j\n    branches:\n      - route: r\nmerges:\ntolls:\nlandmarks:\n");
        Assert.Multiple(() =>
        {
            Assert.That(sparse.Names, Is.Empty);
            Assert.That(sparse.Routes.Single().Path, Is.Empty);
            Assert.That(sparse.Junctions.Single().At, Is.Empty);
            Assert.That(sparse.Junctions.Single().Branches.Single().Signs, Is.Empty);
            Assert.That(sparse.Merges, Is.Empty);
            Assert.That(sparse.Landmarks, Is.Empty);
            Assert.That(new NaviAnnotations(sparse, NaviRoads.Exit().Graph()).Unmatched, Is.EqualTo(2), "the junction and the route, without a position");
        });
    }

    [Test]
    public void Annotation_NamesTheJunctionByItsPosition()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        var navi = NaviRouteTests.Navi(g, NaviAnnotationFile.Parse(Names));
        var notes = navi.Annotations!;
        int gore = g.EdgeTo[NaviGraphTests.EdgeAt(g, 1050, 0)], main = NaviGraphTests.EdgeAt(g, 2000, 0), ramp = NaviGraphTests.EdgeAt(g, 2000, 20);

        Assert.Multiple(() =>
        {
            Assert.That(notes.Junctions.Keys, Is.EqualTo(new[] { gore }), string.Join("\n", notes.Report));
            Assert.That(notes.Junctions[gore].Branches[main].Route, Is.EqualTo("c1_in"));
            Assert.That(notes.Junctions[gore].Branches[ramp].Route, Is.EqualTo("r1"));
            Assert.That(notes.RouteOfEdge(main)?.Id, Is.EqualTo("c1_in"));
            Assert.That(notes.RouteOfEdge(ramp)?.Id, Is.EqualTo("r1"));
            Assert.That(notes.RouteOfEdge(NaviGraphTests.EdgeAt(g, 500, 0)), Is.Null, "the path starts after the junction");
            Assert.That(notes.Tolls.Select(t => t.Edge), Is.EqualTo(new[] { main }));
            Assert.That(notes.Unmatched, Is.EqualTo(0));
            Assert.That(notes.Ambiguous, Is.EqualTo(0));
            // The junction, its two branches, the toll and the two routes
            Assert.That(notes.Matched, Is.EqualTo(6));
            Assert.That(notes.HasNames, Is.True);
        });
    }

    [Test]
    public void GraphLabels_GiveEachRouteItsEdgesLineAndShield()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        var notes = NaviRouteTests.Navi(g, NaviAnnotationFile.Parse(Names)).Annotations!;
        using var doc = JsonDocument.Parse(NaviJson.GraphDocument(NaviJson.Graph(g, "test_track", notes)));
        var routes = doc.RootElement.GetProperty("labels").GetProperty("routes").EnumerateArray().ToArray();
        int main = NaviGraphTests.EdgeAt(g, 2000, 0), ramp = NaviGraphTests.EdgeAt(g, 2000, 20);

        Assert.Multiple(() =>
        {
            Assert.That(routes.Select(r => r.GetProperty("id").GetString()), Is.EqualTo(new[] { "c1_in", "r1" }));
            Assert.That(routes[0].GetProperty("line").GetString(), Is.EqualTo("c1"));
            Assert.That(routes[0].GetProperty("shield").GetString(), Is.EqualTo("C1"));
            Assert.That(routes[1].TryGetProperty("line", out _), Is.False, "none given");
            Assert.That(routes[1].TryGetProperty("shield", out _), Is.False, "none given");
            Assert.That(routes[0].GetProperty("edges").EnumerateArray().Select(e => e.GetInt32()), Does.Contain(main));
            Assert.That(routes[1].GetProperty("edges").EnumerateArray().Select(e => e.GetInt32()), Does.Contain(ramp));
        });
    }

    [Test]
    public void NamedJunction_IsSaidWithItsNameAndSigns()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        var navi = NaviRouteTests.Navi(g, NaviAnnotationFile.Parse(Names));

        var staying = Route(navi, P(100, 0), P(2500, 0));
        Assert.That(Kinds(staying), Is.EqualTo("fork:keep route: toll: arrive:ahead"));
        var keep = staying.Manoeuvres[0];
        Assert.Multiple(() =>
        {
            Assert.That(keep.Announce, Is.True, "a junction with a name is worth a sentence even when the route stays on the road");
            Assert.That(keep.Name, Is.EqualTo(new NaviName("hakozaki", "箱崎", "はこざき", "Hakozaki")));
            Assert.That(keep.Toward.Select(n => n.Id), Is.EqualTo(new[] { "ginza", "ueno", "kiba" }), "three names of the sign at most");
            // 「箱崎ジャンクションを、そのまま、銀座、上野、木場、方面です。」
            Assert.That(keep.Clips, Is.EqualTo(new[] { "jct.hakozaki", "dir.keep_mid", "tw.ginza", "tw.ueno", "tw.kiba", "br.toward" }));
            Assert.That(keep.Short, Is.EqualTo(new[] { "dir.keep" }));
            // Without the name's clip: 「ジャンクションを、そのまま、道なりです。」
            Assert.That(keep.Fallback, Is.EqualTo(new[] { "br.jct", "dir.keep" }));

            // 「都心環状線、内回りに入ります。」 right after the junction
            var onto = staying.Manoeuvres[1];
            Assert.That(onto.Route?.Id, Is.EqualTo("c1_in"));
            Assert.That(onto.Clips, Is.EqualTo(new[] { "rt.c1_in" }));
            Assert.That(onto.Template, Is.EqualTo("whole"));
            Assert.That(onto.Distance, Is.EqualTo(keep.Distance).Within(0.1f));

            var toll = staying.Manoeuvres[2];
            Assert.That(toll.Distance, Is.EqualTo(1900).Within(3));
            Assert.That(toll.Clips, Is.EqualTo(new[] { "tg.ahead" }));
            Assert.That(toll.Short, Is.EqualTo(new[] { "tg.soon" }));
        });

        var leaving = Route(navi, P(100, 0), P(3500, 20));
        Assert.That(Kinds(leaving), Is.EqualTo("fork:right route: arrive:ahead"));
        Assert.Multiple(() =>
        {
            Assert.That(leaving.Manoeuvres[0].Clips, Is.EqualTo(new[] { "jct.hakozaki", "dir.right_mid", "tw.haneda", "br.toward" }));
            Assert.That(leaving.Manoeuvres[0].Fallback, Is.EqualTo(new[] { "br.jct", "dir.right" }));
            Assert.That(leaving.Manoeuvres[1].Clips, Is.EqualTo(new[] { "rt.r1" }));
        });
    }

    [Test]
    public void Annotation_GivesTheSpeedOfANamedRoute()
    {
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        var plain = Route(NaviRouteTests.Navi(g), P(1500, 0), P(2500, 0));
        var named = Route(NaviRouteTests.Navi(g, NaviAnnotationFile.Parse(Names)), P(1500, 0), P(2500, 0));

        Assert.That(plain.Seconds, Is.EqualTo(1000 / (80 / 3.6f)).Within(0.5f));
        Assert.That(named.Seconds, Is.EqualTo(1000 / (50 / 3.6f)).Within(0.5f), "the C1 is a 50 km/h road");
    }

    [Test]
    public void Annotation_StillFitsWhenTheLanesAreNumberedAnotherWay()
    {
        // The same road with its lane files in another order: other point, edge and node ids, the same places
        var g = new TestRoad()
            .Lane("e", P(1002, 3), P(1100, 9), P(1200, 20), P(4200, 20))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("a", P(0, 0), P(3000, 0))
            .Junction("b", P(1000, 3), "e")
            .Graph();
        var original = NaviRoads.Exit(leadsOn: true).Graph();
        Assert.That(NaviGraphTests.EdgeAt(g, 2000, 20), Is.Not.EqualTo(NaviGraphTests.EdgeAt(original, 2000, 20)), "the ids did change");

        var navi = NaviRouteTests.Navi(g, NaviAnnotationFile.Parse(Names));
        Assert.That(navi.Annotations!.Unmatched + navi.Annotations.Ambiguous, Is.EqualTo(0), string.Join("\n", navi.Annotations.Report));
        var leaving = Route(navi, P(100, 0), P(3500, 20));
        Assert.That(leaving.Manoeuvres[0].Clips, Is.EqualTo(new[] { "jct.hakozaki", "dir.right_mid", "tw.haneda", "br.toward" }));
    }

    [TestCase("exit", "ic.shiodome", "exit:right arrive:ahead", "dir.right_mid ic.shiodome", "dir.right_mid br.exit")]
    [TestCase("pa", "pa.shibaura", "pa:right arrive:ahead", "dir.right_mid pa.shibaura", "dir.right_mid br.pa")]
    [TestCase("entrance", null, "enter:right arrive:ahead", "dir.right_mid br.entrance", "dir.right")]
    [TestCase("exit", null, "exit:right arrive:ahead", "dir.right_mid br.exit", "dir.right_mid br.exit")]
    public void AnnotatedKinds_ChooseTheSentence(string kind, string? clip, string kinds, string clips, string fallback)
    {
        // The exit that leads on is a fork to the geometry; the annotation knows better
        var g = NaviRoads.Exit(leadsOn: true).Graph();
        var file = new NaviAnnotationFile
        {
            Names = { ["shiodome"] = new NaviNameEntry { Ja = "汐留" } },
            Junctions = { new NaviJunctionEntry { At = [1100, 5], Kind = kind, Name = "shiodome", Clip = clip } }
        };
        var navi = NaviRouteTests.Navi(g, file);

        var leaving = Route(navi, P(100, 0), P(3500, 20));
        Assert.Multiple(() =>
        {
            Assert.That(Kinds(leaving), Is.EqualTo(kinds));
            Assert.That(leaving.Manoeuvres[0].Clips, Is.EqualTo(clips.Split(' ')));
            Assert.That(leaving.Manoeuvres[0].Short, Is.EqualTo(clips.Split(' ')), "the last call names the exit too");
            Assert.That(leaving.Manoeuvres[0].Fallback, Is.EqualTo(fallback.Split(' ')));
            Assert.That(leaving.Manoeuvres[0].Name?.Ja, Is.EqualTo("汐留"));
            Assert.That(Kinds(Route(navi, P(100, 0), P(2500, 0))), Is.EqualTo("arrive:ahead"), "passing an exit on the road is not a manoeuvre");
        });
    }

    [Test]
    public void Annotation_LeavesOutWhatItCannotPlace()
    {
        // Two roads 40 m apart, each with an exit at the same x: the gores are at about (1100, 5) and (1100, 45)
        var g = new TestRoad()
            .Lane("a", P(0, 0), P(3000, 0))
            .Lane("b", P(0, 3), P(3000, 3))
            .Lane("e", P(1002, 3), P(1100, 9), P(1200, 20), P(1500, 20))
            .Junction("b", P(1000, 3), "e")
            .Lane("a2", P(0, 40), P(3000, 40))
            .Lane("b2", P(0, 43), P(3000, 43))
            .Lane("e2", P(1002, 43), P(1100, 49), P(1200, 60), P(1500, 60))
            .Junction("b2", P(1000, 43), "e2")
            .Graph();
        var file = new NaviAnnotationFile
        {
            Junctions =
            {
                new NaviJunctionEntry { At = [1100, 25], Name = "between" },
                new NaviJunctionEntry { At = [1100, 300], Name = "nowhere" },
                new NaviJunctionEntry { At = [1100, 2], Name = "first", Branches = { new NaviBranchEntry { Toward = [1300, 10] }, new NaviBranchEntry { Toward = [1300, 200] } } },
                new NaviJunctionEntry { At = [1097, 8], Name = "taken" },
                new NaviJunctionEntry { At = [1100, 47, 30], Name = "too high" },
                new NaviJunctionEntry { Name = "no position" }
            },
            Merges = { new NaviMergeEntry { At = [1100, 2] } },
            Tolls = { new NaviTollEntry { At = [2000, 400] } },
            Routes = { new NaviRouteEntry { Id = "off", Path = [[100, 300], [200, 300]] }, new NaviRouteEntry { Id = "back", Path = [[2000, 0], [100, 0]] } }
        };
        var notes = new NaviAnnotations(file, g);
        string report = string.Join("\n", notes.Report);

        Assert.Multiple(() =>
        {
            Assert.That(notes.Junctions, Has.Count.EqualTo(1), report);
            Assert.That(notes.Junctions.Values.Single().Entry.Name, Is.EqualTo("first"));
            Assert.That(notes.Junctions.Values.Single().Branches, Is.Empty, "one 'toward' is half way between the two roads, the other far from both");
            Assert.That(notes.Merges, Is.Empty, "no roads join there");
            Assert.That(notes.Tolls, Is.Empty);
            Assert.That(notes.EdgeRoute, Is.All.EqualTo(-1), "no road at the first path, none running that way at the second");
            Assert.That(report, Does.Contain("ambiguous: junction 0 (between) has two places about as near"));
            Assert.That(report, Does.Contain("not matched: junction 1 (nowhere) has nothing within 80 m"));
            Assert.That(report, Does.Contain("matched: junction 2 (first) -> node"));
            Assert.That(report, Does.Contain("ambiguous: junction 2 (first) branch 0"));
            Assert.That(report, Does.Contain("not matched: junction 2 (first) branch 1"));
            Assert.That(report, Does.Contain("not matched: junction 3 (taken) is at a place another junction already took"));
            Assert.That(report, Does.Contain("not matched: junction 4 (too high) has nothing within 80 m"));
            Assert.That(report, Does.Contain("not matched: junction 5 (no position) has no position"));
            Assert.That(report, Does.Contain("not matched: merge 0"));
            Assert.That(report, Does.Contain("not matched: toll 0"));
            Assert.That(report, Does.Contain("not matched: route off"));
            Assert.That(report, Does.Contain("not matched: route back"));
            Assert.That(notes.Ambiguous, Is.EqualTo(2));
            Assert.That(notes.Matched, Is.EqualTo(1));
        });
    }

    [Test]
    public void Annotation_TellsTheDecksApartByHeight()
    {
        // The same road with its exit twice, the second 8 m above the first
        TestRoad Deck(TestRoad road, string suffix, float y) => road
            .Lane("a" + suffix, P(0, 0, y), P(3000, 0, y))
            .Lane("b" + suffix, P(0, 3, y), P(3000, 3, y))
            .Lane("e" + suffix, P(1002, 3, y), P(1100, 9, y), P(1200, 20, y), P(1500, 20, y))
            .Junction("b" + suffix, P(1000, 3, y), "e" + suffix);
        var g = Deck(Deck(new TestRoad(), "", 0), "2", 8).Graph();

        var flat = new NaviAnnotations(new NaviAnnotationFile { Junctions = { new NaviJunctionEntry { At = [1100, 5], Name = "x" } } }, g);
        var upper = new NaviAnnotations(new NaviAnnotationFile { Junctions = { new NaviJunctionEntry { At = [1100, 5, 8.5f], Name = "x" } } }, g);

        Assert.That(flat.Junctions, Is.Empty);
        Assert.That(flat.Ambiguous, Is.EqualTo(1));
        Assert.That(upper.Junctions.Keys.Select(v => g.NodePosition[v].Y), Is.EqualTo(new[] { 8f }));
    }

    [Test]
    public void AnnotatedMerge_CanBeSilenced()
    {
        var g = NaviRoads.OnRamp().Graph();
        var file = new NaviAnnotationFile { Merges = { new NaviMergeEntry { At = [880, 4], Note = "a ramp nobody uses", Announce = false } } };
        var route = Route(NaviRouteTests.Navi(g, file), P(100, 0), P(2500, 0));

        // Still listed, and the lane that ends after it is still part of it
        Assert.That(Kinds(route), Is.EqualTo("merge-caution:right arrive:ahead"));
        Assert.That(route.Manoeuvres[0].Announce, Is.False);
    }

    // The published SRP list (AssettoServer documentation, FastTravelPlugin), a few of its 27 groups, as it is written there
    private const string SrpExcerpt = """
        [EXTRA_RULES]
        ALLOW_WRONG_WAY = 1

        [TELEPORT_DESTINATIONS]
        POINT_0 = Position 1
        POINT_0_POS = 1098.8,25.3,-4642.1
        POINT_0_HEADING = 246
        POINT_0_GROUP = Shibaura PA
        POINT_0_TYPE = PA
        POINT_1 = Position 2
        POINT_1_POS = 1098.8,25.3,-4649.8
        POINT_1_HEADING = 245
        POINT_1_GROUP = Shibaura PA
        POINT_1_TYPE = PA
        POINT_2 = Position 3
        POINT_2_POS = 1098.9,25.3,-4657.4
        POINT_2_HEADING = 246
        POINT_2_GROUP = Shibaura PA
        POINT_2_TYPE = PA
        POINT_17 = Position 1
        POINT_17_POS = -10854.3,12,13422.8
        POINT_17_HEADING = 287
        POINT_17_GROUP = Mirai - Kinko JCT
        POOINT_17_TYPE = SP
        POINT_18 = Position 2
        POINT_18_POS = -10846.2,12,13415.8
        POINT_18_HEADING = 283
        POINT_18_GROUP = Mirai - Kinko JCT
        POINT_18_TYPE = SP
        POINT_23 = Position 1
        POINT_23_POS = -4251.7,32.9,-10032.5
        POINT_23_HEADING = 208
        POINT_23_GROUP = Shinjuku Station
        POINT_23_TYPE = ST
        POINT_28 = Position 1
        POINT_28_POS = -135.8,6.6,1475.1
        POINT_28_HEADING = 128
        POINT_28_GROUP = Heiwajima PA - South
        POINTS_28_TYPE = PA
        POINT_29 = Position 2
        POINT_29_POS = -141.2,6.6,1463.3
        POINT_29_HEADING = 132
        POINT_29_GROUP = Heiwajima PA - South
        POINT_29_TYPE = PA
        POINT_31 = Position 2
        POINT_31_POS = 2179.8,-1.7,-7541.2
        POINT_31_HEADING = 291
        POINT_31_GROUP = C1 Inner - Ginza
        POINT_31_TYPE = SP
        POINT_60 = Service Station 3
        POINT_60_POS = 1606.8,12.7,-7968.5
        POINT_60_HEADING = -96
        POINT_60_GROUP = Yaesu
        POINT_60_TYPE = SP

        [SCRIPT_10-acg_driving.lua]
        POINT_99 = not a destination
        POINT_99_POS = 1,2,3
        """;

    [Test]
    public void Landmarks_AreTheGroupsOfTheSrpList()
    {
        var landmarks = NaviLandmarks.Parse(SrpExcerpt);

        Assert.That(landmarks.Select(l => l.Group), Is.EqualTo(new[] { "Shibaura PA", "Mirai - Kinko JCT", "Shinjuku Station", "Heiwajima PA - South", "C1 Inner - Ginza", "Yaesu" }));
        Assert.Multiple(() =>
        {
            Assert.That(landmarks[0].Type, Is.EqualTo("PA"));
            Assert.That(landmarks[0].Points.Select(p => p.Name), Is.EqualTo(new[] { "Position 1", "Position 2", "Position 3" }));
            Assert.That(landmarks[0].Points[0].Position, Is.EqualTo(new Vector3(1098.8f, 25.3f, -4642.1f)));
            Assert.That(landmarks[0].Points[1].HeadingDegrees, Is.EqualTo(245));
            // POOINT_17_TYPE and POINTS_28_TYPE of the published list: the type of the other point of the group
            Assert.That(landmarks[1].Type, Is.EqualTo("SP"));
            Assert.That(landmarks[1].Points, Has.Count.EqualTo(2));
            Assert.That(landmarks[2].Type, Is.EqualTo("ST"));
            Assert.That(landmarks[3].Type, Is.EqualTo("PA"));
            // A group whose only point is called "Position 2"
            Assert.That(landmarks[4].Points.Single().Name, Is.EqualTo("Position 2"));
            Assert.That(landmarks[5].Points.Single().HeadingDegrees, Is.EqualTo(264), "-96 degrees");
        });
    }

    [Test]
    public void Landmarks_ParserIsForgiving()
    {
        var landmarks = NaviLandmarks.Parse("""
            ; a comment
            [teleport_destinations]
            point_0 = "Gate"
            point_0_pos = 10, 2.5, -30
            POINT_1 = No position
            POINT_1_GROUP = Lost
            POINT_2_POS = 1,2,3
            POINT_2_HEADING = 725
            POINT_3 = Bad
            POINT_3_POS = 1,2
            POINT_4 = Typed later
            POINT_4_POS = 5,5,5
            POINT_4_GROUP = Yard
            POINT_5 = Typed
            POINT_5_POS = 6,5,5
            POINT_5_GROUP = yard
            POINT_5_TYPE = pa
            SOMETHING_ELSE = 1
            """);

        Assert.That(landmarks.Select(l => l.Group), Is.EqualTo(new[] { "Gate", "Point 2", "Yard" }));
        Assert.Multiple(() =>
        {
            // A point without a group is a landmark of its own; without a type it is a plain spawn point
            Assert.That(landmarks[0].Type, Is.EqualTo("SP"));
            Assert.That(landmarks[0].Points.Single().Position, Is.EqualTo(new Vector3(10, 2.5f, -30)));
            Assert.That(landmarks[1].Points.Single().HeadingDegrees, Is.EqualTo(5));
            Assert.That(landmarks[2].Points, Has.Count.EqualTo(2), "groups are the same whatever the case");
            Assert.That(landmarks[2].Type, Is.EqualTo("PA"));
        });
        Assert.That(NaviLandmarks.Parse(null), Is.Empty);
        Assert.That(NaviLandmarks.Parse("[TELEPORT_DESTINATIONS]"), Is.Empty);
    }

    [Test]
    public void Landmarks_GetTheirJapaneseNamesFromTheAnnotation()
    {
        var own = NaviLandmarks.Parse("[TELEPORT_DESTINATIONS]\nPOINT_0 = Slot\nPOINT_0_POS = 1,2,3\nPOINT_0_GROUP = Shibaura PA\nPOINT_0_TYPE = PA");
        var merged = NaviLandmarks.Merge(NaviAnnotationFile.Parse(Names), own, NaviLandmarks.Parse(SrpExcerpt));

        Assert.That(merged, Has.Count.EqualTo(6));
        Assert.Multiple(() =>
        {
            // The navi's own list comes first: its Shibaura PA (one place), not the one of the CSP options (three)
            Assert.That(merged[0].Points, Has.Count.EqualTo(1));
            Assert.That(merged[0].En, Is.EqualTo("Shibaura PA"));
            Assert.That(merged[0].Ja, Is.EqualTo("芝浦PA"));
            Assert.That(merged[0].Kana, Is.EqualTo("しばうらパーキングエリア"));
            Assert.That(merged[0].Clip, Is.EqualTo("lm.shibaura_pa"));
            Assert.That(merged[1].Ja, Is.Null, "no entry for it: the English group name only");
            Assert.That(merged[1].En, Is.EqualTo("Mirai - Kinko JCT"));
        });
    }

    private static readonly NaviTeleportState Standing = new(ToLandmark: true, SlotFree: true, StandingMilliseconds: 3000, StopInProgress: false,
        SinceContactMilliseconds: null, PoliceSlot: false, SinceTeleportMilliseconds: null);

    private static (NaviTeleportResult, int) Teleport(NaviTeleportState state, NaviTeleportMode mode = NaviTeleportMode.Landmarks, bool official = true, bool rules = true) =>
        NaviTeleportRules.Check(new NaviParams { Teleport = mode, TeleportRules = rules }, official, state);

    [Test]
    public void TeleportRule_OnAnOfficialServer()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Teleport(Standing), Is.EqualTo((NaviTeleportResult.Ok, 0)));
            Assert.That(Teleport(Standing, NaviTeleportMode.Off), Is.EqualTo((NaviTeleportResult.Off, 0)));

            // Standing (under 5 km/h) for 3 s
            Assert.That(Teleport(Standing with { StandingMilliseconds = 0 }), Is.EqualTo((NaviTeleportResult.Moving, 3)));
            Assert.That(Teleport(Standing with { StandingMilliseconds = 2100 }), Is.EqualTo((NaviTeleportResult.Moving, 1)));
            Assert.That(Teleport(Standing with { StandingMilliseconds = 2999 }), Is.EqualTo((NaviTeleportResult.Moving, 1)));

            // No police stop going on, and not a police car
            Assert.That(Teleport(Standing with { StopInProgress = true }), Is.EqualTo((NaviTeleportResult.Police, 0)));
            Assert.That(Teleport(Standing with { PoliceSlot = true }), Is.EqualTo((NaviTeleportResult.PoliceSlot, 0)));

            // 60 s after a contact
            Assert.That(Teleport(Standing with { SinceContactMilliseconds = 0 }), Is.EqualTo((NaviTeleportResult.Contact, 60)));
            Assert.That(Teleport(Standing with { SinceContactMilliseconds = 59_001 }), Is.EqualTo((NaviTeleportResult.Contact, 1)));
            Assert.That(Teleport(Standing with { SinceContactMilliseconds = 60_000 }), Is.EqualTo((NaviTeleportResult.Ok, 0)));

            // 5 minutes after the last teleport
            Assert.That(Teleport(Standing with { SinceTeleportMilliseconds = 100_000 }), Is.EqualTo((NaviTeleportResult.Cooldown, 200)));
            Assert.That(Teleport(Standing with { SinceTeleportMilliseconds = 300_000 }), Is.EqualTo((NaviTeleportResult.Ok, 0)));

            // Landmarks only, whatever the settings say, and only to a free place
            Assert.That(Teleport(Standing with { ToLandmark = false }), Is.EqualTo((NaviTeleportResult.NotLandmark, 0)));
            Assert.That(Teleport(Standing with { ToLandmark = false }, NaviTeleportMode.Free), Is.EqualTo((NaviTeleportResult.NotLandmark, 0)));
            Assert.That(Teleport(Standing with { SlotFree = false }), Is.EqualTo((NaviTeleportResult.Occupied, 0)));
            Assert.That(Teleport(Standing with { SinceContactMilliseconds = 0 }, rules: false), Is.EqualTo((NaviTeleportResult.Contact, 60)), "the rules can't be switched off there");

            // Several reasons: what can't change by waiting first, then the stop, then the waits
            var everything = Standing with { PoliceSlot = true, StopInProgress = true, StandingMilliseconds = 0, SinceContactMilliseconds = 0, SinceTeleportMilliseconds = 0, SlotFree = false };
            Assert.That(Teleport(everything).Item1, Is.EqualTo(NaviTeleportResult.PoliceSlot));
            Assert.That(Teleport(everything with { PoliceSlot = false }).Item1, Is.EqualTo(NaviTeleportResult.Police));
            Assert.That(Teleport(everything with { PoliceSlot = false, StopInProgress = false }).Item1, Is.EqualTo(NaviTeleportResult.Moving));
            Assert.That(Teleport(everything with { PoliceSlot = false, StopInProgress = false, StandingMilliseconds = 5000 }).Item1, Is.EqualTo(NaviTeleportResult.Contact));
            Assert.That(Teleport(everything with { PoliceSlot = false, StopInProgress = false, StandingMilliseconds = 5000, SinceContactMilliseconds = null }).Item1, Is.EqualTo(NaviTeleportResult.Cooldown));
        });
    }

    [Test]
    public void TeleportRule_OnACommunityServerIsTheOwnersChoice()
    {
        var driving = Standing with { StandingMilliseconds = 0, SinceContactMilliseconds = 0, SinceTeleportMilliseconds = 0 };
        Assert.Multiple(() =>
        {
            Assert.That(Teleport(driving, official: false).Item1, Is.EqualTo(NaviTeleportResult.Moving), "the rules are on unless switched off");
            Assert.That(Teleport(driving, official: false, rules: false), Is.EqualTo((NaviTeleportResult.Ok, 0)));
            Assert.That(Teleport(driving with { SlotFree = false }, official: false, rules: false).Item1, Is.EqualTo(NaviTeleportResult.Occupied));
            Assert.That(Teleport(Standing with { ToLandmark = false }, NaviTeleportMode.Landmarks, official: false).Item1, Is.EqualTo(NaviTeleportResult.NotLandmark));
            Assert.That(Teleport(Standing with { ToLandmark = false, SlotFree = false }, NaviTeleportMode.Free, official: false), Is.EqualTo((NaviTeleportResult.Ok, 0)), "a free point has no slots");
            Assert.That(Teleport(driving, NaviTeleportMode.Off, official: false, rules: false).Item1, Is.EqualTo(NaviTeleportResult.Off));
        });

        var defaults = new NaviParams();
        Assert.That(defaults.Enabled, Is.False);
        Assert.That(defaults.Teleport, Is.EqualTo(NaviTeleportMode.Off), "nothing teleports unless the owner turns it on");
        Assert.That((defaults.TeleportCooldownSeconds, defaults.TeleportAfterContactSeconds), Is.EqualTo((300, 60)));
    }

    [Test]
    public void Teleport_PicksAFreePlaceOfTheLandmark()
    {
        var points = NaviLandmarks.Parse(SrpExcerpt)[0].Points;
        var onFirst = points[0].Position + new Vector3(0.5f, 0, -0.2f);

        Assert.Multiple(() =>
        {
            Assert.That(NaviTeleportRules.PickSlot(points, []), Is.EqualTo(0));
            Assert.That(NaviTeleportRules.PickSlot(points, [], wanted: 2), Is.EqualTo(2));
            // The places are 7.6 m apart: a car on the first one is within 8 m of the second too
            Assert.That(NaviTeleportRules.PickSlot(points, [onFirst]), Is.EqualTo(2));
            Assert.That(NaviTeleportRules.PickSlot(points, [onFirst], wanted: 0), Is.EqualTo(2));
            Assert.That(NaviTeleportRules.PickSlot(points, [points[1].Position]), Is.EqualTo(-1), "a car in the middle is near all three");
            Assert.That(NaviTeleportRules.PickSlot(points, [points[0].Position + new Vector3(0, 0, 9)]), Is.EqualTo(0));
        });
    }

    [Test]
    public void Settings_AreTheNaviBlockOfExtraCfg()
    {
        string path = Path.Combine(Path.GetTempPath(), $"acg_navi_{Guid.NewGuid():N}.yml");
        try
        {
            // A new extra_cfg.yml has the block, switched off
            new ACExtraConfiguration().ToFile(path);
            string written = File.ReadAllText(path);
            Assert.That(written, Does.Contain("Navi:").And.Contain("Teleport: Off"));
            Assert.That(ACExtraConfiguration.FromFile(path).Navi.Enabled, Is.False);

            // The block as the design writes it
            File.WriteAllText(path, """
                Navi:
                  Enabled: true
                  Teleport: Landmarks
                  TeleportCooldownSeconds: 120
                  TeleportAfterContactSeconds: 30
                  ShowPlayers: true
                  Radio: true
                  RadioStations:
                  - Name: J1 HITS
                    Url: https://example.test/J1HITS
                  VoicePack: nemo-f1-v1
                  VoiceBaseUrl: https://cdn.example.test/voice
                """);
            var navi = ACExtraConfiguration.FromFile(path).Navi;
            Assert.Multiple(() =>
            {
                Assert.That(navi.Enabled, Is.True);
                Assert.That(navi.Teleport, Is.EqualTo(NaviTeleportMode.Landmarks));
                Assert.That((navi.TeleportCooldownSeconds, navi.TeleportAfterContactSeconds), Is.EqualTo((120, 30)));
                Assert.That(navi.TeleportRules, Is.True);
                Assert.That(navi.ShowPlayers, Is.True);
                Assert.That(navi.RadioStations.Single().Url, Is.EqualTo("https://example.test/J1HITS"));
                Assert.That(navi.VoicePack, Is.EqualTo("nemo-f1-v1"));
                Assert.That(navi.LandmarksFile, Is.Empty);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void Validator_ChecksTheNaviBlock()
    {
        static List<string> Errors(NaviParams navi)
        {
            var configuration = (ACServerConfiguration)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
            typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, new ACExtraConfiguration { Navi = navi });
            return new ACServerConfigurationValidator().Validate(configuration).Errors.Where(e => e.PropertyName.Contains("Navi")).Select(e => e.ErrorMessage).ToList();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Errors(new NaviParams()), Is.Empty);
            Assert.That(Errors(new NaviParams { Enabled = true, RadioStations = [new NaviRadioStation { Name = "a", Url = "https://example.test/a" }] }), Is.Empty);
            Assert.That(Errors(new NaviParams { RadioStations = [new NaviRadioStation { Name = "a", Url = "example.test/a" }] }), Has.Count.EqualTo(1), "the players' games open the address");
            Assert.That(Errors(new NaviParams { TeleportCooldownSeconds = -1 }), Has.Count.EqualTo(1));
            Assert.That(Errors(new NaviParams { TeleportAfterContactSeconds = -1 }), Has.Count.EqualTo(1));
            Assert.That(Errors(new NaviParams { Teleport = (NaviTeleportMode)7 }), Has.Count.EqualTo(1));
        });
    }

    // The fixed clips of the voice pack list (phrases.csv of the design): everything but the names of places
    private static readonly HashSet<string> PackClips =
    [
        ..("sys.start sys.caution sys.dest_set sys.searching sys.no_route sys.cancel sys.end rr.off rr.new rr.search ar.soon ar.done ar.left ar.right ar.thanks " +
           "dist.5km dist.3km dist.2km dist.1km dist.700m dist.500m dist.300m dist.200m dist.100m dist.soon dist.ahead dist.then dist.next " +
           "dir.left dir.right dir.left_mid dir.right_mid dir.keep dir.keep_mid dir.center dir.turn_left dir.turn_right dir.uturn " +
           "dir.turn_left_mid dir.turn_right_mid dir.straight dir.straight_mid dir.bear_left dir.bear_right br.cross " +
           "br.fork br.jct br.toward br.mainline br.exit br.entrance br.pa mg.from_left mg.from_right mg.caution mg.join mg.join_left mg.join_right mg.soon " +
           "ln.reduce ln.reduce_left ln.reduce_right ln.keep_left ln.keep_right ln.2left ln.2right tg.ahead tg.soon st.long st.5km st.10km rem.lead eta.lead " +
           "cv.sharp tf.closure tf.jam tf.accident tf.closed " +
           "rem.km.1 rem.km.2 rem.km.3 rem.km.4 rem.km.5 rem.km.6 rem.km.7 rem.km.8 rem.km.9 rem.km.10 rem.km.15 rem.km.20 rem.km.25 rem.km.30 rem.km.40 rem.km.50 " +
           "eta.min.1 eta.min.2 eta.min.3 eta.min.5 eta.min.10 eta.min.15 eta.min.20 eta.min.30 eta.min.40 eta.min.50 eta.min.60").Split(' ')
    ];

    // The clips of the first pack (P1 in the list): what a fallback may use
    private static readonly HashSet<string> FirstPackClips =
    [
        "dir.left", "dir.right", "dir.left_mid", "dir.right_mid", "dir.keep", "br.fork", "br.jct", "br.exit", "br.pa", "mg.from_left", "mg.from_right", "mg.join", "ar.soon", "ar.done"
    ];

    [Test]
    public void Clips_AreOfTheVoicePackList()
    {
        Assert.That(NaviClips.Fixed(), Is.SubsetOf(PackClips));

        // Every sentence the generic guidance can make
        foreach (var kind in Enum.GetValues<ManoeuvreKind>())
        foreach (var side in Enum.GetValues<ManoeuvreSide>())
        {
            var m = new NaviManoeuvre { Kind = kind, Side = side };
            NaviClips.Fill(m);
            Assert.That(m.Clips.Concat(m.Short).Distinct(), Is.SubsetOf(PackClips), $"{kind} {side}");
            Assert.That(m.Fallback, Is.SubsetOf(FirstPackClips), $"{kind} {side}: the fallback needs the first pack only");
        }
    }

    [Test]
    public void RateLimiter_LetsThreeThroughThenOneEveryTwoSeconds()
    {
        var limiter = new NaviRateLimiter(burst: 3, refillMilliseconds: 2000);
        long wait;

        Assert.Multiple(() =>
        {
            Assert.That(limiter.TryAcquire(5, 1000, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 1001, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 1002, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 1003, out wait), Is.False);
            Assert.That(wait, Is.InRange(1990, 2000));
            Assert.That(limiter.TryAcquire(6, 1003, out wait), Is.True, "another player");
            Assert.That(limiter.TryAcquire(5, 2900, out wait), Is.False);
            Assert.That(wait, Is.InRange(95, 105));
            Assert.That(limiter.TryAcquire(5, 3010, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 3020, out wait), Is.False);
            // A minute later: three again, not thirty
            Assert.That(limiter.TryAcquire(5, 63_000, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 63_000, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 63_000, out wait), Is.True);
            Assert.That(limiter.TryAcquire(5, 63_000, out wait), Is.False);
            limiter.Forget(5);
            Assert.That(limiter.TryAcquire(5, 63_000, out wait), Is.True, "the slot's next player starts afresh");
        });
    }
}
