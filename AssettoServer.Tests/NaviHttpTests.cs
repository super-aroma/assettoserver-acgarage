using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AssettoServer.Network.Http;
using AssettoServer.Network.Http.Authentication;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Server.Navi;
using AssettoServer.Shared.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>/acg/navi: what the script gets over HTTP</summary>
public class NaviHttpTests
{
    private const string Landmarks = """
        [TELEPORT_DESTINATIONS]
        POINT_0 = Position 1
        POINT_0_POS = 2500,0.4,10
        POINT_0_HEADING = 90
        POINT_0_GROUP = Shibaura PA
        POINT_0_TYPE = PA
        POINT_1 = Position 2
        POINT_1_POS = 2500,0.4,18
        POINT_1_HEADING = -90
        POINT_1_GROUP = Shibaura PA
        POINT_1_TYPE = PA
        POINT_2 = Gate
        POINT_2_POS = 1400,0.4,20
        POINT_2_TYPE = SP
        """;

    private static NaviService Service(NaviParams? p = null, bool withGraph = true, bool official = false) => NaviRouteTests.Navi(
        withGraph ? NaviRoads.Exit().Graph() : null!,
        new NaviAnnotationFile { Landmarks = { ["Shibaura PA"] = new NaviLandmarkEntry { Ja = "芝浦PA", Kana = "しばうらパーキングエリア", Clip = "lm.shibaura_pa" } } },
        NaviLandmarks.Parse(Landmarks), p, official);

    /// <summary>A player's car at a position, as the authentication of the server's Lua requests hands it to a controller</summary>
    private static ClaimsPrincipal Player(Vector3 position, Vector3 velocity, byte sessionId = 3)
    {
        var car = (EntryCar)RuntimeHelpers.GetUninitializedObject(typeof(EntryCar));
        typeof(EntryCar).GetProperty(nameof(EntryCar.Status))!.SetValue(car, new CarStatus { Position = position, Velocity = velocity });
        var client = (ACTcpClient)RuntimeHelpers.GetUninitializedObject(typeof(ACTcpClient));
        client.SessionId = sessionId;
        client.EntryCar = car;
        return new ClaimsPrincipal(new ACClientClaimsIdentity([], nameof(ACClientAuthenticationHandler)) { Client = client });
    }

