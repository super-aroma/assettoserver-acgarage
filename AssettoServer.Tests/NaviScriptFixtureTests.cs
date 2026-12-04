using System.Numerics;
using System.Text;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>
/// A small town for the script (acg_navi.lua): a ring road with a way across it and a road out to the east with a
/// parking area, made by the server's own graph, route and guidance code. The answers a player's script would get
/// (info, graph, routes, the voice manifest) are checked here and, with ACG_NAVI_FIXTURES set to a folder, written
/// there for the script's test harness.
/// </summary>
public class NaviScriptFixtureTests
{
    public const float RingRadius = 1500;

    private static Vector3 Polar(float radius, float degrees, float y = 0) =>
        new(radius * MathF.Cos(degrees * MathF.PI / 180), y, radius * MathF.Sin(degrees * MathF.PI / 180));

    /// <summary>Points on a circle around the origin from one angle to another, every half degree</summary>
    private static IEnumerable<Vector3> Arc(float radiusFrom, float radiusTo, float from, float to)
    {
        int steps = Math.Max(1, (int)MathF.Round(MathF.Abs(to - from) * 2));
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            yield return Polar(radiusFrom + (radiusTo - radiusFrom) * t, from + (to - from) * t);
        }
    }

    /// <summary>
    /// The ring: two lanes clockwise inside, two the other way outside. "cut" leaves the inner road to its right at 46
    /// degrees, crosses the middle and joins it again at 223 degrees. "wan" leaves the outer road to its right before
    /// the east point, runs 3.5 km east, turns around and comes back to join the outer road after the east point.
    /// "pa" leaves "wan" to the right at x = 3000 into a parking area and joins it again at x = 3600.
    /// </summary>
    internal static TestRoad Town()
    {
        const float r = RingRadius;
        var wan = new List<Vector3>();
        // Off the outer road (it runs north here, towards smaller angles), away from it, then a right turn to the east
        wan.AddRange(Arc(r + 15.25f, r + 15.25f, 9.9f, 9f));
        wan.AddRange(Arc(r + 16.5f, r + 40, 8.5f, 4f));
        wan.AddRange([P(1548, 70), P(1572, 46), P(1610, 33), P(1700, 30), P(5000, 30)]);
        // The turnaround at the east end, and back west on the north side
        wan.AddRange([P(5030, 25), P(5050, 0), P(5030, -25), P(5000, -30), P(1700, -30), P(1610, -33), P(1572, -46), P(1550, -75)]);
        // Alongside the outer road, then into it
        wan.AddRange(Arc(r + 34, r + 18.5f, -4.5f, -8f));
        wan.AddRange(Arc(r + 18.5f, r + 18.5f, -8.5f, -12f));
        wan.AddRange(Arc(r + 18f, r + 15.75f, -12.2f, -13f));

        return new TestRoad()
            .Ring("in_right", r, true)
            .Ring("in_left", r + 3.25f, true, startDegrees: 120)
            .Ring("out_left", r + 12, false, startDegrees: 200)
            .Ring("out_right", r + 15.25f, false)
            .Lane("cut", Polar(r, 46), Polar(r - 4, 47.5f), Polar(r - 15, 49), Polar(r - 50, 50.5f), Polar(r - 200, 52), Polar(r - 300, 215), Polar(r - 50, 217),
                Polar(r - 15, 219), Polar(r - 4, 221), Polar(r - 0.5f, 223))
            .Junction("in_right", Polar(r, 45.9f), "cut")
            .ConnectEnd("cut", "in_right")
            .Lane("wan", wan.ToArray())
            .Junction("out_right", Polar(r + 15.25f, 10), "wan")
            .ConnectEnd("wan", "out_right")
            .Lane("pa", P(3002, 30), P(3100, 45), P(3200, 80), P(3400, 80), P(3500, 45), P(3600, 30.5f))
            .Junction("wan", P(3000, 30), "pa")
            .ConnectEnd("pa", "wan");
    }

    public const string Landmarks = """
        [TELEPORT_DESTINATIONS]
        POINT_0 = Position 1
        POINT_0_POS = 3260,0.4,92
        POINT_0_HEADING = 270
        POINT_0_GROUP = Shibaura PA
        POINT_0_TYPE = PA
        POINT_1 = Position 2
        POINT_1_POS = 3300,0.4,92
        POINT_1_HEADING = 270
        POINT_1_GROUP = Shibaura PA
        POINT_1_TYPE = PA
        POINT_2 = Position 3
        POINT_2_POS = 3340,0.4,92
        POINT_2_HEADING = 270
        POINT_2_GROUP = Shibaura PA
        POINT_2_TYPE = PA
        POINT_3 = Position 1
        POINT_3_POS = -1062,0.4,-1062
        POINT_3_HEADING = 45
        POINT_3_GROUP = C1 Inner - Kitanomaru
        POINT_3_TYPE = SP
        POINT_4 = Position 1
        POINT_4_POS = 0,0.4,1516
        POINT_4_HEADING = 90
        POINT_4_GROUP = C1 Outer - Shibakoen
        POINT_4_TYPE = SP
        POINT_5 = Position 1
        POINT_5_POS = -1530,0.4,40
        POINT_5_HEADING = 180
        POINT_5_GROUP = Shinjuku Station
        POINT_5_TYPE = ST
        POINT_6 = Position 1
        POINT_6_POS = 4700,0.4,-30
        POINT_6_HEADING = 270
        POINT_6_GROUP = Bayshore - Haneda Airport
        POINT_6_TYPE = SP
        POINT_7 = Position 1
        POINT_7_POS = 300,0.4,-200
        POINT_7_HEADING = 250
        POINT_7_GROUP = Yaesu
        POINT_7_TYPE = SP
        POINT_8 = Position 1
        POINT_8_POS = 1062,0.4,1062
        POINT_8_HEADING = 300
        POINT_8_GROUP = Tatsumi PA
        POINT_8_TYPE = PA
        POINT_9 = Position 1
        POINT_9_POS = 2200,0.4,30
        POINT_9_HEADING = 90
        POINT_9_GROUP = Bayshore - Oi
        POINT_9_TYPE = SP
        """;

    /// <summary>Names as a track's annotation file gives them: the junction where "wan" leaves the ring, the parking area, two routes</summary>
    public const string Names = """
        track: test_track
        version: 1
        names:
          edobashi: { ja: 江戸橋, kana: えどばし, en: Edobashi }
          haneda: { ja: 羽田空港, kana: はねだくうこう, en: Haneda Airport }
          oi: { ja: 大井, kana: おおい, en: Oi }
          ginza: { ja: 銀座, kana: ぎんざ, en: Ginza }
          ueno: { ja: 上野, kana: うえの, en: Ueno }
          shibaura: { ja: 芝浦, kana: しばうら, en: Shibaura }
        routes:
          - id: wangan
            ja: 湾岸線
            en: Bayshore Route
            clip: rt.wangan
            speed: 80
            path: [[1800, 30], [4000, 30]]
          - id: c1_out
            ja: 都心環状線 外回り
            en: Inner Circular Route (outer loop)
            clip: rt.c1_out
            speed: 50
            path: [[1410, -560], [1070, -1070], [0, -1513]]
        junctions:
          - at: [1493, 262]
            kind: jct
            name: edobashi
            clip: jct.edobashi
            branches:
              - toward: [1700, 30]
                route: wangan
                signs: [haneda, oi]
              - toward: [1500, -200]
                route: c1_out
                signs: [ginza, ueno]
          - at: [3000, 30]
            kind: pa
            name: shibaura
            clip: pa.shibaura
        landmarks:
          "Shibaura PA": { ja: 芝浦PA, kana: しばうらパーキングエリア, clip: lm.shibaura_pa, kind: pa }
          "C1 Inner - Kitanomaru": { ja: C1内回り・北の丸, kana: きたのまる, clip: lm.kitanomaru }
          "C1 Outer - Shibakoen": { ja: C1外回り・芝公園, kana: しばこうえん, clip: lm.shibakoen }
          "Shinjuku Station": { ja: 新宿駅, kana: しんじゅくえき, clip: lm.shinjuku_st }
          "Bayshore - Haneda Airport": { ja: 湾岸線・羽田空港, kana: はねだくうこう, clip: lm.haneda_airport }
          "Yaesu": { ja: 八重洲, kana: やえす, clip: lm.yaesu }
          "Tatsumi PA": { ja: 辰巳PA, kana: たつみパーキングエリア, clip: lm.tatsumi_pa }
          "Bayshore - Oi": { ja: 湾岸線・大井, kana: おおい }
        """;

    /// <summary>The intersection of the streets' fixture (<see cref="NaviRoads.Interchange"/>) by name, with a sign for the way east</summary>
    public const string StreetNames = """
        track: test_streets
        version: 1
        names:
          ekimae: { ja: 駅前, kana: えきまえ, en: Ekimae }
          minato: { ja: 港, kana: みなと, en: Minato }
        junctions:
          - at: [1600, 300]
            kind: cross
            name: ekimae
            clip: cr.ekimae
            branches:
              - toward: [1800, 298.5]
                signs: [minato]
        """;

    /// <summary>The clips of the voice pack of the fixtures: every fixed one, and the names the town's guidance uses but for one (tw.ueno), so a fallback is needed</summary>
    internal static IEnumerable<string> PackClips() => NaviClips.Fixed()
        .Concat(["dist.5km", "dist.3km", "dist.2km", "dist.1km", "dist.700m", "dist.500m", "dist.300m", "dist.200m", "dist.100m", "dist.soon", "dist.ahead", "dist.then",
            "rr.off", "rr.new", "rr.search", "st.long", "sys.cancel", "sys.dest_set", "jct.edobashi", "pa.shibaura", "tw.haneda", "tw.oi", "tw.ginza", "rt.wangan", "rt.c1_out",
            "lm.shibaura_pa", "lm.kitanomaru", "cr.ekimae", "tw.minato"]);

    /// <summary>The streets' fixture: on the expressway heading east, off at the exit, left at the intersection, along the street past the on-ramp</summary>
    internal static readonly Vector3 StreetStart = P(100, 1.5f, 10);
    internal static readonly Vector3 StreetDestination = P(2500, 298.5f);
    /// <summary>And from the street that comes down from the exit (heading south): left at the intersection, up the on-ramp, onto the expressway</summary>
    internal static readonly Vector3 EntranceStart = P(1601.5f, 100);
    internal static readonly Vector3 EntranceDestination = P(4000, 1.5f, 10);

    /// <summary>A voice pack folder with silent clips of a tenth of a second each</summary>
    internal static string WritePack(string root, string id, IEnumerable<string> clips, string format = "mp3", string? fallback = null, string name = "標準（合成音声）")
    {
        string folder = Path.Join(root, id);
        Directory.CreateDirectory(Path.Join(folder, "clips"));
        var manifest = new StringBuilder();
        manifest.Append($$"""{ "id": "{{id}}", "name": "{{name}}", "language": "ja", "credit": "VOICEVOX Nemo", "version": 1, "loudness": -19, "format": "{{format}}", """);
        if (fallback != null) manifest.Append($"\"fallback\": \"{fallback}\", ");
        manifest.Append("\"clips\": {");
        bool first = true;
        foreach (string clip in clips)
        {
            manifest.Append(first ? "" : ",").Append($"\n  \"{clip}\": {{ \"text\": \"{clip}\", \"ms\": {900 + clip.Length * 40} }}");
            first = false;
            File.WriteAllBytes(Path.Join(folder, "clips", $"{clip}.{format}"), format == "wav" ? NaviVoiceTests.Wav(2400) : NaviVoiceTests.Mp3(4));
        }

        manifest.Append("\n} }");
        File.WriteAllText(Path.Join(folder, "manifest.json"), manifest.ToString());
        File.WriteAllText(Path.Join(folder, "CREDITS.txt"), "音声合成: VOICEVOX Nemo\n");
        return folder;
    }

    internal static NaviService Service(NaviVoice? voice = null, NaviParams? p = null, bool official = false, bool names = true) => new(
        p ?? new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Landmarks },
        "test_track", official, Town().Graph(), names ? NaviAnnotationFile.Parse(Names) : null, NaviLandmarks.Parse(Landmarks), voice);

    private static string Kinds(NaviRoute route) =>
        string.Join(" ", route.Manoeuvres.Select(m => $"{NaviJson.KindName(m.Kind)}:{NaviJson.SideName(m.Side)}{(m.Announce ? "" : "(quiet)")}@{m.Distance:F0}"));

    /// <summary>A car on the outer road in the south-east, driving north towards the east point</summary>
    internal static readonly Vector3 Start = Polar(RingRadius + 15.25f, 40, 0.4f);
    internal static readonly Vector3 StartHeading = new(MathF.Sin(40 * MathF.PI / 180), 0, -MathF.Cos(40 * MathF.PI / 180));

    [Test]
    public void Town_IsARingWithAWayAcrossAndARoadOut()
    {
        var graph = Town().Graph();

        Assert.Multiple(() =>
        {
            // The ring both ways, the way across, the road out and back, the parking area
            Assert.That(graph.TotalLengthMeters, Is.EqualTo(2 * 2 * MathF.PI * (RingRadius + 7) + 2700 + 2 * 3500 + 620).Within(700));
            Assert.That(graph.CountNodes(RoadNodeKind.Diverge), Is.EqualTo(3), "cut, wan and pa leave");
            Assert.That(graph.CountNodes(RoadNodeKind.Merge), Is.EqualTo(3), "and join again");
        });
    }

    [Test]
    public void Town_RouteToTheParkingAreaForksOutAndTurnsIn()
    {
        var navi = Service();
        var toPa = navi.Route(Start, true, StartHeading, navi.Landmarks[0].Points[0].Position, true, true, 0);
        Assert.That(toPa.Route, Is.Not.Null, toPa.Error);
        var said = toPa.Route!.Manoeuvres.Where(m => m.Announce).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(said.Select(m => (m.Kind, m.Side)), Is.EqualTo(new[]
            {
                (ManoeuvreKind.Fork, ManoeuvreSide.Right), (ManoeuvreKind.Route, ManoeuvreSide.None), (ManoeuvreKind.Pa, ManoeuvreSide.Right), (ManoeuvreKind.Arrive, ManoeuvreSide.Right)
            }), Kinds(toPa.Route));
            Assert.That(said[0].Clips, Is.EqualTo(new[] { "jct.edobashi", "dir.right_mid", "tw.haneda", "tw.oi", "br.toward" }));
            Assert.That(said[0].Fallback, Is.EqualTo(new[] { "br.jct", "dir.right" }));
            Assert.That(said[2].Clips, Is.EqualTo(new[] { "dir.right_mid", "pa.shibaura" }));
            // About 800 m of the ring, 1.5 km east, into the parking area
            Assert.That(toPa.Route.Length, Is.InRange(2400, 2800));
        });
    }

    /// <summary>
    /// The answers the script gets, for its harness (the Lua mock answers web.get with these files). Written to
    /// ACG_NAVI_FIXTURES, or to a temporary folder that is removed again when the variable is not set.
    /// </summary>
    [Test]
    public void Fixtures_AreWhatTheScriptGets()
    {
        string? wanted = Environment.GetEnvironmentVariable("ACG_NAVI_FIXTURES");
        string folder = string.IsNullOrEmpty(wanted) ? Path.Join(Path.GetTempPath(), $"acg_navi_fixtures_{Guid.NewGuid():N}") : wanted;
        Directory.CreateDirectory(folder);
        string packs = Path.Join(folder, "voice");
        try
        {
            WritePack(packs, "default", PackClips());
            var voice = new NaviVoice([packs], "");
            var navi = Service(voice);
            var plain = Service(voice, names: false);
            var official = Service(voice, new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Landmarks, ShowPlayers = true }, official: true);
            var free = Service(null, new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Free, TeleportRules = false, ShowPlayers = true });

            void Write(string name, byte[] json)
            {
                File.WriteAllBytes(Path.Join(folder, name + ".json"), json);
                File.WriteAllBytes(Path.Join(folder, name + ".lua"), NaviJson.ToLua(json));
            }

            Write("info", navi.Info());
            Write("info_official", official.Info());
            Write("info_free", free.Info());
            File.WriteAllBytes(Path.Join(folder, "graph.lua"), navi.GraphAnswer(true, true)!.Bytes);
            File.WriteAllBytes(Path.Join(folder, "graph.json"), navi.GraphAnswer(false, false)!.Bytes);
            Write("voice_manifest", voice.Manifest(voice.Pack!));

            // To the parking area (a landmark), from the outer road in the south-east
            var toPa = navi.Route(Start, true, StartHeading, navi.Landmarks[0].Points[0].Position, true, true, 0);
            Write("route_pa", NaviJson.Route(toPa));
            Write("route_pa_plain", NaviJson.Route(plain.Route(Start, true, StartHeading, plain.Landmarks[0].Points[0].Position, true, true, 0)));
            // To a pin on the inner road in the north-west
            var pin = Polar(RingRadius, 225);
            var toPin = navi.Route(Start, true, StartHeading, pin, false, false);
            Write("route_pin", NaviJson.Route(toPin));
            // After missing the fork: from the outer road past the east point, to the parking area again
            var missed = Polar(RingRadius + 15.25f, -5, 0.4f);
            var again = navi.Route(missed, true, new Vector3(MathF.Sin(-5 * MathF.PI / 180), 0, -MathF.Cos(-5 * MathF.PI / 180)), navi.Landmarks[0].Points[0].Position, true, true, 0);
            Write("route_again", NaviJson.Route(again));
            Write("route_none", NaviJson.Route(new NaviRouteAnswer { Error = NaviRouteAnswer.NoRoute, From = Start, To = pin }));

            // The streets: an exit down to an intersection, a turn, an entrance; the intersection without a name and with one
            var streets = new NaviService(new NaviParams { Enabled = true }, "test_streets", false, NaviRoads.Interchange().Graph(), null, [], voice);
            var namedStreets = new NaviService(new NaviParams { Enabled = true }, "test_streets", false, NaviRoads.Interchange().Graph(), NaviAnnotationFile.Parse(StreetNames), [], voice);
            var east = new Vector3(1, 0, 0);
            var toStreet = streets.Route(StreetStart, true, east, StreetDestination, true, false);
            var toNamed = namedStreets.Route(StreetStart, true, east, StreetDestination, true, false);
            var onto = streets.Route(EntranceStart, true, new Vector3(0, 0, 1), EntranceDestination, true, false);
            Write("info_street", streets.Info());
            File.WriteAllBytes(Path.Join(folder, "graph_street.lua"), streets.GraphAnswer(true, true)!.Bytes);
            File.WriteAllBytes(Path.Join(folder, "graph_street.json"), streets.GraphAnswer(false, false)!.Bytes);
            Write("route_street", NaviJson.Route(toStreet));
            Write("route_street_named", NaviJson.Route(toNamed));
            Write("route_street_enter", NaviJson.Route(onto));

            File.WriteAllText(Path.Join(folder, "meta.lua"),
                FormattableString.Invariant($"{{start={{{Start.X:F2},{Start.Y:F2},{Start.Z:F2}}},heading={{{StartHeading.X:F4},0,{StartHeading.Z:F4}}},") +
                FormattableString.Invariant($"pin={{{pin.X:F2},0,{pin.Z:F2}}},missed={{{missed.X:F2},{missed.Y:F2},{missed.Z:F2}}},hash=\"{navi.GraphHash}\",rev=\"{voice.Revision(voice.Pack!)}\"}}"));

            Assert.Multiple(() =>
            {
                Assert.That(toPa.Route, Is.Not.Null, toPa.Error);
                Assert.That(toPin.Route, Is.Not.Null, toPin.Error);
                Assert.That(again.Route, Is.Not.Null, again.Error);
                Assert.That(again.Route!.Length, Is.GreaterThan(toPa.Route!.Length), "once around the ring");
                string info = Encoding.UTF8.GetString(NaviJson.ToLua(navi.Info()));
                Assert.That(info, Does.Contain("voice={pack=\"default\"").And.Contain("say=true"));
                Assert.That(info, Does.Contain("radio={{name=\"J1 HITS\""));
                Assert.That(Encoding.UTF8.GetString(NaviJson.ToLua(voice.Manifest(voice.Pack))), Does.Contain("[\"sys.start\"]="), "clip ids as keys of the Lua table");
                string graph = Encoding.UTF8.GetString(navi.GraphAnswer(true, true)!.Bytes);
                Assert.That(graph.Split('\n').Length, Is.GreaterThanOrEqualTo(2));
                Assert.That(graph, Does.StartWith("{version=2,hash=\""));
                Assert.That(info, Does.Contain($"chime={{url=\"{NaviChime.Path}\",rev=\"{NaviChime.Revision}\""));
                Assert.That(info, Does.Contain($"start={{url=\"{NaviStartChime.Path}\",rev=\"{NaviStartChime.Revision}\",ms=1400,lead=1300}}}}"));
                Assert.That(Kinds(toStreet.Route!), Does.Match("^exit:right@[0-9]+ turn:left@[0-9]+ arrive:"), Kinds(toStreet.Route!));
                Assert.That(Kinds(onto.Route!), Does.Match("^turn:left@[0-9]+ enter:left@[0-9]+ join:left@"), Kinds(onto.Route!));
                Assert.That(toStreet.Route!.Manoeuvres.First(m => m.Kind == ManoeuvreKind.Turn).Clips, Is.EqualTo(new[] { "br.cross", "dir.turn_left" }));
                Assert.That(toNamed.Route!.Manoeuvres.First(m => m.Kind == ManoeuvreKind.Turn).Clips, Is.EqualTo(new[] { "cr.ekimae", "dir.turn_left_mid", "tw.minato", "br.toward" }));
            });
        }
        finally
        {
            if (string.IsNullOrEmpty(wanted)) Directory.Delete(folder, true);
        }
    }
}
