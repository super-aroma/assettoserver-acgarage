using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using JetBrains.Annotations;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi): names for a track, navi/&lt;track&gt;.yml. Written by hand: names of real places and a few dozen
/// positions in the track's space, nothing of the track's files. Everything is keyed by position, never by spline
/// or node ids, which change when a track's AI lines are updated.
/// </summary>
[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviAnnotationFile
{
    public string Track { get; set; } = "";
    public int Version { get; set; }
    public NaviFrame Frame { get; set; } = new();
    /// <summary>Name id to what is shown and said</summary>
    public Dictionary<string, NaviNameEntry> Names { get; set; } = new();
    public List<NaviRouteEntry> Routes { get; set; } = [];
    public List<NaviJunctionEntry> Junctions { get; set; } = [];
    public List<NaviMergeEntry> Merges { get; set; } = [];
    public List<NaviTollEntry> Tolls { get; set; } = [];
    /// <summary>Where the roads are streets, or are not, whatever the geometry says</summary>
    public List<NaviAreaEntry> Areas { get; set; } = [];
    /// <summary>GROUP of [TELEPORT_DESTINATIONS] to its names</summary>
    public Dictionary<string, NaviLandmarkEntry> Landmarks { get; set; } = new();

    public static NaviAnnotationFile Parse(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var file = deserializer.Deserialize<NaviAnnotationFile?>(yaml) ?? new NaviAnnotationFile();
        file.FillEmpty();
        return file;
    }

    /// <summary>A key without a value ("merges:" and nothing under it) is read as null: empty lists instead</summary>
    private void FillEmpty()
    {
        Frame ??= new NaviFrame();
        Names = Names?.Where(n => n.Value != null).ToDictionary(n => n.Key, n => n.Value) ?? new Dictionary<string, NaviNameEntry>();
        Landmarks = Landmarks?.Where(l => l.Value != null).ToDictionary(l => l.Key, l => l.Value) ?? new Dictionary<string, NaviLandmarkEntry>();
        Routes = Routes?.Where(r => r != null).ToList() ?? [];
        Junctions = Junctions?.Where(j => j != null).ToList() ?? [];
        Merges = Merges?.Where(m => m != null).ToList() ?? [];
        Tolls = Tolls?.Where(t => t != null).ToList() ?? [];
        Areas = Areas?.Where(a => a != null).ToList() ?? [];
        foreach (var route in Routes)
        {
            route.Id ??= "";
            route.Path = route.Path?.Where(p => p != null).ToList() ?? [];
        }

        foreach (var junction in Junctions)
        {
            junction.At ??= [];
            junction.Kind ??= "jct";
            junction.Branches = junction.Branches?.Where(b => b != null).ToList() ?? [];
            foreach (var branch in junction.Branches)
            {
                branch.Toward ??= [];
                branch.Signs = branch.Signs?.Where(s => s != null).ToList() ?? [];
            }
        }

        foreach (var merge in Merges) merge.At ??= [];
        foreach (var toll in Tolls) toll.At ??= [];
        foreach (var area in Areas)
        {
            area.At ??= [];
            area.Road ??= "surface";
        }
    }
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviFrame
{
    /// <summary>The positions of the file times this are the track's</summary>
    public float Scale { get; set; } = 1;
    public string? Note { get; set; }
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviNameEntry
{
    public string? Ja { get; set; }
    public string? Kana { get; set; }
    public string? En { get; set; }
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviRouteEntry
{
    public string Id { get; set; } = "";
    public string? Ja { get; set; }
    public string? En { get; set; }
    public string? Clip { get; set; }
    /// <summary>The road both directions of a route belong to (the map gives a line one colour)</summary>
    public string? Line { get; set; }
    /// <summary>The route number of the signs (C1, 1, K1, B), drawn on the map; none where the road has no number</summary>
    public string? Shield { get; set; }
    /// <summary>Speed limit (km/h), for the travel time</summary>
    public float? Speed { get; set; }
    /// <summary>A few points on the road, in driving order (x, z)</summary>
    public List<List<float>> Path { get; set; } = [];
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviJunctionEntry
{
    /// <summary>Where the roads part: x, z and optionally the height</summary>
    public List<float> At { get; set; } = [];
    /// <summary>jct, exit, pa, entrance, toll, fork, or cross (an intersection of streets)</summary>
    public string Kind { get; set; } = "jct";
    public string? Name { get; set; }
    public string? Clip { get; set; }
    /// <summary>cross only: every place within this many metres where the roads part is the intersection (one per approach)</summary>
    public float? Radius { get; set; }
    public List<NaviBranchEntry> Branches { get; set; } = [];
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviBranchEntry
{
    /// <summary>A point 100 to 200 m down the branch (x, z)</summary>
    public List<float> Toward { get; set; } = [];
    public string? Route { get; set; }
    /// <summary>The names on the sign, at most three are said</summary>
    public List<string> Signs { get; set; } = [];
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviMergeEntry
{
    public List<float> At { get; set; } = [];
    public string? Note { get; set; }
    /// <summary>false: no caution here, whatever the lanes look like</summary>
    public bool Announce { get; set; } = true;
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviTollEntry
{
    public List<float> At { get; set; } = [];
    public string? Note { get; set; }
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviAreaEntry
{
    /// <summary>The middle: x, z and optionally the height (then only the roads at about that height)</summary>
    public List<float> At { get; set; } = [];
    public float Radius { get; set; } = 150;
    /// <summary>surface (streets: turns at intersections) or expressway</summary>
    public string Road { get; set; } = "surface";
    public string? Note { get; set; }
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class NaviLandmarkEntry
{
    public string? Ja { get; set; }
    public string? Kana { get; set; }
    public string? En { get; set; }
    public string? Clip { get; set; }
    public string? Kind { get; set; }
}

/// <summary>A name as the answers carry it</summary>
public sealed record NaviName(string Id, string? Ja, string? Kana, string? En);

/// <summary>An annotated area laid on the graph: the edges with a point in it and the nodes in it</summary>
public sealed record NaviArea(NaviAreaEntry Entry, bool Surface, int[] Edges, int[] Nodes);

/// <summary>An annotated place where roads part, with the entries of the roads leaving it by edge</summary>
public sealed class NaviJunctionNote
{
    public required NaviJunctionEntry Entry { get; init; }
    public Dictionary<int, NaviBranchEntry> Branches { get; } = new();
}

/// <summary>
/// An annotation file laid on a graph. Every entry goes to the nearest fitting place within
/// <see cref="MatchMeters"/>; an entry with nothing there, or with two places about as near, is left out and listed
/// in the report. Nothing is guessed.
/// </summary>
public sealed class NaviAnnotations
{
    public const float MatchMeters = 80;
    public const float MatchHeightMeters = 6;
    /// <summary>Two candidates closer to each other than this (in their distance to the entry) can't be told apart</summary>
    public const float AmbiguousMeters = 10;
    private const float BranchAheadMeters = 400;
    /// <summary>An intersection's approaches part this far from its middle, unless the entry says</summary>
    public const float CrossRadiusMeters = 40;

    public NaviAnnotationFile File { get; }
    /// <summary>By node</summary>
    public Dictionary<int, NaviJunctionNote> Junctions { get; } = new();
    /// <summary>By node</summary>
    public Dictionary<int, NaviMergeEntry> Merges { get; } = new();
    public List<(int Edge, float Offset, NaviTollEntry Toll)> Tolls { get; } = [];
    public List<NaviArea> Areas { get; } = [];
    /// <summary>Per edge: index into the file's routes, -1 for none</summary>
    public int[] EdgeRoute { get; }
    public List<string> Report { get; } = [];
    public int Matched { get; private set; }
    public int Unmatched { get; private set; }
    public int Ambiguous { get; private set; }

    public bool HasNames => Junctions.Count > 0 || Tolls.Count > 0 || EdgeRoute.Any(r => r >= 0);

    public NaviAnnotations(NaviAnnotationFile file, RoadGraph graph)
    {
        File = file;
        EdgeRoute = new int[graph.EdgeCount];
        Array.Fill(EdgeRoute, -1);

        var outOfNode = new List<int>[graph.NodeCount];
        var inOfNode = new int[graph.NodeCount];
        for (int e = 0; e < graph.EdgeCount; e++)
        {
            (outOfNode[graph.EdgeFrom[e]] ??= []).Add(e);
            inOfNode[graph.EdgeTo[e]]++;
        }

        for (int i = 0; i < file.Junctions.Count; i++)
        {
            var entry = file.Junctions[i];
            string what = $"junction {i} ({entry.Name ?? entry.Kind})";
            if (!TryPosition(entry.At, out var at, out bool hasHeight))
            {
                Miss(what, "has no position");
                continue;
            }

            if (entry.Kind.Equals("cross", StringComparison.OrdinalIgnoreCase))
            {
                MatchCross(graph, entry, at, hasHeight, outOfNode, what);
                continue;
            }

            int node = NearestNode(graph, at, hasHeight, v => outOfNode[v] is { Count: > 1 }, what);
            if (node < 0) continue;
            if (Junctions.ContainsKey(node))
            {
                Miss(what, "is at a place another junction already took");
                continue;
            }

            var note = new NaviJunctionNote { Entry = entry };
            Junctions[node] = note;
            Hit(what, $"node {node}");
            for (int b = 0; b < entry.Branches.Count; b++) MatchBranch(graph, note, outOfNode[node]!, entry.Branches[b], $"{what} branch {b}");
        }

        for (int i = 0; i < file.Merges.Count; i++)
        {
            var entry = file.Merges[i];
            string what = $"merge {i}";
            if (!TryPosition(entry.At, out var at, out bool hasHeight))
            {
                Miss(what, "has no position");
                continue;
            }

            int node = NearestNode(graph, at, hasHeight, v => inOfNode[v] > 1, what);
            if (node < 0) continue;
            Merges[node] = entry;
            Hit(what, $"node {node}");
        }

        for (int i = 0; i < file.Tolls.Count; i++)
        {
            var entry = file.Tolls[i];
            string what = $"toll {i}";
            if (!TryPosition(entry.At, out var at, out bool hasHeight))
            {
                Miss(what, "has no position");
                continue;
            }

            var near = graph.SnapAll(at, MatchMeters, hasHeight ? MatchHeightMeters : null);
            if (near.Count == 0)
            {
                Miss(what, $"has no road within {MatchMeters:F0} m");
                continue;
            }

            // The nearest road only: the other carriageway has a gate (and an entry) of its own
            Tolls.Add((near[0].Edge, near[0].Offset, entry));
            Hit(what, $"edge {near[0].Edge}");
        }

        for (int i = 0; i < file.Areas.Count; i++) MatchArea(graph, file.Areas[i], $"area {i} ({file.Areas[i].Note ?? file.Areas[i].Road})");

        var router = new NaviRouter(graph);
        for (int i = 0; i < file.Routes.Count; i++) MatchRoute(graph, router, i);
    }

    private static bool Near(Vector3 p, Vector3 at, bool hasHeight, float radius) =>
        (p.X - at.X) * (p.X - at.X) + (p.Z - at.Z) * (p.Z - at.Z) <= radius * radius && (!hasHeight || MathF.Abs(p.Y - at.Y) <= MatchHeightMeters);

    /// <summary>An intersection has a place where the roads part for each way into it: all of them within the radius</summary>
    private void MatchCross(RoadGraph graph, NaviJunctionEntry entry, Vector3 at, bool hasHeight, List<int>?[] outOfNode, string what)
    {
        float radius = entry.Radius is > 0 and var r ? r * (File.Frame.Scale > 0 ? File.Frame.Scale : 1) : CrossRadiusMeters;
        int nodes = 0;
        for (int v = 0; v < graph.NodeCount; v++)
        {
            if (outOfNode[v] is not { Count: > 1 } outs || !Near(graph.NodePosition[v], at, hasHeight, radius) || Junctions.ContainsKey(v)) continue;
            var note = new NaviJunctionNote { Entry = entry };
            Junctions[v] = note;
            nodes++;
            // Each approach has its own roads out: a sign goes to the one that leads to it, quietly where none does
            foreach (var branch in entry.Branches)
            {
                if (!TryPosition(branch.Toward, out var toward, out _)) continue;
                int best = -1;
                float bestDistance = MatchMeters;
                foreach (int edge in outs)
                {
                    float distance = DistanceToWayAhead(graph, edge, toward);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = edge;
                    }
                }

                if (best >= 0) note.Branches.TryAdd(best, branch);
            }
        }

        if (nodes > 0) Hit(what, $"{nodes} nodes");
        else Miss(what, $"has no place where roads part within {radius:F0} m");
    }

    private void MatchArea(RoadGraph graph, NaviAreaEntry entry, string what)
    {
        if (!TryPosition(entry.At, out var at, out bool hasHeight))
        {
            Miss(what, "has no position");
            return;
        }

        string road = entry.Road.ToLowerInvariant();
        if (road is not ("surface" or "expressway"))
        {
            Miss(what, $"has road '{entry.Road}' (surface or expressway)");
            return;
        }

        float radius = entry.Radius * (File.Frame.Scale > 0 ? File.Frame.Scale : 1);
        var edges = new List<int>();
        for (int e = 0; e < graph.EdgeCount; e++)
        {
            foreach (var p in graph.EdgeLine[e])
            {
                if (!Near(p, at, hasHeight, radius)) continue;
                edges.Add(e);
                break;
            }
        }

        var nodes = new List<int>();
        for (int v = 0; v < graph.NodeCount; v++)
        {
            if (Near(graph.NodePosition[v], at, hasHeight, radius)) nodes.Add(v);
        }

        if (edges.Count == 0)
        {
            Miss(what, $"has no road within {radius:F0} m");
            return;
        }

        Areas.Add(new NaviArea(entry, road == "surface", edges.ToArray(), nodes.ToArray()));
        Hit(what, $"{edges.Count} edges");
    }

    public NaviName? Name(string? id) =>
        id != null && File.Names.TryGetValue(id, out var name) ? new NaviName(id, name.Ja, name.Kana, name.En) : null;

    public NaviRouteEntry? RouteOf(string? id) => id == null ? null : File.Routes.FirstOrDefault(r => r.Id == id);

    public NaviRouteEntry? RouteOfEdge(int edge) => EdgeRoute[edge] >= 0 ? File.Routes[EdgeRoute[edge]] : null;

    private void Hit(string what, string where)
    {
        Matched++;
        Report.Add($"matched: {what} -> {where}");
    }

    private void Miss(string what, string why)
    {
        Unmatched++;
        Report.Add($"not matched: {what} {why}");
    }

    private bool TryPosition(List<float> at, out Vector3 position, out bool hasHeight)
    {
        float scale = File.Frame.Scale > 0 ? File.Frame.Scale : 1;
        hasHeight = at.Count >= 3;
        position = at.Count >= 2 ? new Vector3(at[0] * scale, hasHeight ? at[2] * scale : 0, at[1] * scale) : default;
        return at.Count >= 2;
    }

    private int NearestNode(RoadGraph graph, Vector3 at, bool hasHeight, Func<int, bool> fits, string what)
    {
        int best = -1;
        float bestDistance = float.MaxValue, secondDistance = float.MaxValue;
        for (int v = 0; v < graph.NodeCount; v++)
        {
            if (!fits(v)) continue;
            var p = graph.NodePosition[v];
            if (hasHeight && MathF.Abs(p.Y - at.Y) > MatchHeightMeters) continue;
            float distance = MathF.Sqrt((p.X - at.X) * (p.X - at.X) + (p.Z - at.Z) * (p.Z - at.Z));
            if (distance > MatchMeters) continue;
            if (distance < bestDistance)
            {
                secondDistance = bestDistance;
                bestDistance = distance;
                best = v;
            }
            else if (distance < secondDistance)
            {
                secondDistance = distance;
            }
        }

        if (best < 0)
        {
            Miss(what, $"has nothing within {MatchMeters:F0} m");
            return -1;
        }

        if (secondDistance - bestDistance < AmbiguousMeters)
        {
            Ambiguous++;
            Report.Add($"ambiguous: {what} has two places about as near ({bestDistance:F0} m and {secondDistance:F0} m)");
            return -1;
        }

        return best;
    }

    private void MatchBranch(RoadGraph graph, NaviJunctionNote note, List<int> outs, NaviBranchEntry branch, string what)
    {
        if (!TryPosition(branch.Toward, out var toward, out _))
        {
            Miss(what, "has no 'toward' point");
            return;
        }

        int best = -1;
        float bestDistance = float.MaxValue, secondDistance = float.MaxValue;
        foreach (int edge in outs)
        {
            float distance = DistanceToWayAhead(graph, edge, toward);
            if (distance < bestDistance)
            {
                secondDistance = bestDistance;
                bestDistance = distance;
                best = edge;
            }
            else if (distance < secondDistance)
            {
                secondDistance = distance;
            }
        }

        if (best < 0 || bestDistance > MatchMeters)
        {
            Miss(what, $"points to no road leaving the junction within {MatchMeters:F0} m");
        }
        else if (secondDistance - bestDistance < AmbiguousMeters)
        {
            Ambiguous++;
            Report.Add($"ambiguous: {what} is about as near to two roads leaving the junction");
        }
        else if (!note.Branches.TryAdd(best, branch))
        {
            Miss(what, "points to a road another branch already took");
        }
        else
        {
            Hit(what, $"edge {best}");
        }
    }

    /// <summary>Distance in x/z from a point to the road that starts with an edge, followed for <see cref="BranchAheadMeters"/></summary>
    private static float DistanceToWayAhead(RoadGraph graph, int edge, Vector3 point)
    {
        float best = float.MaxValue, left = BranchAheadMeters;
        for (int guard = 0; guard < 64 && edge >= 0; guard++)
        {
            var line = graph.EdgeLine[edge];
            var distance = graph.EdgeLineDistance[edge];
            for (int i = 0; i < line.Length - 1 && distance[i] < left; i++)
            {
                var a = line[i];
                var b = line[i + 1];
                float abx = b.X - a.X, abz = b.Z - a.Z, apx = point.X - a.X, apz = point.Z - a.Z;
                float lengthSquared = abx * abx + abz * abz;
                float t = lengthSquared > 1e-9f ? Math.Clamp((apx * abx + apz * abz) / lengthSquared, 0, 1) : 0;
                float ex = apx - abx * t, ez = apz - abz * t;
                best = Math.Min(best, MathF.Sqrt(ex * ex + ez * ez));
            }

            left -= graph.EdgeLength[edge];
            if (left <= 0) break;
            edge = NaviGuidance.MainSuccessor(graph, edge);
        }

        return best;
    }

    private void MatchRoute(RoadGraph graph, NaviRouter router, int index)
    {
        var entry = File.Routes[index];
        string what = $"route {entry.Id}";
        var points = new List<Vector3>();
        foreach (var p in entry.Path)
        {
            if (TryPosition(p, out var position, out _)) points.Add(position);
        }

        if (points.Count == 0)
        {
            Miss(what, "has no path");
            return;
        }

        var snaps = new List<RoadSnap?>();
        for (int i = 0; i < points.Count; i++)
        {
            // The carriageway that runs the way the path does
            Vector3? heading = points.Count == 1 ? null : i + 1 < points.Count ? points[i + 1] - points[i] : points[i] - points[i - 1];
            snaps.Add(graph.TrySnap(points[i], MatchMeters, null, heading, out var snap) ? snap : null);
        }

        int edges = 0;
        for (int i = 0; i < snaps.Count; i++)
        {
            if (snaps[i] is not { } from)
            {
                Report.Add($"not matched: {what} point {i} has no road within {MatchMeters:F0} m running that way");
                continue;
            }

            edges += Label(from.Edge, index);
            if (i + 1 >= snaps.Count || snaps[i + 1] is not { } to) continue;
            var path = router.Find(from, [to]);
            if (path == null)
            {
                Report.Add($"not matched: {what} has no way from point {i} to point {i + 1}");
                continue;
            }

            foreach (int edge in path.Edges) edges += Label(edge, index);
        }

        if (edges > 0) Hit(what, $"{edges} edges");
        else Miss(what, "is on no road");
    }

    private int Label(int edge, int route)
    {
        if (EdgeRoute[edge] >= 0) return 0;
        EdgeRoute[edge] = route;
        return 1;
    }
}