    private static NaviController Controller(NaviService navi, ClaimsPrincipal? user = null, string? acceptEncoding = null, string? accept = null)
    {
        var http = new DefaultHttpContext();
        if (acceptEncoding != null) http.Request.Headers.AcceptEncoding = acceptEncoding;
        if (accept != null) http.Request.Headers.Accept = accept;
        if (user != null) http.User = user;
        return new NaviController(navi) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static byte[] Body(IActionResult result)
    {
        Assert.That(result, Is.InstanceOf<FileContentResult>());
        return ((FileContentResult)result).FileContents;
    }

    private static JsonElement Json(IActionResult result)
    {
        Assert.That(((FileContentResult)result).ContentType, Is.EqualTo("application/json"));
        return JsonDocument.Parse(Body(result)).RootElement.Clone();
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static byte[] Gunzip(byte[] data)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var result = new MemoryStream();
        gzip.CopyTo(result);
        return result.ToArray();
    }

    [Test]
    public void Navi_IsOffByDefault()
    {
        var navi = Service(new NaviParams());
        var controller = Controller(navi, Player(P(100, 0), default));

        Assert.Multiple(() =>
        {
            Assert.That(new ACExtraConfiguration().Navi.Enabled, Is.False);
            Assert.That(controller.GetInfo(), Is.InstanceOf<NotFoundResult>());
            Assert.That(controller.GetGraph(), Is.InstanceOf<NotFoundResult>());
            Assert.That(controller.GetRoute("2000,0"), Is.InstanceOf<NotFoundResult>());
            Assert.That(OnlineLobby.Features(), Does.Contain("navi"), "AC Garage writes the Navi block only for builds that list the feature");
        });
    }

    [Test]
    public void Info_SaysWhatTheServerOffers()
    {
        var p = new NaviParams
        {
            Enabled = true, Teleport = NaviTeleportMode.Landmarks, TeleportCooldownSeconds = 120,
            RadioStations = [new NaviRadioStation { Name = "J1 HITS", Url = "https://example.test/stream" }, new NaviRadioStation { Name = "no address" }]
        };
        var navi = Service(p);
        var info = Json(Controller(navi).GetInfo());

        Assert.Multiple(() =>
        {
            Assert.That(info.GetProperty("enabled").GetBoolean(), Is.True);
            Assert.That(info.GetProperty("version").GetInt32(), Is.EqualTo(RoadGraph.Version));
            Assert.That(info.GetProperty("track").GetString(), Is.EqualTo("test_track"));
            Assert.That(info.GetProperty("official").GetBoolean(), Is.False);

            var features = info.GetProperty("features");
            Assert.That(features.GetProperty("map").GetBoolean(), Is.True);
            Assert.That(features.GetProperty("routes").GetBoolean(), Is.True);
            Assert.That(features.GetProperty("names").GetBoolean(), Is.False, "the annotation has landmark names only");
            Assert.That(features.GetProperty("teleport").GetBoolean(), Is.True, "the owner turned it on; how is under 'teleport'");
            Assert.That(features.GetProperty("radio").GetBoolean(), Is.True);
            Assert.That(features.GetProperty("players").GetBoolean(), Is.False);
            Assert.That(features.GetProperty("voice").GetBoolean(), Is.False);

            var graph = info.GetProperty("graph");
            Assert.That(graph.GetProperty("available").GetBoolean(), Is.True);
            Assert.That(graph.GetProperty("hash").GetString(), Is.EqualTo(navi.GraphHash).And.Length.EqualTo(16));
            Assert.That(graph.GetProperty("edges").GetInt32(), Is.EqualTo(4));
            Assert.That(graph.GetProperty("nodes").GetInt32(), Is.EqualTo(5));
            Assert.That(graph.GetProperty("km").GetDouble(), Is.EqualTo(3.4).Within(0.05));
            Assert.That(graph.GetProperty("bytes").GetInt32(), Is.EqualTo(navi.GraphAnswer(false, false)!.Bytes.Length));

            var teleport = info.GetProperty("teleport");
            Assert.That(teleport.GetProperty("mode").GetString(), Is.EqualTo("landmarks"));
            Assert.That(teleport.GetProperty("rules").GetBoolean(), Is.True);
            Assert.That(teleport.GetProperty("standSeconds").GetInt32(), Is.EqualTo(3));
            Assert.That(teleport.GetProperty("cooldownSeconds").GetInt32(), Is.EqualTo(120));
            Assert.That(teleport.GetProperty("afterContactSeconds").GetInt32(), Is.EqualTo(60));

            Assert.That(info.GetProperty("voice").GetProperty("available").GetBoolean(), Is.False);
            var radio = info.GetProperty("radio").EnumerateArray().ToArray();
            Assert.That(radio, Has.Length.EqualTo(1));
            Assert.That(radio[0].GetProperty("name").GetString(), Is.EqualTo("J1 HITS"));
            Assert.That(radio[0].GetProperty("url").GetString(), Is.EqualTo("https://example.test/stream"));

            // One landmark per group with its places; the English name of the list and the Japanese one of the annotation
            var landmarks = info.GetProperty("landmarks").EnumerateArray().ToArray();
            Assert.That(landmarks, Has.Length.EqualTo(2));
            Assert.That(landmarks[0].GetProperty("id").GetInt32(), Is.EqualTo(0));
            Assert.That(landmarks[0].GetProperty("group").GetString(), Is.EqualTo("Shibaura PA"));
            Assert.That(landmarks[0].GetProperty("type").GetString(), Is.EqualTo("PA"));
            Assert.That(landmarks[0].GetProperty("en").GetString(), Is.EqualTo("Shibaura PA"));
            Assert.That(landmarks[0].GetProperty("ja").GetString(), Is.EqualTo("芝浦PA"));
            Assert.That(landmarks[0].GetProperty("kana").GetString(), Is.EqualTo("しばうらパーキングエリア"));
            Assert.That(landmarks[0].GetProperty("clip").GetString(), Is.EqualTo("lm.shibaura_pa"));
            var points = landmarks[0].GetProperty("points").EnumerateArray().ToArray();
            Assert.That(points, Has.Length.EqualTo(2));
            Assert.That(points[0].GetProperty("name").GetString(), Is.EqualTo("Position 1"));
            Assert.That(points[0].GetProperty("pos").EnumerateArray().Select(v => v.GetDouble()), Is.EqualTo(new[] { 2500, 0.4, 10 }));
            Assert.That(points[1].GetProperty("heading").GetDouble(), Is.EqualTo(270));
            Assert.That(landmarks[1].GetProperty("group").GetString(), Is.EqualTo("Gate"));
            Assert.That(landmarks[1].TryGetProperty("ja", out _), Is.False);
        });

        // The Japanese text is there as it is, not as \u escapes: the Lua side reads bytes
        Assert.That(Encoding.UTF8.GetString(Body(Controller(navi).GetInfo())), Does.Contain("芝浦PA"));
    }

    [Test]
    public void Info_WithoutAiSplinesAndOnAnOfficialServer()
    {
        var community = Json(Controller(Service(new NaviParams { Enabled = true, Radio = false, Teleport = NaviTeleportMode.Free, TeleportRules = false }, withGraph: false)).GetInfo());
        var official = Json(Controller(Service(new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Free, TeleportRules = false }, official: true)).GetInfo());

        Assert.Multiple(() =>
        {
            Assert.That(community.GetProperty("features").GetProperty("map").GetBoolean(), Is.False);
            Assert.That(community.GetProperty("features").GetProperty("radio").GetBoolean(), Is.False);
            Assert.That(community.GetProperty("graph").GetProperty("available").GetBoolean(), Is.False);
            Assert.That(community.GetProperty("graph").GetProperty("hash").GetString(), Is.Empty);
            Assert.That(community.GetProperty("landmarks").GetArrayLength(), Is.EqualTo(2), "landmarks need no road map");
            Assert.That(community.GetProperty("teleport").GetProperty("mode").GetString(), Is.EqualTo("free"));
            Assert.That(community.GetProperty("teleport").GetProperty("rules").GetBoolean(), Is.False);

            Assert.That(official.GetProperty("official").GetBoolean(), Is.True);
            Assert.That(official.GetProperty("teleport").GetProperty("mode").GetString(), Is.EqualTo("landmarks"), "no free teleport on an official server");
            Assert.That(official.GetProperty("teleport").GetProperty("rules").GetBoolean(), Is.True);
        });

        Assert.That(Controller(Service(new NaviParams { Enabled = true }, withGraph: false)).GetGraph(), Is.InstanceOf<NotFoundResult>());
    }

