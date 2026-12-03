using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.GeoParams;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>One of the forms the graph is answered in, with its gzip</summary>
public sealed record NaviPayload(byte[] Bytes, byte[] Gzip);

/// <summary>
/// ACGarage (Navi): the server side of the in-game car navigation, for every server of this edition (not only
/// official ones). Builds the road graph of the AI spline once at the start, keeps the graph answer ready in its
/// forms, lays the track's annotation (names) on it if there is one, reads the landmark list and answers route
/// requests. Without AI splines there is no graph: landmarks and settings are still answered.
/// </summary>
public sealed class NaviService : IDisposable
{
    /// <summary>The car's own lane: this near and within this height (double-deck roads), running the car's way</summary>
    public const float StartMeters = 25;
    public const float StartHeightMeters = 4;
    /// <summary>A pin counts for every road this near, so either direction of a road can be the destination</summary>
    public const float PinMeters = 60;
    /// <summary>...but not for a road this much farther from the pin than the nearest one</summary>
    public const float PinSpreadMeters = 25;
    /// <summary>A start or destination farther from every lane than this has no route</summary>
    public const float OffRoadMeters = 1000;
    /// <summary>
    /// A start or a place on a lane the route can't use (the lane a parking area or an exit ends in, a lane that starts
    /// at a junction and that no road reaches): a lane beside it that runs the same way stands in for it, at most this
    /// much farther away. On the Shutoko the road is 10 to 17 m from such lanes; with the lane the car is on, it stays
    /// within the 25 m the in-game script allows off the line
    /// </summary>
    public const float StandInMeters = 20;
    /// <summary>At most this many lanes beside the start are tried (routes are answered live)</summary>
    public const int StandInStarts = 3;

    private readonly NaviRouter? _router;
    private readonly NaviJson.GraphPieces? _pieces;
    private readonly ConcurrentDictionary<(bool Lua, bool Parts), Lazy<NaviPayload>> _graphAnswers = new();
    private readonly Lazy<byte[]> _info;

    public NaviParams Params { get; }
    public bool Enabled => Params.Enabled;
    public string Track { get; }
    /// <summary>An official ACGarage server: teleports follow the rules whatever the settings say</summary>
    public bool Official { get; }
    public RoadGraph? Graph { get; }
    public NaviAnnotations? Annotations { get; }
    /// <summary>Surface streets and intersections of the graph (with the annotation's areas)</summary>
    public RoadClasses? Classes { get; }
    public IReadOnlyList<NaviLandmark> Landmarks { get; }
    public string GraphHash => _pieces?.Hash ?? "";
    /// <summary>The voice packs of this server; null or without a pack: guidance is shown, not spoken</summary>
    public NaviVoice? Voice { get; }
    /// <summary>The owner's setting as it holds here: no free teleport on an official server</summary>
    public NaviTeleportMode TeleportMode => Official && Params.Teleport == NaviTeleportMode.Free ? NaviTeleportMode.Landmarks : Params.Teleport;
    public NaviRateLimiter RouteLimiter { get; } = new(burst: 3, refillMilliseconds: 2000);
    /// <summary>HLS stations through this server (<see cref="NaviParams.RadioRelay"/>)</summary>
    public NaviRadioRelay Radio { get; internal set; }

