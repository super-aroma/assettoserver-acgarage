using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Server.Configuration;
using Luaon.Json;
using Newtonsoft.Json;

namespace AssettoServer.Server.Navi;

/// <summary>What /acg/navi/route answers</summary>
public sealed class NaviRouteAnswer
{
    public const string NoRoute = "no_route";
    public const string NoGraph = "no_graph";
    public const string NoRoadAtStart = "no_road_at_start";
    public const string NoRoadAtDestination = "no_road_at_destination";

    public string? Error { get; init; }
    public NaviRoute? Route { get; init; }
    public Vector3 From { get; init; }
    public Vector3 To { get; init; }
    /// <summary>Index of the landmark the route goes to, -1 for a pin</summary>
    public int Landmark { get; init; } = -1;
    public NaviLandmark? LandmarkInfo { get; init; }
}

/// <summary>
/// ACGarage (Navi): the answers of /acg/navi as JSON, and the same as a Lua table for stringify.parse of the script
/// (CSP's JSON parser is written in Lua and slow on a few hundred kilobytes). Ids of nodes, edges and landmarks are
/// 0-based positions in their lists.
/// </summary>
public static class NaviJson
{
    /// <summary>Lines of the graph are whole numbers of this many metres: the first vertex as it is, the others as steps from the one before</summary>
    public const float GraphScale = 0.5f;
    public const float RouteScale = 0.1f;
    /// <summary>The graph in parts: no part is longer than this, so the script can read one part per frame</summary>
    public const int PartBytes = 60_000;

    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] NodeKinds = ["pass", "lanes", "diverge", "merge", "cross", "end", "start"];

    public static string KindName(ManoeuvreKind kind) => kind switch
    {
        ManoeuvreKind.Fork => "fork",
        ManoeuvreKind.Exit => "exit",
        ManoeuvreKind.Pa => "pa",
        ManoeuvreKind.Enter => "enter",
        ManoeuvreKind.Route => "route",
        ManoeuvreKind.Join => "join",
        ManoeuvreKind.MergeCaution => "merge-caution",
        ManoeuvreKind.LaneDrop => "lane-drop",
        ManoeuvreKind.Toll => "toll",
        ManoeuvreKind.Turn => "turn",
        _ => "arrive"
    };

    public static string SideName(ManoeuvreSide side) => side switch
    {
        ManoeuvreSide.Left => "left",
        ManoeuvreSide.Right => "right",
        ManoeuvreSide.Center => "center",
        ManoeuvreSide.Keep => "keep",
        ManoeuvreSide.Ahead => "ahead",
        ManoeuvreSide.Straight => "straight",
        ManoeuvreSide.BearLeft => "bear-left",
        ManoeuvreSide.BearRight => "bear-right",
        ManoeuvreSide.UTurn => "uturn",
        _ => ""
    };

    public static string TeleportName(NaviTeleportMode mode) => mode switch
    {
        NaviTeleportMode.Landmarks => "landmarks",
        NaviTeleportMode.Free => "free",
        _ => "off"
    };

    private static double Round(float value, int digits = 1) => Math.Round(value, digits);

    private static void WritePosition(Utf8JsonWriter w, string name, Vector3 p)
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(Round(p.X));
        w.WriteNumberValue(Round(p.Y));
        w.WriteNumberValue(Round(p.Z));
        w.WriteEndArray();
    }

    /// <summary>x, y, z of the first vertex, then the steps to each next one, all in units of <paramref name="scale"/> metres</summary>
    private static void WriteLine(Utf8JsonWriter w, ReadOnlySpan<Vector3> line, float scale)
    {
        w.WriteStartArray();
        int px = 0, py = 0, pz = 0;
        for (int i = 0; i < line.Length; i++)
        {
            int x = (int)MathF.Round(line[i].X / scale), y = (int)MathF.Round(line[i].Y / scale), z = (int)MathF.Round(line[i].Z / scale);
            w.WriteNumberValue(x - px);
            w.WriteNumberValue(y - py);
            w.WriteNumberValue(z - pz);
            (px, py, pz) = (x, y, z);
        }

        w.WriteEndArray();
    }

    private static void WriteStrings(Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        w.WriteStartArray(name);
        foreach (string value in values) w.WriteStringValue(value);
        w.WriteEndArray();
    }

    private static void WriteName(Utf8JsonWriter w, NaviName name)
    {
        w.WriteStartObject();
        w.WriteString("id", name.Id);
        if (name.Ja != null) w.WriteString("ja", name.Ja);
        if (name.Kana != null) w.WriteString("kana", name.Kana);
        if (name.En != null) w.WriteString("en", name.En);
        w.WriteEndObject();
    }

    /// <summary>The graph answer: the head (everything but the edges) and one piece of JSON per edge</summary>
    public sealed record GraphPieces(string Hash, byte[] Head, byte[][] Edges);

    public static GraphPieces Graph(RoadGraph g, string track, NaviAnnotations? notes, RoadClasses? classes = null)
    {
        classes ??= RoadClasses.Of(g, notes);
        var edges = new byte[g.EdgeCount][];
        var buffer = new ArrayBufferWriter<byte>();
        var levels = new StringBuilder();
        for (int e = 0; e < g.EdgeCount; e++)
        {
            buffer.Clear();
            using (var w = new Utf8JsonWriter(buffer, Options))
            {
                w.WriteStartArray();
                w.WriteNumberValue(g.EdgeFrom[e]);
                w.WriteNumberValue(g.EdgeTo[e]);
                w.WriteNumberValue(g.EdgeLanes[e]);
                w.WriteNumberValue((int)(g.EdgeFlags[e] | (classes.Surface[e] ? RoadEdgeFlags.Surface : 0)));
                w.WriteNumberValue((int)MathF.Round(g.EdgeLength[e]));
                WriteLine(w, g.EdgeLine[e], GraphScale);
                levels.Clear();
                foreach (byte level in g.EdgeLineLevel[e]) levels.Append((char)('0' + level));
                w.WriteStringValue(levels.ToString());
                w.WriteEndArray();
            }

            edges[e] = buffer.WrittenSpan.ToArray();
        }

        byte[] Head(string hash)
        {
            buffer.Clear();
            using (var w = new Utf8JsonWriter(buffer, Options))
            {
                w.WriteStartObject();
                w.WriteNumber("version", RoadGraph.Version);
                w.WriteString("hash", hash);
                w.WriteString("track", track);
                w.WriteNumber("scale", GraphScale);
                w.WriteStartArray("levels");
                foreach (float tolerance in RoadGraph.LevelTolerances) w.WriteNumberValue(tolerance);
                w.WriteEndArray();
                w.WriteString("nodeFields", "x,y,z,kind");
                w.WriteString("edgeFields", "from,to,lanes,flags,length,line,lineLevels");
                WriteStrings(w, "nodeKinds", NodeKinds);
                w.WriteStartObject("edgeFlags");
                w.WriteNumber("ramp", (int)RoadEdgeFlags.Ramp);
                w.WriteNumber("deadEnd", (int)RoadEdgeFlags.DeadEnd);
                w.WriteNumber("surface", (int)RoadEdgeFlags.Surface);
                w.WriteEndObject();
                w.WriteNumber("laneWidth", Round(g.LaneWidth));
                w.WriteNumber("edgeCount", g.EdgeCount);

                w.WriteStartArray("nodes");
                for (int v = 0; v < g.NodeCount; v++)
                {
                    var p = g.NodePosition[v];
                    w.WriteStartArray();
                    w.WriteNumberValue((int)MathF.Round(p.X / GraphScale));
                    w.WriteNumberValue((int)MathF.Round(p.Y / GraphScale));
                    w.WriteNumberValue((int)MathF.Round(p.Z / GraphScale));
                    w.WriteNumberValue((int)g.NodeKind[v]);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
                WriteLabels(w, g, notes);
                w.WriteEndObject();
            }

            return buffer.WrittenSpan.ToArray();
        }

        // The hash stands for everything in the answer but itself
        var hasher = new XxHash64();
        hasher.Append(Head(""));
        foreach (var edge in edges) hasher.Append(edge);
        string hash = Convert.ToHexString(hasher.GetCurrentHash());
        return new GraphPieces(hash, Head(hash), edges);
    }

    /// <summary>Names for the map: the named places by node and the routes by edge. Empty lists without an annotation</summary>
    private static void WriteLabels(Utf8JsonWriter w, RoadGraph g, NaviAnnotations? notes)
    {
        w.WriteStartObject("labels");
        w.WriteStartArray("nodes");
        if (notes != null)
        {
            foreach (var (node, note) in notes.Junctions)
            {
                w.WriteStartObject();
                w.WriteNumber("node", node);
                w.WriteString("kind", note.Entry.Kind);
                if (notes.Name(note.Entry.Name) is { } name)
                {
                    w.WritePropertyName("name");
                    WriteName(w, name);
                }

                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        w.WriteStartArray("routes");
        if (notes != null)
        {
            for (int r = 0; r < notes.File.Routes.Count; r++)
            {
                var route = notes.File.Routes[r];
                w.WriteStartObject();
                w.WriteString("id", route.Id);
                if (route.Ja != null) w.WriteString("ja", route.Ja);
                if (route.En != null) w.WriteString("en", route.En);
                if (!string.IsNullOrWhiteSpace(route.Line)) w.WriteString("line", route.Line);
                if (!string.IsNullOrWhiteSpace(route.Shield)) w.WriteString("shield", route.Shield);
                w.WriteStartArray("edges");
                for (int e = 0; e < g.EdgeCount; e++)
                {
                    if (notes.EdgeRoute[e] == r) w.WriteNumberValue(e);
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>The whole graph as one document: the head with "edges" added</summary>
    public static byte[] GraphDocument(GraphPieces pieces)
    {
        var buffer = new ArrayBufferWriter<byte>();
        // The head is an object: its closing brace makes room for the edges
        buffer.Write(pieces.Head.AsSpan(0, pieces.Head.Length - 1));
        buffer.Write(",\"edges\":["u8);
        for (int e = 0; e < pieces.Edges.Length; e++)
        {
            if (e > 0) buffer.Write(","u8);
            buffer.Write(pieces.Edges[e]);
        }

        buffer.Write("]}"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The graph in lines, each a document of its own of at most <see cref="PartBytes"/>: the head first, then lists
    /// of edges in order (the id of an edge is its position over all lists).
    /// </summary>
    public static List<byte[]> GraphParts(GraphPieces pieces)
    {
        var parts = new List<byte[]> { pieces.Head };
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var edge in pieces.Edges)
        {
            if (buffer.WrittenCount > 0 && buffer.WrittenCount + edge.Length + 2 > PartBytes)
            {
                buffer.Write("]"u8);
                parts.Add(buffer.WrittenSpan.ToArray());
                buffer.Clear();
            }

            buffer.Write(buffer.WrittenCount == 0 ? "["u8 : ","u8);
            buffer.Write(edge);
        }

        if (buffer.WrittenCount > 0)
        {
            buffer.Write("]"u8);
            parts.Add(buffer.WrittenSpan.ToArray());
        }

        return parts;
    }

    public static byte[] JoinLines(IReadOnlyList<byte[]> lines)
    {
        var buffer = new ArrayBufferWriter<byte>();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) buffer.Write("\n"u8);
            buffer.Write(lines[i]);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The stations a server offers when its owner names none: J1 Radio, whose terms invite other players to carry its streams (MP3)</summary>
    public static readonly NaviRadioStation[] DefaultStations =
    [
        new() { Name = "J1 HITS", Url = "https://jenny.torontocast.com:2000/stream/J1HITS" },
        new() { Name = "J1 GOLD", Url = "https://jenny.torontocast.com:2000/stream/J1GOLD" },
        new() { Name = "J1 XTRA", Url = "https://jenny.torontocast.com:2000/stream/J1XTRA" }
    ];

    public static byte[] Info(NaviParams p, string track, bool official, RoadGraph? graph, string? graphHash, int graphBytes, NaviAnnotations? notes, IReadOnlyList<NaviLandmark> landmarks,
        NaviVoice? voice = null, RoadClasses? classes = null, NaviRadioRelay? relay = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, Options))
        {
            // Free teleport is for community servers
            var teleport = official && p.Teleport == NaviTeleportMode.Free ? NaviTeleportMode.Landmarks : p.Teleport;
            w.WriteStartObject();
            w.WriteBoolean("enabled", p.Enabled);
            w.WriteNumber("version", RoadGraph.Version);
            w.WriteString("track", track);
            w.WriteBoolean("official", official);

            w.WriteStartObject("features");
            w.WriteBoolean("map", graph != null);
            w.WriteBoolean("routes", graph != null);
            w.WriteBoolean("names", notes is { HasNames: true });
            w.WriteBoolean("teleport", teleport != NaviTeleportMode.Off);
            w.WriteBoolean("radio", p.Radio);
            // Never on an official server: the map is not a police radar
            w.WriteBoolean("players", p.ShowPlayers && !official);
            w.WriteBoolean("voice", voice?.Pack != null);
            w.WriteEndObject();

            // The CSP builds a feature of the script needs: older ones go without it
            w.WriteStartObject("csp");
            w.WriteNumber("teleport", NaviTeleports.MinCspTeleport);
            w.WriteNumber("ghost", NaviTeleports.MinCspGhost);
            w.WriteEndObject();

            w.WriteStartObject("graph");
            w.WriteBoolean("available", graph != null);
            w.WriteString("hash", graphHash ?? "");
            w.WriteNumber("nodes", graph?.NodeCount ?? 0);
            w.WriteNumber("edges", graph?.EdgeCount ?? 0);
            w.WriteNumber("km", Math.Round((graph?.TotalLengthMeters ?? 0) / 1000, 1));
            w.WriteNumber("bytes", graphBytes);
            // Surface streets the guidance turns at intersections on
            w.WriteNumber("streetEdges", classes?.SurfaceEdges ?? 0);
            w.WriteNumber("intersections", classes?.Intersections ?? 0);
            w.WriteEndObject();

            w.WriteStartObject("teleport");
            w.WriteString("mode", TeleportName(teleport));
            w.WriteBoolean("rules", official || p.TeleportRules);
            w.WriteNumber("standSeconds", NaviTeleportRules.StandMilliseconds / 1000);
            w.WriteNumber("cooldownSeconds", p.TeleportCooldownSeconds);
            w.WriteNumber("afterContactSeconds", p.TeleportAfterContactSeconds);
            w.WriteNumber("ghostSeconds", p.TeleportGhostSeconds);
            w.WriteNumber("directionSign", TeleportCarPacket.DirectionSign);
            w.WriteEndObject();

            // The pack the players hear, where its clips come from ("" = this server: /acg/navi/voice/<pack>/...) and
            // whether this server joins the clips of a sentence (/acg/navi/say/<pack>/<id>,<id>.<format>)
            var pack = voice?.Pack;
            w.WriteStartObject("voice");
            w.WriteString("pack", pack?.Id ?? p.VoicePack);
            w.WriteString("url", p.VoiceBaseUrl.TrimEnd('/'));
            w.WriteBoolean("available", pack != null);
            if (pack != null)
            {
                w.WriteString("name", pack.Name);
                w.WriteString("language", pack.Language);
                w.WriteString("credit", pack.Credit);
                w.WriteNumber("version", pack.Version);
                w.WriteString("format", pack.Format);
                w.WriteString("rev", voice!.Revision(pack));
                w.WriteNumber("clips", voice!.ClipCount(pack));
                // Sentences as one file: from this server only, and only when the pack and its fallback can be joined
                w.WriteBoolean("say", string.IsNullOrEmpty(p.VoiceBaseUrl) && voice.CanJoin(pack));
                w.WriteNumber("maxClips", NaviVoice.MaxSentenceClips);
            }

            w.WriteEndObject();

            // The tone before guidance: the server's own, with or without a voice pack. The voice starts "lead" after it.
            // "start": the tone when the guidance starts ("ピンポーン"), the same way
            w.WriteStartObject("chime");
            w.WriteString("url", NaviChime.Path);
            w.WriteString("rev", NaviChime.Revision);
            w.WriteNumber("ms", NaviChime.Milliseconds);
            w.WriteNumber("lead", NaviChime.LeadMilliseconds);
            w.WriteStartObject("start");
            w.WriteString("url", NaviStartChime.Path);
            w.WriteString("rev", NaviStartChime.Revision);
            w.WriteNumber("ms", NaviStartChime.Milliseconds);
            w.WriteNumber("lead", NaviStartChime.LeadMilliseconds);
            w.WriteEndObject();
            w.WriteEndObject();

            w.WriteStartArray("radio");
            if (p.Radio)
            {
                // The owner's list, or the built-in one
                var stations = p.RadioStations.Exists(s => !string.IsNullOrWhiteSpace(s.Url)) ? p.RadioStations : [..DefaultStations];
                foreach (var station in stations)
                {
                    if (string.IsNullOrWhiteSpace(station.Url)) continue;
                    w.WriteStartObject();
                    w.WriteString("name", string.IsNullOrWhiteSpace(station.Name) ? station.Url : station.Name);
                    w.WriteString("url", station.Url);
                    if (relay?.RelayId(station) is { } id) w.WriteNumber("relay", id);
                    w.WriteEndObject();
                }
            }

            w.WriteEndArray();

            // HLS through this server: /acg/navi/radio/<car id>/<the player's key>/<relay id of a station>.<format> (or
            // url.<format>?u=<address> with mode any); the key is in the path as the media player sends no headers
            var relayMode = relay?.Mode ?? NaviRadioRelayMode.Off;
            w.WriteStartObject("radioRelay");
            w.WriteString("mode", relayMode.ToString().ToLowerInvariant());
            w.WriteStartArray("formats");
            if (relay != null)
                foreach (string format in relay.Formats)
                    w.WriteStringValue(format);
            w.WriteEndArray();
            w.WriteString("format", relay == null || relayMode == NaviRadioRelayMode.Off ? "aac" : NaviRadioRelay.FormatName(relay.DefaultFormat));
            w.WriteEndObject();

            // For the diagnostics page of the window: more addresses to try (other formats than the stations')
            w.WriteStartArray("testStreams");
            foreach (var stream in p.TestStreams)
            {
                if (string.IsNullOrWhiteSpace(stream.Url)) continue;
                w.WriteStartObject();
                w.WriteString("name", string.IsNullOrWhiteSpace(stream.Name) ? stream.Url : stream.Name);
                w.WriteString("url", stream.Url);
                if (relay?.RelayId(stream) is { } id) w.WriteNumber("relay", id);
                w.WriteEndObject();
            }

            w.WriteEndArray();

            w.WriteStartArray("landmarks");
            for (int i = 0; i < landmarks.Count; i++) WriteLandmark(w, i, landmarks[i], true);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteLandmark(Utf8JsonWriter w, int id, NaviLandmark landmark, bool points)
    {
        w.WriteStartObject();
        w.WriteNumber("id", id);
        w.WriteString("group", landmark.Group);
        w.WriteString("type", landmark.Type);
        w.WriteString("en", landmark.En ?? landmark.Group);
        if (landmark.Ja != null) w.WriteString("ja", landmark.Ja);
        if (landmark.Kana != null) w.WriteString("kana", landmark.Kana);
        if (landmark.Clip != null) w.WriteString("clip", landmark.Clip);
        if (points)
        {
            w.WriteStartArray("points");
            foreach (var point in landmark.Points)
            {
                w.WriteStartObject();
                w.WriteString("name", point.Name);
                WritePosition(w, "pos", point.Position);
                w.WriteNumber("heading", Round(point.HeadingDegrees));
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    public static byte[] Route(NaviRouteAnswer answer, bool withLine = true)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, Options))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", answer.Route != null);
            if (answer.Route is not { } route)
            {
                w.WriteString("error", answer.Error ?? NaviRouteAnswer.NoRoute);
                WriteStrings(w, "clips", [NaviClips.NoRoute]);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNumber("length", Round(route.Length));
                w.WriteNumber("time", (int)MathF.Round(route.Seconds));
                WriteEnd(w, "from", answer.From, route.Path.From);
                WriteEnd(w, "to", answer.To, route.Path.To, route.Manoeuvres[^1].Side);
                if (answer.LandmarkInfo != null)
                {
                    w.WritePropertyName("landmark");
                    WriteLandmark(w, answer.Landmark, answer.LandmarkInfo, false);
                }

                w.WriteStartArray("edges");
                foreach (int edge in route.Path.Edges) w.WriteNumberValue(edge);
                w.WriteEndArray();
                w.WriteStartArray("edgeAt");
                foreach (float d in route.EdgeDistance) w.WriteNumberValue(Round(d));
                w.WriteEndArray();

                if (withLine)
                {
                    w.WriteNumber("scale", RouteScale);
                    w.WritePropertyName("line");
                    WriteLine(w, route.Line, RouteScale);
                }

                w.WriteStartArray("manoeuvres");
                foreach (var m in route.Manoeuvres) WriteManoeuvre(w, m);
                w.WriteEndArray();

                // What is said when guidance starts: [landmark] "ルート案内を開始します。…" and "目的地まで、およそ12キロです。"
                w.WriteStartObject("say");
                var start = new List<string>();
                if (!string.IsNullOrEmpty(answer.LandmarkInfo?.Clip)) start.Add(answer.LandmarkInfo.Clip);
                start.Add(NaviClips.Start);
                start.Add(NaviClips.StartCaution);
                WriteStrings(w, "start", start);
                WriteStrings(w, "remaining", NaviClips.Remaining(route.Length));
                WriteStrings(w, "eta", NaviClips.Eta(route.Seconds));
                w.WriteEndObject();
                w.WriteEndObject();
            }
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteEnd(Utf8JsonWriter w, string name, Vector3 asked, RoadSnap snap, ManoeuvreSide? side = null)
    {
        w.WriteStartObject(name);
        WritePosition(w, "pos", asked);
        w.WriteNumber("edge", snap.Edge);
        w.WriteNumber("offset", Round(snap.Offset));
        // How far the asked position is from the lane the route uses
        w.WriteNumber("distance", Round(snap.Distance));
        if (side.HasValue) w.WriteString("side", SideName(side.Value));
        w.WriteEndObject();
    }

    private static void WriteManoeuvre(Utf8JsonWriter w, NaviManoeuvre m)
    {
        w.WriteStartObject();
        w.WriteString("kind", KindName(m.Kind));
        w.WriteString("side", SideName(m.Side));
        w.WriteNumber("at", Round(m.Distance));
        WritePosition(w, "pos", m.Position);
        w.WriteNumber("node", m.Node);
        w.WriteNumber("edge", m.Edge);
        w.WriteNumber("lanes", m.Lanes);
        w.WriteNumber("lanesBefore", m.LanesBefore);
        w.WriteNumber("lanesTaken", m.LanesTaken);
        w.WriteBoolean("announce", m.Announce);
        if (m.Surface) w.WriteBoolean("surface", true);
        w.WriteNumber("angle", (int)MathF.Round(m.Angle));
        w.WriteString("tpl", m.Template);
        WriteStrings(w, "clips", m.Clips);
        WriteStrings(w, "short", m.Short);
        WriteStrings(w, "fallback", m.Fallback);
        if (m.Name != null)
        {
            w.WritePropertyName("name");
            WriteName(w, m.Name);
        }

        if (m.Toward.Count > 0)
        {
            w.WriteStartArray("toward");
            foreach (var name in m.Toward) WriteName(w, name);
            w.WriteEndArray();
        }

        if (m.Route != null)
        {
            w.WriteStartObject("route");
            w.WriteString("id", m.Route.Id);
            if (m.Route.Ja != null) w.WriteString("ja", m.Route.Ja);
            if (m.Route.En != null) w.WriteString("en", m.Route.En);
            w.WriteEndObject();
        }

        w.WriteEndObject();
    }

    /// <summary>A JSON document as the Lua table the script reads with stringify.parse (the writer of the server's other Lua answers)</summary>
    public static byte[] ToLua(ReadOnlySpan<byte> json)
    {
        using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(json))) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal };
        var text = new StringWriter();
        using (var writer = new JsonLuaWriter(text) { Formatting = Formatting.None })
        {
            writer.WriteToken(reader, true);
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    public static byte[] Gzip(ReadOnlySpan<byte> data)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.SmallestSize, true))
        {
            gzip.Write(data);
        }

        return memory.ToArray();
    }
}