    [Test]
    public void Chime_IsAnsweredWithOrWithoutAVoicePack()
    {
        var navi = Service();
        Assert.That(navi.Voice, Is.Null, "no voice pack");
        var controller = Controller(navi);
        var result = (FileContentResult)controller.GetChime(NaviChime.Revision);
        var info = Json(Controller(navi).GetInfo()).GetProperty("chime");

        Assert.Multiple(() =>
        {
            Assert.That(result.ContentType, Is.EqualTo("audio/wav"));
            Assert.That(result.FileContents, Is.EqualTo(NaviChime.Wav));
            Assert.That(controller.Response.Headers.CacheControl.ToString(), Does.Contain("immutable"), "the address carries its rev");
            Assert.That(info.GetProperty("url").GetString(), Is.EqualTo("/acg/navi/chime.wav"));
            Assert.That(info.GetProperty("rev").GetString(), Is.EqualTo(NaviChime.Revision));
            var stale = Controller(navi);
            stale.GetChime("old");
            Assert.That(stale.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-cache"));
            Assert.That(Controller(Service(new NaviParams())).GetChime(), Is.InstanceOf<NotFoundResult>(), "navi off");
        });
    }

    [Test]
    public void StartChime_IsAnsweredLikeTheChime()
    {
        var navi = Service();
        var controller = Controller(navi);
        var result = (FileContentResult)controller.GetStartChime(NaviStartChime.Revision);
        var info = Json(Controller(navi).GetInfo()).GetProperty("chime").GetProperty("start");

        Assert.Multiple(() =>
        {
            Assert.That(result.ContentType, Is.EqualTo("audio/wav"));
            Assert.That(result.FileContents, Is.EqualTo(NaviStartChime.Wav));
            Assert.That(controller.Response.Headers.CacheControl.ToString(), Does.Contain("immutable"), "the address carries its rev");
            Assert.That(controller.Response.Headers.ETag.ToString(), Is.EqualTo($"\"{NaviStartChime.Revision}\""));
            Assert.That(info.GetProperty("url").GetString(), Is.EqualTo("/acg/navi/start.wav"));
            Assert.That(info.GetProperty("rev").GetString(), Is.EqualTo(NaviStartChime.Revision));
            var stale = Controller(navi);
            stale.GetStartChime(NaviChime.Revision);
            Assert.That(stale.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-cache"), "the chime's rev is not the start's");
            Assert.That(Controller(Service(new NaviParams())).GetStartChime(), Is.InstanceOf<NotFoundResult>(), "navi off");
        });
    }

    [Test]
    public void Graph_IsTheRoadMapInCompactLists()
    {
        var navi = Service();
        var g = navi.Graph!;
        var controller = Controller(navi);
        var graph = Json(controller.GetGraph());

        Assert.Multiple(() =>
        {
            Assert.That(graph.GetProperty("version").GetInt32(), Is.EqualTo(RoadGraph.Version));
            Assert.That(graph.GetProperty("hash").GetString(), Is.EqualTo(navi.GraphHash));
            Assert.That(graph.GetProperty("track").GetString(), Is.EqualTo("test_track"));
            Assert.That(graph.GetProperty("scale").GetDouble(), Is.EqualTo(0.5));
            Assert.That(graph.GetProperty("levels").EnumerateArray().Select(v => v.GetDouble()), Is.EqualTo(new[] { 1, 5, 25.0 }));
            Assert.That(graph.GetProperty("nodeFields").GetString(), Is.EqualTo("x,y,z,kind"));
            Assert.That(graph.GetProperty("edgeFields").GetString(), Is.EqualTo("from,to,lanes,flags,length,line,lineLevels"));
            Assert.That(Strings(graph.GetProperty("nodeKinds")), Is.EqualTo(Enum.GetNames<RoadNodeKind>().Select(n => n.ToLowerInvariant())));
            Assert.That(graph.GetProperty("edgeFlags").GetProperty("ramp").GetInt32(), Is.EqualTo(1));
            Assert.That(graph.GetProperty("edgeFlags").GetProperty("deadEnd").GetInt32(), Is.EqualTo(2));
            Assert.That(graph.GetProperty("edgeCount").GetInt32(), Is.EqualTo(4));
            Assert.That(graph.GetProperty("labels").GetProperty("nodes").GetArrayLength(), Is.EqualTo(0));

            var nodes = graph.GetProperty("nodes").EnumerateArray().ToArray();
            Assert.That(nodes, Has.Length.EqualTo(g.NodeCount));
            for (int v = 0; v < nodes.Length; v++)
            {
                // Half metres
                Assert.That(nodes[v][0].GetInt32() * 0.5f, Is.EqualTo(g.NodePosition[v].X).Within(0.26f));
                Assert.That(nodes[v][2].GetInt32() * 0.5f, Is.EqualTo(g.NodePosition[v].Z).Within(0.26f));
                Assert.That(nodes[v][3].GetInt32(), Is.EqualTo((int)g.NodeKind[v]));
            }

            var edges = graph.GetProperty("edges").EnumerateArray().ToArray();
            Assert.That(edges, Has.Length.EqualTo(g.EdgeCount));
            for (int e = 0; e < edges.Length; e++)
            {
                Assert.That(edges[e][0].GetInt32(), Is.EqualTo(g.EdgeFrom[e]));
                Assert.That(edges[e][1].GetInt32(), Is.EqualTo(g.EdgeTo[e]));
                Assert.That(edges[e][2].GetInt32(), Is.EqualTo(g.EdgeLanes[e]));
                Assert.That(edges[e][3].GetInt32(), Is.EqualTo((int)g.EdgeFlags[e]));
                Assert.That(edges[e][4].GetInt32(), Is.EqualTo(g.EdgeLength[e]).Within(0.51));

                // The line: the first vertex, then steps; one level digit per vertex
                var line = edges[e][5].EnumerateArray().Select(v => v.GetInt32()).ToArray();
                Assert.That(line, Has.Length.EqualTo(g.EdgeLine[e].Length * 3));
                Assert.That(edges[e][6].GetString(), Is.EqualTo(string.Concat(g.EdgeLineLevel[e])));
                float x = 0, y = 0, z = 0;
                for (int i = 0; i < g.EdgeLine[e].Length; i++)
                {
                    x += line[i * 3] * 0.5f;
                    y += line[i * 3 + 1] * 0.5f;
                    z += line[i * 3 + 2] * 0.5f;
                    Assert.That(Vector3.Distance(new Vector3(x, y, z), g.EdgeLine[e][i]), Is.LessThan(0.5f), $"edge {e} vertex {i}: rounding does not add up");
                }
            }
        });
    }

    [Test]
    public void Graph_IsCachedByItsHashAndZippedWhenAsked()
    {
        var navi = Service();
        var plain = Controller(navi);
        byte[] json = Body(plain.GetGraph());
        Assert.Multiple(() =>
        {
            Assert.That(plain.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-cache"));
            Assert.That(plain.Response.Headers.ETag.ToString(), Is.EqualTo($"\"{navi.GraphHash}\""));
            Assert.That(plain.Response.Headers.ContentEncoding.ToString(), Is.Empty);
            Assert.That(plain.Response.Headers.Vary.ToString(), Is.EqualTo("Accept, Accept-Encoding"));
        });

        var hashed = Controller(navi, acceptEncoding: "deflate, gzip");
        byte[] zipped = Body(hashed.GetGraph(v: navi.GraphHash));
        Assert.Multiple(() =>
        {
            Assert.That(hashed.Response.Headers.CacheControl.ToString(), Does.Contain("immutable"), "the address has the hash: it never changes");
            Assert.That(hashed.Response.Headers.ContentEncoding.ToString(), Is.EqualTo("gzip"));
            Assert.That(Gunzip(zipped), Is.EqualTo(json));
            Assert.That(zipped.Length, Is.LessThan(json.Length));
        });

        // The hash stands for the content: another road, another hash; the same road, the same hash
        Assert.That(NaviRouteTests.Navi(NaviRoads.Exit(leadsOn: true).Graph()).GraphHash, Is.Not.EqualTo(navi.GraphHash));
        Assert.That(Service().GraphHash, Is.EqualTo(navi.GraphHash));
    }

    [Test]
    public void Graph_AsALuaTableAndInParts()
    {
        var navi = Service();
        var lua = Controller(navi).GetGraph(format: "lua");
        string table = Encoding.UTF8.GetString(Body(lua));

        Assert.Multiple(() =>
        {
            Assert.That(((FileContentResult)lua).ContentType, Is.EqualTo("text/x-lua"));
            // What stringify.parse of the script reads: tables for lists and objects, no JSON punctuation
            Assert.That(table, Does.StartWith("{version=2,hash=\"" + navi.GraphHash + "\","));
            Assert.That(table, Does.Contain("nodeKinds={\"pass\",\"lanes\","));
            Assert.That(table, Does.Contain("edges={{0,1,2,0,1002,{0,0,3,2004,0,0},\"22\"},"));
            Assert.That(table, Does.Not.Contain("[").And.Not.Contain(":"));
            Assert.That(((FileContentResult)Controller(navi, accept: "text/x-lua").GetGraph()).ContentType, Is.EqualTo("text/x-lua"), "asked for by the Accept header");
        });

        // Parts: a line per document, the head first, then the edges in order
        string[] lines = Encoding.UTF8.GetString(Body(Controller(navi).GetGraph(parts: 1))).Split('\n');
        using var head = JsonDocument.Parse(lines[0]);
        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(2));
            Assert.That(head.RootElement.GetProperty("edgeCount").GetInt32(), Is.EqualTo(4));
            Assert.That(head.RootElement.TryGetProperty("edges", out _), Is.False);
            Assert.That(JsonDocument.Parse(lines[1]).RootElement.GetArrayLength(), Is.EqualTo(4));
            Assert.That(Encoding.UTF8.GetString(Body(Controller(navi).GetGraph(format: "lua", parts: 1))).Split('\n')[1], Does.StartWith("{{0,1,2,0,1002,"));
        });
    }