    public NaviService(ACServerConfiguration configuration, IEnumerable<AiSpline> splines, CSPServerExtraOptions extraOptions, EntryCarManager entryCarManager,
        GeoParamsManager geoParams)
        : this(configuration.Extra.Navi, Path.GetFileName(configuration.Server.Track), configuration.Extra.Driving.IsActive,
            configuration.Extra.Navi.Enabled ? BuildGraph(splines.FirstOrDefault(), configuration.Extra.AiParams.LaneWidthMeters) : null,
            configuration.Extra.Navi.Enabled ? LoadAnnotationFile(configuration) : null,
            configuration.Extra.Navi.Enabled ? LoadLandmarks(configuration, extraOptions) : [],
            configuration.Extra.Navi.Enabled ? LoadVoice(configuration) : null,
            () => OwnAddresses(geoParams))
    {
        if (!Enabled) return;

        entryCarManager.ClientDisconnected += (client, _) =>
        {
            RouteLimiter.Forget(client.SessionId);
            Radio.Forget(client.SessionId);
        };
        if (!configuration.Extra.EnableClientMessages) Log.Information("Navi: the in-game window needs EnableClientMessages; the map and routes are answered over HTTP all the same");
        if (GraphAnswer(false, false) is { } answer)
            Log.Information("Navi: the road map is an answer of {Bytes} bytes ({Gzip} with gzip), {Landmarks} landmarks", answer.Bytes.Length, answer.Gzip.Length, Landmarks.Count);
        else
            Log.Information("Navi: no AI splines (EnableAi), so no road map and no routes; {Landmarks} landmarks", Landmarks.Count);
        if (Voice?.Pack is { } pack)
            Log.Information("Navi: voice pack {Pack} ({Name}), {Clips} clips, {Format}", pack.Id, pack.Name, Voice.ClipCount(pack), pack.Format);
        else
            Log.Information("Navi: no voice pack (navi/voice/<pack>/manifest.json), the guidance is shown but not spoken");
        if (Classes is { Intersections: > 0 } classes)
            Log.Information("Navi: {Intersections} intersections of surface streets ({Crossings} at-grade crossings, {Edges} street edges)", classes.Intersections, classes.Crossings, classes.SurfaceEdges);
        LogRadioRelay();
        if (Annotations != null)
        {
            Log.Information("Navi: names from the annotation file: {Matched} matched, {Unmatched} not matched, {Ambiguous} ambiguous",
                Annotations.Matched, Annotations.Unmatched, Annotations.Ambiguous);
            foreach (string line in Annotations.Report.Where(l => !l.StartsWith("matched", StringComparison.Ordinal))) Log.Warning("Navi annotation {Line}", line);
        }
    }

    /// <summary>For tests and for the constructor above: everything already loaded</summary>
    public NaviService(NaviParams parameters, string track, bool official, RoadGraph? graph, NaviAnnotationFile? names, List<NaviLandmark> landmarks, NaviVoice? voice = null,
        Func<IEnumerable<IPAddress>>? ownAddresses = null)
    {
        Params = parameters;
        Track = track;
        Official = official;
        Graph = graph;
        Voice = voice;
        Landmarks = NaviLandmarks.Merge(names, landmarks);
        Radio = new NaviRadioRelay(parameters, ownAddresses);

        if (graph != null)
        {
            if (names != null) Annotations = Annotate(names, graph);
            var notes = Annotations;
            var classes = Classes = RoadClasses.Of(graph, notes);
            // The route's speed from the annotation, else a street's, else the class of the road (NaviRouter)
            _router = new NaviRouter(graph, e => notes?.RouteOfEdge(e)?.Speed is float kph && kph > 0 ? kph : classes.Surface[e] ? RoadClasses.SurfaceKph : 0);
            _pieces = NaviJson.Graph(graph, track, notes, classes);
        }

        _info = new Lazy<byte[]>(() => NaviJson.Info(Params, Track, Official, Graph, _pieces?.Hash, GraphAnswer(false, false)?.Bytes.Length ?? 0, Annotations, Landmarks, Voice, Classes, Radio));
    }

    /// <summary>The relay never fetches from this machine: its interfaces' addresses and the public address the server found for itself</summary>
    private static IEnumerable<IPAddress> OwnAddresses(GeoParamsManager geoParams)
    {
        foreach (var address in NaviRadioAddressPolicy.InterfaceAddresses()) yield return address;
        if (IPAddress.TryParse(geoParams.GeoParams.Ip, out var own)) yield return own;
    }