    [Test]
    public void Route_IsForThePlayerWhoAsksFromWhereTheirCarIs()
    {
        var navi = Service();
        var g = navi.Graph!;
        // On the right lane at x = 100, driving east at 100 km/h
        var controller = Controller(navi, Player(P(100, 3, 0.4f), new Vector3(27.8f, 0, 0)));
        var route = Json(controller.GetRoute("1450,20"));

        Assert.Multiple(() =>
        {
            Assert.That(route.GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(route.GetProperty("length").GetDouble(), Is.EqualTo(1351).Within(3), "1000 m to the gore and 350 m of the ramp");
            Assert.That(route.GetProperty("time").GetInt32(), Is.EqualTo(70).Within(2), "at 80 km/h and on the ramp at 50");
            Assert.That(route.GetProperty("from").GetProperty("pos").EnumerateArray().Select(v => v.GetDouble()), Is.EqualTo(new[] { 100, 0.4, 3 }));
            Assert.That(route.GetProperty("from").GetProperty("edge").GetInt32(), Is.EqualTo(NaviGraphTests.EdgeAt(g, 100, 0)));
            Assert.That(route.GetProperty("from").GetProperty("offset").GetDouble(), Is.EqualTo(100).Within(0.5));
            Assert.That(route.GetProperty("to").GetProperty("edge").GetInt32(), Is.EqualTo(NaviGraphTests.EdgeAt(g, 1400, 20)));
            Assert.That(route.GetProperty("to").GetProperty("side").GetString(), Is.EqualTo("ahead"));
            Assert.That(route.GetProperty("to").GetProperty("distance").GetDouble(), Is.EqualTo(0).Within(0.5));
            Assert.That(route.GetProperty("edges").EnumerateArray().Select(v => v.GetInt32()),
                Is.EqualTo(new[] { NaviGraphTests.EdgeAt(g, 100, 0), NaviGraphTests.EdgeAt(g, 1050, 0), NaviGraphTests.EdgeAt(g, 1400, 20) }));
            Assert.That(route.GetProperty("edgeAt").EnumerateArray().Select(v => v.GetDouble()).ToArray(), Has.Length.EqualTo(3).And.Ordered);
            Assert.That(route.GetProperty("scale").GetDouble(), Is.EqualTo(0.1));

            // The line in steps of 0.1 m: its length is the route's
            var line = route.GetProperty("line").EnumerateArray().Select(v => v.GetInt32()).ToArray();
            double length = 0;
            for (int i = 3; i < line.Length; i += 3) length += Math.Sqrt(line[i] * line[i] + line[i + 1] * line[i + 1] + line[i + 2] * line[i + 2]) * 0.1;
            Assert.That(line.Length % 3, Is.EqualTo(0));
            Assert.That(line[0] * 0.1, Is.EqualTo(100).Within(0.2));
            Assert.That(length, Is.EqualTo(route.GetProperty("length").GetDouble()).Within(1));

            var manoeuvres = route.GetProperty("manoeuvres").EnumerateArray().ToArray();
            Assert.That(manoeuvres.Select(m => m.GetProperty("kind").GetString()), Is.EqualTo(new[] { "exit", "arrive" }));
            var exit = manoeuvres[0];
            Assert.That(exit.GetProperty("side").GetString(), Is.EqualTo("right"));
            Assert.That(exit.GetProperty("at").GetDouble(), Is.EqualTo(1002).Within(5));
            Assert.That(exit.GetProperty("pos").GetArrayLength(), Is.EqualTo(3));
            Assert.That(exit.GetProperty("node").GetInt32(), Is.EqualTo(g.EdgeTo[NaviGraphTests.EdgeAt(g, 1050, 0)]));
            Assert.That(exit.GetProperty("edge").GetInt32(), Is.EqualTo(NaviGraphTests.EdgeAt(g, 1400, 20)));
            Assert.That(exit.GetProperty("lanes").GetInt32(), Is.EqualTo(1));
            Assert.That(exit.GetProperty("lanesBefore").GetInt32(), Is.EqualTo(3));
            Assert.That(exit.GetProperty("lanesTaken").GetInt32(), Is.EqualTo(1));
            Assert.That(exit.GetProperty("announce").GetBoolean(), Is.True);
            Assert.That(exit.GetProperty("tpl").GetString(), Is.EqualTo("call"));
            Assert.That(Strings(exit.GetProperty("clips")), Is.EqualTo(new[] { "dir.right_mid", "br.exit" }));
            Assert.That(Strings(exit.GetProperty("short")), Is.EqualTo(new[] { "dir.right_mid", "br.exit" }));
            Assert.That(Strings(exit.GetProperty("fallback")), Is.EqualTo(new[] { "dir.right_mid", "br.exit" }));
            Assert.That(exit.TryGetProperty("name", out _), Is.False);
            Assert.That(manoeuvres[1].GetProperty("at").GetDouble(), Is.EqualTo(route.GetProperty("length").GetDouble()));
            Assert.That(manoeuvres[1].GetProperty("tpl").GetString(), Is.EqualTo("arrive"));

            Assert.That(Strings(route.GetProperty("say").GetProperty("start")), Is.EqualTo(new[] { "sys.start", "sys.caution" }));
            Assert.That(Strings(route.GetProperty("say").GetProperty("remaining")), Is.EqualTo(new[] { "rem.lead", "rem.km.1" }));
        });

        Assert.That(Json(Controller(navi, Player(P(100, 3), default)).GetRoute("1450,20", line: 0)).TryGetProperty("line", out _), Is.False);
    }

    [Test]
    public void Route_ToALandmarkOrFromAnotherPlace()
    {
        var navi = Service();
        byte session = 0;
        // A request each from another player: the limit per player is not what is looked at here
        ClaimsPrincipal NextPlayer() => Player(P(100, 3, 0.4f), new Vector3(27.8f, 0, 0), session++);

        // The landmark's first place is 7 m right of the road at x = 2500
        var toLandmark = Json(Controller(navi, NextPlayer()).GetRoute(lm: 0));
        Assert.Multiple(() =>
        {
            Assert.That(toLandmark.GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(toLandmark.GetProperty("length").GetDouble(), Is.EqualTo(2400).Within(3));
            Assert.That(toLandmark.GetProperty("to").GetProperty("side").GetString(), Is.EqualTo("right"));
            Assert.That(toLandmark.GetProperty("landmark").GetProperty("id").GetInt32(), Is.EqualTo(0));
            Assert.That(toLandmark.GetProperty("landmark").GetProperty("ja").GetString(), Is.EqualTo("芝浦PA"));
            // 「芝浦パーキングエリアまで、ルート案内を開始します。…」
            Assert.That(Strings(toLandmark.GetProperty("say").GetProperty("start")), Is.EqualTo(new[] { "lm.shibaura_pa", "sys.start", "sys.caution" }));
            Assert.That(Strings(toLandmark.GetProperty("manoeuvres").EnumerateArray().Last().GetProperty("clips")), Is.EqualTo(new[] { "ar.soon", "ar.right" }));
        });

        var fromElsewhere = Json(Controller(navi, NextPlayer()).GetRoute("2500,0", from: "2000,0.4,0", dir: "1,0"));
        Assert.That(fromElsewhere.GetProperty("length").GetDouble(), Is.EqualTo(500).Within(2));

        // Behind the car on a road that does not loop
        var behind = Json(Controller(navi, Player(P(2000, 0), default)).GetRoute("500,0"));
        Assert.Multiple(() =>
        {
            Assert.That(behind.GetProperty("ok").GetBoolean(), Is.False);
            Assert.That(behind.GetProperty("error").GetString(), Is.EqualTo("no_route"));
            Assert.That(Strings(behind.GetProperty("clips")), Is.EqualTo(new[] { "sys.no_route" }));
        });

        string lua = Encoding.UTF8.GetString(Body(Controller(navi, NextPlayer()).GetRoute("2500,0", format: "lua")));
        Assert.That(lua, Does.StartWith("{ok=true,length=2400"));
        Assert.That(lua, Does.Contain("manoeuvres={{kind=\"arrive\",side=\"ahead\","));

        var noMap = Json(Controller(Service(withGraph: false), NextPlayer()).GetRoute("2500,0"));
        Assert.That(noMap.GetProperty("error").GetString(), Is.EqualTo("no_graph"));
    }

    [Test]
    public void Route_RefusesWhatItCannotRead()
    {
        var navi = Service();
        byte session = 0;
        IActionResult Ask(string? to = null, int? lm = null, string? from = null, string? dir = null) =>
            Controller(navi, Player(P(100, 3), default, session++)).GetRoute(to, lm, from, dir);

        Assert.Multiple(() =>
        {
            Assert.That(Ask(), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask("abc"), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask("1,2,3,4"), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask("NaN,3"), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask(lm: 7), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask(lm: -1), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask("2500,0", from: "x"), Is.InstanceOf<BadRequestResult>());
            Assert.That(Ask("2500,0", from: "100,0", dir: "1,2,3"), Is.InstanceOf<BadRequestResult>());
            Assert.That(Controller(navi).GetRoute("2500,0"), Is.InstanceOf<UnauthorizedResult>(), "no player");
        });

        // Only players: the same check as the server's other Lua requests
        var authorize = typeof(NaviController).GetMethod(nameof(NaviController.GetRoute))!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.That(authorize?.AuthenticationSchemes, Is.EqualTo(ACClientAuthenticationSchemeOptions.Scheme));
        Assert.That(typeof(NaviController).GetMethod(nameof(NaviController.GetInfo))!.GetCustomAttribute<AuthorizeAttribute>(), Is.Null, "for anyone");
        Assert.That(typeof(NaviController).GetMethod(nameof(NaviController.GetGraph))!.GetCustomAttribute<AuthorizeAttribute>(), Is.Null);
    }

    [Test]
    public void Route_IsLimitedPerPlayer()
    {
        var navi = Service();
        var first = Player(P(100, 3), default, sessionId: 1);
        var second = Player(P(100, 3), default, sessionId: 2);

        // Three at once, then one every two seconds
        for (int i = 0; i < 3; i++) Assert.That(Controller(navi, first).GetRoute("2500,0"), Is.InstanceOf<FileContentResult>());
        var controller = Controller(navi, first);
        var refused = controller.GetRoute("2500,0");
        Assert.Multiple(() =>
        {
            Assert.That(refused, Is.InstanceOf<StatusCodeResult>());
            Assert.That(((StatusCodeResult)refused).StatusCode, Is.EqualTo(429));
            Assert.That(controller.Response.Headers.RetryAfter.ToString(), Is.EqualTo("2"));
            Assert.That(Controller(navi, second).GetRoute("2500,0"), Is.InstanceOf<FileContentResult>(), "another player is not held up");
        });
    }
}