    private void LogRadioRelay()
    {
        if (Radio.Mode == NaviRadioRelayMode.Off) return;
        var relayed = Radio.OwnerStations.Where(s => s.Relayed).Select(s => s.Station.Name).ToList();
        foreach (var station in Radio.OwnerStations.Where(s => !s.Relayed && (s.Station.Hls || NaviRadioRelay.LooksLikeHls(s.Station.Url))))
            Log.Warning("Navi radio relay: station '{Name}' is HLS but its host is on the relay's deny list (RadioRelayDenyHosts): the players' games open it themselves", station.Station.Name);
        if (Params.RadioRelayFormat == NaviRadioRelayFormat.Mp3 && !Radio.CanMp3)
            Log.Warning("Navi radio relay: RadioRelayFormat is Mp3, but {Program} can't make MP3 (ffmpeg with libmp3lame): the relay hands on AAC", Radio.Program);
        Log.Information("Navi radio relay: {Mode}, formats {Formats} (the script uses {Default}), {Count} HLS stations of this server{Names}", Radio.Mode,
            string.Join(", ", Radio.Formats), NaviRadioRelay.FormatName(Radio.DefaultFormat), relayed.Count, relayed.Count > 0 ? ": " + string.Join(", ", relayed) : "");
    }

    public void Dispose() => Radio.Dispose();

    private static NaviAnnotations? Annotate(NaviAnnotationFile names, RoadGraph graph)
    {
        try
        {
            return new NaviAnnotations(names, graph);
        }
        catch (Exception ex)
        {
            // Entries of the wrong shape (a path of single numbers, ...): guidance works without names
            Log.Warning(ex, "Navi: the annotation file can't be used, guidance without names");
            return null;
        }
    }

    private static RoadGraph? BuildGraph(AiSpline? spline, float laneWidth)
    {
        if (spline == null) return null;

        try
        {
            var graph = RoadGraphBuilder.Build(spline, laneWidth);
            Log.Information("Navi: road graph of {Points} lane points: {Edges} edges, {Nodes} nodes ({Diverges} diverges, {Merges} merges), {Km:F1} km, {Vertices} line vertices, built in {Ms} ms",
                graph.PointCount, graph.EdgeCount, graph.NodeCount, graph.CountNodes(RoadNodeKind.Diverge) + graph.CountNodes(RoadNodeKind.Cross),
                graph.CountNodes(RoadNodeKind.Merge) + graph.CountNodes(RoadNodeKind.Cross), graph.TotalLengthMeters / 1000, graph.EdgeLine.Sum(l => l.Length), graph.BuildMilliseconds);
            return graph;
        }
        catch (Exception ex)
        {
            // The navi is an extra: lanes it can't make sense of must not keep the server from starting
            Log.Error(ex, "Navi: the road graph could not be built, no road map and no routes");
            return null;
        }
    }

    /// <summary>navi/&lt;track&gt;.yml: the configuration folder's first (the owner's own), then the one shipped next to the server</summary>
    private static NaviAnnotationFile? LoadAnnotationFile(ACServerConfiguration configuration)
    {
        string track = Path.GetFileName(configuration.Server.Track);
        string[] candidates = string.IsNullOrEmpty(configuration.Extra.Navi.AnnotationFile)
            ? [Path.Join(configuration.BaseFolder, "navi", $"{track}.yml"), Path.Join(AppContext.BaseDirectory, "navi", $"{track}.yml")]
            : [Path.Join(configuration.BaseFolder, configuration.Extra.Navi.AnnotationFile)];
        string? path = candidates.FirstOrDefault(File.Exists);
        if (path == null)
        {
            if (!string.IsNullOrEmpty(configuration.Extra.Navi.AnnotationFile)) Log.Warning("Navi: annotation file {Path} not found, guidance without names", candidates[0]);
            return null;
        }

        try
        {
            var file = NaviAnnotationFile.Parse(File.ReadAllText(path));
            if (!string.IsNullOrEmpty(file.Track) && !file.Track.Equals(track, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Navi: annotation file {Path} is for track {Track}, not used", path, file.Track);
                return null;
            }

            Log.Information("Navi: annotation file {Path}, version {Version}", path, file.Version);
            return file;
        }
        catch (Exception ex)
        {
            // A typo in a file of names must not stop the server: guidance works without names
            Log.Warning(ex, "Navi: annotation file {Path} can't be read, guidance without names", path);
            return null;
        }
    }

    /// <summary>navi/voice/&lt;pack&gt;: the configuration folder's first (the owner's own), then the ones shipped next to the server</summary>
    private static NaviVoice LoadVoice(ACServerConfiguration configuration) =>
        new([Path.Join(configuration.BaseFolder, "navi", "voice"), Path.Join(AppContext.BaseDirectory, "navi", "voice")], configuration.Extra.Navi.VoicePack);

    /// <summary>The navi's own list first (it is the owner's choice for the navi), then the CSP extra options</summary>
    private static List<NaviLandmark> LoadLandmarks(ACServerConfiguration configuration, CSPServerExtraOptions extraOptions)
    {
        var own = new List<NaviLandmark>();
        string file = string.IsNullOrEmpty(configuration.Extra.Navi.LandmarksFile) ? "navi_landmarks.ini" : configuration.Extra.Navi.LandmarksFile;
        string path = Path.Join(configuration.BaseFolder, file);
        if (File.Exists(path)) own = NaviLandmarks.Parse(File.ReadAllText(path));
        else if (!string.IsNullOrEmpty(configuration.Extra.Navi.LandmarksFile)) Log.Warning("Navi: landmark file {Path} not found", path);

        var fromOptions = NaviLandmarks.Parse(extraOptions.ExtraOptions + "\n" + configuration.CSPExtraOptions);
        var all = new List<NaviLandmark>(own);
        all.AddRange(fromOptions);
        return all;
    }

    /// <summary>The graph answer, null without a graph. Each form is made on its first request and kept</summary>
    public NaviPayload? GraphAnswer(bool lua, bool parts)
    {
        if (_pieces is not { } pieces) return null;
        return _graphAnswers.GetOrAdd((lua, parts), key => new Lazy<NaviPayload>(() =>
        {
            byte[] bytes;
            if (key.Parts)
            {
                var lines = NaviJson.GraphParts(pieces);
                bytes = NaviJson.JoinLines(key.Lua ? lines.Select(l => NaviJson.ToLua(l)).ToList() : lines);
            }
            else
            {
                bytes = NaviJson.GraphDocument(pieces);
                if (key.Lua) bytes = NaviJson.ToLua(bytes);
            }

            return new NaviPayload(bytes, NaviJson.Gzip(bytes));
        })).Value;
    }

    public byte[] Info() => _info.Value;

    /// <summary>
    /// A route from a position (a car: with its height and, when it moves, its heading) to a pin or to a landmark.
    /// A pin (<paramref name="exact"/> false) takes the road that is quickest to reach among those near it; a
    /// landmark is a place, so only the lane nearest to it.
    /// </summary>
    public NaviRouteAnswer Route(Vector3 from, bool fromHasHeight, Vector3? heading, Vector3 to, bool toHasHeight, bool exact, int landmark = -1)
    {
        var info = landmark >= 0 && landmark < Landmarks.Count ? Landmarks[landmark] : null;
        NaviRouteAnswer Failed(string error) => new() { Error = error, From = from, To = to, Landmark = landmark, LandmarkInfo = info };

        if (Graph is not { } graph || _router == null) return Failed(NaviRouteAnswer.NoGraph);

        float? startHeight = fromHasHeight ? StartHeightMeters : null;
        if (!graph.TrySnap(from, StartMeters, startHeight, heading, out var start)
            && !graph.TrySnap(from, StartMeters, startHeight, null, out start)
            && !(graph.TrySnapAnywhere(from, fromHasHeight, out start) && start.Distance <= OffRoadMeters))
            return Failed(NaviRouteAnswer.NoRoadAtStart);

        float? endHeight = toHasHeight ? StartHeightMeters : null;
        var targets = new List<RoadSnap>();
        if (exact)
        {
            if (graph.TrySnap(to, PinMeters, endHeight, null, out var target)) targets.Add(target);
        }
        else
        {
            var near = graph.SnapAll(to, PinMeters, endHeight);
            targets.AddRange(near.Where(t => t.Distance <= near[0].Distance + PinSpreadMeters));
        }

        if (targets.Count == 0 && graph.TrySnapAnywhere(to, toHasHeight, out var far) && far.Distance <= OffRoadMeters) targets.Add(far);
        if (targets.Count == 0) return Failed(NaviRouteAnswer.NoRoadAtDestination);

        var path = _router.Find(start, targets);
        if (path == null)
        {
            // The place's lane can't be reached, or the start's leads nowhere: the lanes beside them stand in, the
            // nearest first. A pin counts for either direction, a place and a car only for their own
            var places = new List<RoadSnap>(targets);
            places.AddRange(StandIns(graph, to, targets, endHeight, sameWay: exact));
            if (places.Count > targets.Count) path = _router.Find(start, places);
            foreach (var other in StandIns(graph, from, [start], startHeight, sameWay: true).Take(StandInStarts))
            {
                if (path != null) break;
                path = _router.Find(other, places);
            }
        }

        if (path == null) return Failed(NaviRouteAnswer.NoRoute);

        return new NaviRouteAnswer
        {
            Route = NaviGuidance.Build(graph, path, to, Annotations, Classes),
            From = from,
            To = to,
            Landmark = landmark,
            LandmarkInfo = info
        };
    }

    /// <summary>Lanes near a position that may stand in for the ones it was snapped to (<see cref="StandInMeters"/>), nearest first</summary>
    private static IEnumerable<RoadSnap> StandIns(RoadGraph graph, Vector3 position, List<RoadSnap> snapped, float? maxHeight, bool sameWay)
    {
        var nearest = snapped[0];
        var direction = graph.PointDirection(nearest.Point);
        foreach (var lane in graph.SnapAll(position, nearest.Distance + StandInMeters, maxHeight))
        {
            if (snapped.Exists(s => s.Edge == lane.Edge)) continue;
            // Within 60 degrees, as a lane that runs the car's way (RoadGraph.TrySnap)
            if (sameWay && Vector3.Dot(graph.PointDirection(lane.Point), direction) < 0.5f) continue;
            yield return lane;
        }
    }
}

/// <summary>Requests of one client: a few at once, then one every so often</summary>
public sealed class NaviRateLimiter
{
    private readonly int _burst;
    private readonly long _refillMilliseconds;
    private readonly ConcurrentDictionary<int, (double Tokens, long At)> _buckets = new();

    public NaviRateLimiter(int burst, long refillMilliseconds)
    {
        _burst = burst;
        _refillMilliseconds = refillMilliseconds;
    }

    /// <returns>false with the milliseconds to wait when the client has to slow down</returns>
    public bool TryAcquire(int client, long now, out long retryAfterMilliseconds)
    {
        long wait = 0;
        _buckets.AddOrUpdate(client,
            _ => (_burst - 1, now),
            (_, bucket) =>
            {
                wait = 0;
                double tokens = Math.Min(_burst, bucket.Tokens + Math.Max(0, now - bucket.At) / (double)_refillMilliseconds);
                if (tokens >= 1) return (tokens - 1, now);
                wait = (long)Math.Ceiling((1 - tokens) * _refillMilliseconds);
                return (tokens, now);
            });
        retryAfterMilliseconds = wait;
        return wait == 0;
    }

    /// <summary>A client that left: its slot belongs to someone else next</summary>
    public void Forget(int client) => _buckets.TryRemove(client, out _);
}
