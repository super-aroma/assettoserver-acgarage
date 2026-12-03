using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace AssettoServer.Server.Navi;

public enum ManoeuvreKind
{
    /// <summary>The road parts and both ways are roads of the network</summary>
    Fork,
    /// <summary>The route leaves by a road that ends (or the annotation calls an exit)</summary>
    Exit,
    /// <summary>Into a parking area (annotation only)</summary>
    Pa,
    /// <summary>Onto the expressway from a street (annotation only)</summary>
    Enter,
    /// <summary>The name of the route driven from here (annotation only)</summary>
    Route,
    /// <summary>The route's road joins another one</summary>
    Join,
    /// <summary>Another road joins the route's</summary>
    MergeCaution,
    LaneDrop,
    /// <summary>Annotation only</summary>
    Toll,
    Arrive,
    /// <summary>At an intersection of surface streets (<see cref="RoadClasses"/>): left, right, bear, straight on or a U-turn</summary>
    Turn
}

public enum ManoeuvreSide
{
    None,
    Left,
    Right,
    /// <summary>The middle one of three or more</summary>
    Center,
    /// <summary>Stay on the road</summary>
    Keep,
    Ahead,
    /// <summary>Turn only: straight on where the road itself goes elsewhere</summary>
    Straight,
    /// <summary>Turn only: 斜め左 / 斜め右</summary>
    BearLeft,
    BearRight,
    UTurn
}

/// <summary>One thing the guidance panel shows or the voice says, at a distance along the route</summary>
public sealed class NaviManoeuvre
{
    public ManoeuvreKind Kind { get; init; }
    public ManoeuvreSide Side { get; set; }
    /// <summary>Along the route's line (m)</summary>
    public float Distance { get; init; }
    public Vector3 Position { get; init; }
    public int Node { get; init; } = -1;
    /// <summary>The edge driven after it</summary>
    public int Edge { get; init; } = -1;
    /// <summary>Lanes of the road after it, of the road before it, and the lanes of that road that lead on along the route</summary>
    public int Lanes { get; init; }
    public int LanesBefore { get; init; }
    public int LanesTaken { get; init; }
    /// <summary>false: for the list and the panel, not worth a sentence (staying on the road past a ramp, a merge right after a fork)</summary>
    public bool Announce { get; set; } = true;
    public NaviName? Name { get; set; }
    public List<NaviName> Toward { get; } = [];
    public NaviRouteEntry? Route { get; set; }
    /// <summary>The annotation's clip of the place's name, and whether the place is a junction (a turn: an intersection, not a street that parts)</summary>
    public string? NameClip { get; set; }
    public bool IsJunction { get; set; }
    /// <summary>On surface streets: the script calls it at the distances of streets</summary>
    public bool Surface { get; init; }
    /// <summary>How much the route turns there (degrees, right positive): forks and turns</summary>
    public float Angle { get; init; }
    /// <summary>
    /// A Y whose way bends further on: the turn is said at the Y, unless a turn at a node of that corner follows (the
    /// turn lane is an edge of its own) and says it
    /// </summary>
    internal bool CornerAhead { get; init; }
    /// <summary>"call": the script says a distance clip first; "whole": the clips are a sentence</summary>
    public string Template { get; set; } = NaviClips.TemplateCall;
    /// <summary>The sentence, the short form of the last call, and the form that needs no name and no clip beyond the first voice pack</summary>
    public List<string> Clips { get; set; } = [];
    public List<string> Short { get; set; } = [];
    public List<string> Fallback { get; set; } = [];
}

/// <summary>A route as it is answered: the line to follow and what to say along it. All distances are along that line</summary>
public sealed class NaviRoute
{
    public required RoutePath Path { get; init; }
    public required Vector3[] Line { get; init; }
    public required float[] LineDistance { get; init; }
    /// <summary>Distance along the line where each edge of the path starts</summary>
    public required float[] EdgeDistance { get; init; }
    public required List<NaviManoeuvre> Manoeuvres { get; init; }
    public float Length => LineDistance[^1];
    public float Seconds => Path.Seconds;
}

/// <summary>
/// ACGarage (Navi): turns a way through the graph into the route line and the manoeuvres along it. Works without any
/// names: sides come from the geometry of the roads, the rest from lane counts and from which lanes lead where.
/// An annotation only adds names and kinds.
/// </summary>
public static class NaviGuidance
{
    /// <summary>Lines of consecutive edges this close are joined without the jog between their centres</summary>
    private const float JointMeters = 10;
    // Where a road is looked at to tell its side and how much it bends
    private const float AheadMeters = 60;
    private const float BehindMeters = 40;
    // Two ways out with the same lanes and directions closer than this: neither is "the road"
    private const float SameBendDegrees = 4;
    /// <summary>The driver is busy after a fork: no caution for a merge this soon after it</summary>
    public const float QuietAfterForkMeters = 300;
    /// <summary>A lane that ends this soon after a merge is the end of that merge, not news</summary>
    public const float MergeTaperMeters = 500;

    /// <summary>The way on that keeps the most lanes, -1 at the end of the road</summary>
    public static int MainSuccessor(RoadGraph graph, int edge)
    {
        int best = -1;
        foreach (int next in graph.Out(edge))
        {
            if (next != edge && (best < 0 || graph.EdgeLanes[next] > graph.EdgeLanes[best])) best = next;
        }

        return best;
    }

    private static int MainPredecessor(RoadGraph graph, int edge)
    {
        int best = -1;
        foreach (int before in graph.In(edge))
        {
            if (before != edge && (best < 0 || graph.EdgeLanes[before] > graph.EdgeLanes[best])) best = before;
        }

        return best;
    }

    /// <summary>The place <paramref name="meters"/> down the road that starts with an edge</summary>
    internal static Vector3 Ahead(RoadGraph graph, int edge, float meters)
    {
        for (int guard = 0; guard < 16; guard++)
        {
            if (meters <= graph.EdgeLength[edge]) break;
            int next = MainSuccessor(graph, edge);
            if (next < 0) break;
            meters -= graph.EdgeLength[edge];
            edge = next;
        }

        return graph.PositionAt(edge, meters);
    }

    /// <summary>The place <paramref name="meters"/> before the end of an edge, on the road that leads to it</summary>
    internal static Vector3 Behind(RoadGraph graph, int edge, float meters)
    {
        for (int guard = 0; guard < 16; guard++)
        {
            if (meters <= graph.EdgeLength[edge]) break;
            int before = MainPredecessor(graph, edge);
            if (before < 0) break;
            meters -= graph.EdgeLength[edge];
            edge = before;
        }

        return graph.PositionAt(edge, graph.EdgeLength[edge] - meters);
    }

    /// <param name="classes">Streets and intersections of the graph; made from it (and the annotation) when not given</param>
    public static NaviRoute Build(RoadGraph graph, RoutePath path, Vector3 destination, NaviAnnotations? notes = null, RoadClasses? classes = null)
    {
        classes ??= RoadClasses.Of(graph, notes);
        var edges = path.Edges;
        var line = new List<Vector3>();
        var piece = new List<Vector3>();
        var joint = new int[edges.Length];
        for (int k = 0; k < edges.Length; k++)
        {
            int edge = edges[k];
            float from = k == 0 ? path.From.Offset : 0;
            float to = k == edges.Length - 1 ? path.To.Offset : graph.EdgeLength[edge];
            // A route around a loop back onto the edge it started on: that edge is there twice
            if (edges.Length == 1 && to < from) to = from;
            piece.Clear();
            Polyline.AppendBetween(piece, graph.EdgeLine[edge], graph.EdgeLineDistance[edge], from, to);

            // The edge starts at the last vertex of the line (the same place: its own first vertex is left out)
            bool shared = false;
            if (k > 0)
            {
                float gap = Vector3.Distance(line[^1], piece[0]);
                // The centre of two lanes and of the three after them are a step apart: the line goes straight to the
                // start of the next edge instead of to the end of this one and sideways
                if (gap < JointMeters && line.Count - joint[k - 1] >= 2) line.RemoveAt(line.Count - 1);
                else if (gap < 0.01f)
                {
                    piece.RemoveAt(0);
                    shared = true;
                }
            }

            // The vertex where the edge starts: its first, or the last of the line when that is the same place
            joint[k] = shared || piece.Count == 0 ? Math.Max(0, line.Count - 1) : line.Count;
            line.AddRange(piece);
        }

        var points = line.ToArray();
        var distance = Polyline.Distances(points);
        var edgeDistance = new float[edges.Length];
        for (int k = 0; k < edges.Length; k++) edgeDistance[k] = distance[Math.Min(joint[k], points.Length - 1)];

        var manoeuvres = new List<NaviManoeuvre>();
        for (int k = 0; k + 1 < edges.Length; k++)
        {
            int x = edges[k], y = edges[k + 1];
            var at = points[Math.Min(joint[k + 1], points.Length - 1)];
            float along = edgeDistance[k + 1];
            int count = manoeuvres.Count;
            bool street = OnStreets(graph, notes, classes, x, y);
            if (street) AddTurn(graph, notes, classes, manoeuvres, x, y, along, at);
            else AddBranch(graph, notes, classes, manoeuvres, x, y, along, at);
            bool branched = manoeuvres.Count > count;
            // Streets join and lanes come and go at every intersection: nothing a navi says
            if (!classes.Intersection[graph.EdgeFrom[y]] && !classes.Surface[y]) AddMerge(graph, notes, manoeuvres, x, y, along, at);
            if (!branched && manoeuvres.Count == count && !classes.Surface[x] && !classes.Surface[y]) AddLaneDrop(graph, manoeuvres, x, y, along, at);
            AddRouteName(graph, notes, manoeuvres, x, y, along, at);
        }

        if (notes != null) AddTolls(graph, notes, manoeuvres, path, edgeDistance, points, distance);
        manoeuvres.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        DropTurnsOfTheSameCorner(manoeuvres);
        ApplyQuietRules(manoeuvres);
        manoeuvres.Add(Arrival(graph, path, points, distance, destination));
        foreach (var m in manoeuvres) NaviClips.Fill(m);

        return new NaviRoute { Path = path, Line = points, LineDistance = distance, EdgeDistance = edgeDistance, Manoeuvres = manoeuvres };
    }

    private readonly record struct Way(int Edge, float Lateral, float BendDegrees, int Lanes, bool DeadEnd, int LaneFirst);

    /// <summary>The roads leaving the end of an edge, leftmost first</summary>
    private static List<Way> WaysOut(RoadGraph graph, int x)
    {
        var ways = new List<Way>();
        float length = graph.EdgeLength[x];
        var origin = graph.EdgeLine[x][^1];
        var direction = graph.DirectionBetween(x, length - 30, length);
        for (int i = graph.OutStart[x]; i < graph.OutStart[x + 1]; i++)
        {
            int y = graph.OutEdge[i];
            if (y == x) continue;
            var offset = Ahead(graph, y, AheadMeters) - origin;
            float lateral = RoadGraph.Lateral(direction, offset);
            float forward = offset.X * direction.X + offset.Z * direction.Z;
            float bend = MathF.Atan2(MathF.Abs(lateral), forward) * 180 / MathF.PI;
            ways.Add(new Way(y, lateral, bend, graph.EdgeLanes[y], (graph.EdgeFlags[y] & RoadEdgeFlags.DeadEnd) != 0, graph.OutLaneFirst[i]));
        }

        // Left first; roads that start on top of each other by the lanes they come from
        ways.Sort((a, b) => MathF.Abs(a.Lateral - b.Lateral) > 0.5f ? b.Lateral.CompareTo(a.Lateral) : a.LaneFirst.CompareTo(b.LaneFirst));
        return ways;
    }

    /// <summary>The way that is "the road going on": more lanes, or the same lanes and clearly straighter. -1 when the ways are equals</summary>
    private static int MainOf(List<Way> ways)
    {
        int best = 0;
        bool clear = true;
        for (int i = 1; i < ways.Count; i++)
        {
            var (a, b) = (ways[best], ways[i]);
            if (b.Lanes > a.Lanes || (b.Lanes == a.Lanes && b.BendDegrees < a.BendDegrees - SameBendDegrees))
            {
                best = i;
                clear = true;
            }
            else if (b.Lanes == a.Lanes && MathF.Abs(b.BendDegrees - a.BendDegrees) <= SameBendDegrees)
            {
                clear = false;
            }
        }

        return clear ? best : -1;
    }

    private static void AddBranch(RoadGraph graph, NaviAnnotations? notes, RoadClasses classes, List<NaviManoeuvre> manoeuvres, int x, int y, float along, Vector3 at)
    {
        var all = WaysOut(graph, x);
        if (all.Count < 2) return;

        int node = graph.EdgeTo[x];
        NaviJunctionNote? note = null;
        notes?.Junctions.TryGetValue(node, out note);

        // Staying on the road, the stubs that leave it are not worth a word (unless someone named the place).
        // Leaving the road is always a manoeuvre, also when what goes straight on is only a stub
        int takenOfAll = all.FindIndex(w => w.Edge == y);
        if (takenOfAll < 0) return;
        var ways = note != null || MainOf(all) != takenOfAll ? all : all.Where(w => w.Edge == y || !w.DeadEnd).ToList();
        int taken = ways.FindIndex(w => w.Edge == y);
        if (ways.Count < 2) return;

        int main = MainOf(ways);
        bool stays = main == taken;
        string noteKind = note?.Entry.Kind.ToLowerInvariant() ?? "";
        // Passing an exit, a parking area or an entrance on the road is not a manoeuvre
        if (stays && noteKind is "exit" or "pa" or "entrance" or "toll") return;
        bool toStreets = noteKind == "" && !classes.Surface[x] && LeadsToStreets(graph, classes, y);
        // The lanes of an on-ramp that weave across to the next exit are more than the road's own: following the
        // most lanes there is leaving the expressway all the same
        if (stays && toStreets && ways.Any(w => w.Edge != y && !w.DeadEnd && !LeadsToStreets(graph, classes, w.Edge))) stays = false;

        var side = stays ? ManoeuvreSide.Keep
            : taken == 0 ? ManoeuvreSide.Left
            : taken == ways.Count - 1 ? ManoeuvreSide.Right
            : ManoeuvreSide.Center;

        var kind = noteKind switch
        {
            "exit" => ManoeuvreKind.Exit,
            "pa" => ManoeuvreKind.Pa,
            "entrance" => ManoeuvreKind.Enter,
            // Off the expressway: the way ends, or reaches the streets before it joins another expressway
            "" when !stays && (ways[taken].DeadEnd || toStreets) => ManoeuvreKind.Exit,
            // From a street onto the expressway where the street parts without an intersection
            "" when !stays && classes.Surface[x] && LeadsOntoExpressway(graph, classes, y) => ManoeuvreKind.Enter,
            _ => ManoeuvreKind.Fork
        };
        // An exit is to the left or to the right
        if (kind != ManoeuvreKind.Fork && side is not (ManoeuvreSide.Left or ManoeuvreSide.Right)) kind = ManoeuvreKind.Fork;

        int index = graph.OutIndex(x, y);
        var manoeuvre = new NaviManoeuvre
        {
            Kind = kind,
            Side = side,
            Distance = along,
            Position = at,
            Node = node,
            Edge = y,
            Lanes = graph.EdgeLanes[y],
            LanesBefore = graph.EdgeLanes[x],
            LanesTaken = index >= 0 ? graph.OutLaneCount[index] : 0,
            // Staying on the road past a single lane that leaves is said only where the place has a name
            Announce = !stays || note != null || ways.Any(w => w.Edge != y && w.Lanes >= 2),
            // Leaving a street (onto the expressway): said at the speed of the streets
            Surface = classes.Surface[x],
            Angle = RoadClasses.TurnDegrees(graph, x, y)
        };

        if (note != null && notes != null)
        {
            manoeuvre.Name = notes.Name(note.Entry.Name);
            manoeuvre.NameClip = string.IsNullOrEmpty(note.Entry.Clip) ? null : note.Entry.Clip;
            manoeuvre.IsJunction = noteKind == "jct";
            if (note.Branches.TryGetValue(y, out var branch))
            {
                foreach (string sign in branch.Signs.Take(3))
                {
                    if (notes.Name(sign) is { } name) manoeuvre.Toward.Add(name);
                }
            }
        }

        manoeuvres.Add(manoeuvre);
    }

    // Turns at an intersection, by how much the way turns (degrees)
    public const float BearDegrees = 25;
    public const float TurnDegrees = 60;
    public const float UTurnDegrees = 150;
    /// <summary>How far a way out is followed to tell where it leads (onto the expressway, down to the streets)</summary>
    private const float LeadsMeters = 3000;
    /// <summary>A second turn this soon after one is the end of the same corner (the turn lane joining the street)</summary>
    private const float SameCornerMeters = 60;
    /// <summary>A lane that parts from the street this far before the corner it turns at is that turn's lane</summary>
    private const float TurnLaneMeters = 100;
    // As far as the look along a turn lane reaches (TurnLaneMeters and the stretch its direction is taken from)
    private const float CornerAheadMeters = TurnLaneMeters + 50;

    /// <summary>A place on the streets: an intersection, or a fork between two streets. A junction the annotation calls an expressway's is not</summary>
    private static bool OnStreets(RoadGraph graph, NaviAnnotations? notes, RoadClasses classes, int x, int y)
    {
        int node = graph.EdgeTo[x];
        if (notes != null && notes.Junctions.TryGetValue(node, out var note) && note.Entry.Kind.ToLowerInvariant() is not ("cross" or "entrance")) return false;
        return classes.Intersection[node] || (classes.Surface[x] && classes.Surface[y]);
    }

    /// <summary>The road that starts with an edge comes to the streets before it joins another expressway (a stub that ends is <see cref="RoadEdgeFlags.DeadEnd"/>)</summary>
    private static bool LeadsToStreets(RoadGraph graph, RoadClasses classes, int edge)
    {
        float left = LeadsMeters;
        for (int guard = 0; guard < 64; guard++)
        {
            if (classes.Surface[edge] || classes.Intersection[graph.EdgeTo[edge]]) return true;
            left -= graph.EdgeLength[edge];
            int next = MainSuccessor(graph, edge);
            if (next < 0 || left <= 0) return false;
            foreach (int other in graph.In(next))
            {
                // Another expressway's carriageway joins it: a junction
                if (other != edge && other != next && !classes.Surface[other] && graph.EdgeLanes[other] >= 2 && (graph.EdgeFlags[other] & RoadEdgeFlags.Ramp) == 0) return false;
            }

            edge = next;
        }

        return false;
    }

    /// <summary>The road that starts with an edge joins the expressway before it comes to another intersection where it parts (where other streets join it, it goes on)</summary>
    private static bool LeadsOntoExpressway(RoadGraph graph, RoadClasses classes, int edge)
    {
        float left = LeadsMeters;
        for (int guard = 0; guard < 64 && left > 0; guard++)
        {
            if (!classes.Surface[edge] && graph.EdgeLanes[edge] >= 2 && (graph.EdgeFlags[edge] & (RoadEdgeFlags.Ramp | RoadEdgeFlags.DeadEnd)) == 0) return true;
            if (classes.Intersection[graph.EdgeTo[edge]] && classes.Surface[edge] && graph.Out(edge).Length > 1) return false;
            left -= graph.EdgeLength[edge];
            edge = MainSuccessor(graph, edge);
            if (edge < 0) return false;
        }

        return false;
    }

    private static ManoeuvreSide SideOfTurn(float angle) =>
        MathF.Abs(angle) >= UTurnDegrees ? ManoeuvreSide.UTurn
        : MathF.Abs(angle) >= TurnDegrees ? angle < 0 ? ManoeuvreSide.Left : ManoeuvreSide.Right
        : angle < 0 ? ManoeuvreSide.BearLeft : ManoeuvreSide.BearRight;

    /// <summary>
    /// At an intersection: 左折 / 右折 by the angle the way turns, 斜め for less, 直進 where the road itself goes
    /// elsewhere (straight on with the road is not a manoeuvre), the entrance where the way leads onto the expressway.
    /// The end of a street at a T, where the lanes have one way on but it turns, is a turn too.
    /// </summary>
    private static void AddTurn(RoadGraph graph, NaviAnnotations? notes, RoadClasses classes, List<NaviManoeuvre> manoeuvres, int x, int y, float along, Vector3 at)
    {
        int node = graph.EdgeTo[x];
        var all = WaysOut(graph, x);
        int taken = all.FindIndex(w => w.Edge == y);
        if (taken < 0) return;
        float angle = RoadClasses.TurnDegrees(graph, x, y);
        bool cornerAhead = false;
        NaviJunctionNote? note = null;
        notes?.Junctions.TryGetValue(node, out note);
        bool entrance = note?.Entry.Kind.Equals("entrance", StringComparison.OrdinalIgnoreCase) == true;
        bool single = all.Count < 2;
        if (single && (!classes.Intersection[node] || MathF.Abs(angle) < TurnDegrees)) return;

        var kind = ManoeuvreKind.Turn;
        ManoeuvreSide side;
        if (!single && (entrance || LeadsOntoExpressway(graph, classes, y)))
        {
            kind = ManoeuvreKind.Enter;
            side = angle <= -BearDegrees ? ManoeuvreSide.Left
                : angle >= BearDegrees ? ManoeuvreSide.Right
                : taken == 0 ? ManoeuvreSide.Left
                : taken == all.Count - 1 ? ManoeuvreSide.Right
                : ManoeuvreSide.Straight;
        }
        else if (MathF.Abs(angle) >= BearDegrees)
        {
            side = SideOfTurn(angle);
        }
        else
        {
            // Two ways about as straight (a street that parts in a Y): the side, by where the way is. Unless the way
            // is the lane of a turn just ahead, where the turn is said (here, or at a node of that corner further on)
            bool otherStraight = all.Any(w => w.Edge != y && MathF.Abs(RoadClasses.TurnDegrees(graph, x, w.Edge)) < BearDegrees);
            if (otherStraight)
            {
                float ahead = RoadClasses.TurnDegrees(graph, x, y, TurnLaneMeters);
                if (MathF.Abs(ahead) >= TurnDegrees)
                {
                    cornerAhead = true;
                    angle = ahead;
                    side = SideOfTurn(ahead);
                }
                else
                {
                    side = taken == 0 ? ManoeuvreSide.BearLeft : taken == all.Count - 1 ? ManoeuvreSide.BearRight : ManoeuvreSide.Straight;
                }
            }
            else
            {
                // Straight on is said where the road goes another way (more lanes turn, the straight way is the narrower)
                if (MainOf(all) == taken || MainOf(all) < 0 && all.All(w => w.Edge == y || w.Lanes <= all[taken].Lanes)) return;
                side = ManoeuvreSide.Straight;
            }
        }

        int index = graph.OutIndex(x, y);
        var manoeuvre = new NaviManoeuvre
        {
            Kind = kind,
            Side = side,
            Distance = along,
            Position = at,
            Node = node,
            Edge = y,
            Lanes = graph.EdgeLanes[y],
            LanesBefore = graph.EdgeLanes[x],
            LanesTaken = index >= 0 ? graph.OutLaneCount[index] : 0,
            Surface = true,
            Angle = angle,
            CornerAhead = cornerAhead,
            IsJunction = classes.Intersection[node]
        };

        if (note != null && notes != null)
        {
            manoeuvre.Name = notes.Name(note.Entry.Name);
            manoeuvre.NameClip = string.IsNullOrEmpty(note.Entry.Clip) ? null : note.Entry.Clip;
            if (note.Branches.TryGetValue(y, out var branch))
            {
                foreach (string sign in branch.Signs.Take(3))
                {
                    if (notes.Name(sign) is { } name) manoeuvre.Toward.Add(name);
                }
            }
        }

        manoeuvres.Add(manoeuvre);
    }

    /// <summary>
    /// A turn lane is an edge of its own: the turn where it leaves, where it parts again or where it joins the street
    /// is one corner, seen from the same way in. A turn the same way that soon after another is that corner
    /// </summary>
    private static void DropTurnsOfTheSameCorner(List<NaviManoeuvre> manoeuvres)
    {
        // A Y whose way bends further on: a turn the same way at a node of that bend says it there
        for (int i = 0; i < manoeuvres.Count; i++)
        {
            var y = manoeuvres[i];
            if (!y.CornerAhead) continue;
            if (manoeuvres.Skip(i + 1).Any(m => m.Kind == ManoeuvreKind.Turn && m.Surface && m.Distance - y.Distance <= CornerAheadMeters && MathF.Sign(m.Angle) == MathF.Sign(y.Angle)))
                manoeuvres.RemoveAt(i--);
        }

        NaviManoeuvre? last = null;
        for (int i = 0; i < manoeuvres.Count; i++)
        {
            var m = manoeuvres[i];
            if (m.Kind is not (ManoeuvreKind.Turn or ManoeuvreKind.Enter) || !m.Surface) continue;
            if (m.Kind == ManoeuvreKind.Turn && last != null && m.Distance - last.Distance < SameCornerMeters && MathF.Sign(m.Angle) == MathF.Sign(last.Angle))
            {
                manoeuvres.RemoveAt(i--);
                continue;
            }

            last = m;
        }
    }

    private static void AddMerge(RoadGraph graph, NaviAnnotations? notes, List<NaviManoeuvre> manoeuvres, int x, int y, float along, Vector3 at)
    {
        var ins = graph.In(y);
        if (ins.Length < 2) return;

        int node = graph.EdgeFrom[y];
        NaviMergeEntry? note = null;
        notes?.Merges.TryGetValue(node, out note);

        var origin = graph.EdgeLine[y][0];
        var direction = graph.DirectionBetween(y, 0, 30);
        float Side(int edge) => RoadGraph.Lateral(direction, Behind(graph, edge, BehindMeters) - origin);

        // The road with more lanes is the one being joined
        int widest = -1, others = 0;
        float otherSide = 0;
        bool clear = true;
        foreach (int w in ins)
        {
            if (w == y) continue;
            if (widest < 0 || graph.EdgeLanes[w] > graph.EdgeLanes[widest])
            {
                widest = w;
                clear = true;
            }
            else if (graph.EdgeLanes[w] == graph.EdgeLanes[widest])
            {
                clear = false;
            }

            if (w == x) continue;
            others++;
            float side = Side(w) - Side(x);
            if (MathF.Abs(side) > MathF.Abs(otherSide)) otherSide = side;
        }

        if (others == 0) return;

        bool joins = clear && widest != x;
        float lateral = joins ? Side(widest) - Side(x) : otherSide;
        manoeuvres.Add(new NaviManoeuvre
        {
            Kind = joins ? ManoeuvreKind.Join : ManoeuvreKind.MergeCaution,
            // Join: the side the main road is on. Caution: the side the other road comes from
            Side = lateral > 0.5f ? ManoeuvreSide.Left : lateral < -0.5f ? ManoeuvreSide.Right : ManoeuvreSide.None,
            Distance = along,
            Position = at,
            Node = node,
            Edge = y,
            Lanes = graph.EdgeLanes[y],
            LanesBefore = graph.EdgeLanes[x],
            LanesTaken = graph.OutIndex(x, y) is >= 0 and var i ? graph.OutLaneCount[i] : 0,
            // Silenced by the annotation: still in the list, so the lane that ends after it stays part of it
            Announce = note?.Announce != false,
            Template = NaviClips.TemplateWhole
        });
    }

    private static void AddLaneDrop(RoadGraph graph, List<NaviManoeuvre> manoeuvres, int x, int y, float along, Vector3 at)
    {
        if (graph.EdgeLanes[y] >= graph.EdgeLanes[x] || graph.Out(x).Length != 1 || graph.In(y).Length != 1) return;

        int left = graph.EdgeEndsLeft[x], right = graph.EdgeEndsRight[x];
        manoeuvres.Add(new NaviManoeuvre
        {
            Kind = ManoeuvreKind.LaneDrop,
            Side = left > 0 && right == 0 ? ManoeuvreSide.Left : right > 0 && left == 0 ? ManoeuvreSide.Right : ManoeuvreSide.None,
            Distance = along,
            Position = at,
            Node = graph.EdgeTo[x],
            Edge = y,
            Lanes = graph.EdgeLanes[y],
            LanesBefore = graph.EdgeLanes[x],
            LanesTaken = graph.EdgeLanes[y],
            Template = NaviClips.TemplateWhole
        });
    }

    /// <summary>"Onto the C1 inner loop": after a place where roads part, when the route there has another name than before</summary>
    private static void AddRouteName(RoadGraph graph, NaviAnnotations? notes, List<NaviManoeuvre> manoeuvres, int x, int y, float along, Vector3 at)
    {
        if (notes == null || graph.Out(x).Length < 2) return;

        NaviRouteEntry? route = null;
        if (notes.Junctions.TryGetValue(graph.EdgeTo[x], out var note) && note.Branches.TryGetValue(y, out var branch)) route = notes.RouteOf(branch.Route);
        route ??= notes.RouteOfEdge(y);
        if (route == null || route == notes.RouteOfEdge(x)) return;

        manoeuvres.Add(new NaviManoeuvre
        {
            Kind = ManoeuvreKind.Route,
            // Just after the fork it belongs to
            Distance = along + 0.01f,
            Position = at,
            Node = graph.EdgeTo[x],
            Edge = y,
            Lanes = graph.EdgeLanes[y],
            LanesBefore = graph.EdgeLanes[x],
            Route = route,
            Template = NaviClips.TemplateWhole
        });
    }

    private static void AddTolls(RoadGraph graph, NaviAnnotations notes, List<NaviManoeuvre> manoeuvres, RoutePath path, float[] edgeDistance, Vector3[] points, float[] distance)
    {
        for (int k = 0; k < path.Edges.Length; k++)
        {
            int edge = path.Edges[k];
            float from = k == 0 ? path.From.Offset : 0;
            float to = k == path.Edges.Length - 1 ? path.To.Offset : graph.EdgeLength[edge];
            foreach (var (tollEdge, offset, _) in notes.Tolls)
            {
                if (tollEdge != edge || offset < from || offset > to) continue;
                float along = Math.Min(distance[^1], edgeDistance[k] + offset - from);
                manoeuvres.Add(new NaviManoeuvre
                {
                    Kind = ManoeuvreKind.Toll,
                    Distance = along,
                    Position = graph.PositionAt(edge, offset),
                    Edge = edge,
                    Lanes = graph.EdgeLanes[edge],
                    LanesBefore = graph.EdgeLanes[edge],
                    Template = NaviClips.TemplateWhole
                });
            }
        }
    }

    private static void ApplyQuietRules(List<NaviManoeuvre> manoeuvres)
    {
        float lastTurn = float.NegativeInfinity, lastMerge = float.NegativeInfinity;
        for (int i = 0; i < manoeuvres.Count; i++)
        {
            var m = manoeuvres[i];
            switch (m.Kind)
            {
                case ManoeuvreKind.Fork or ManoeuvreKind.Exit or ManoeuvreKind.Pa or ManoeuvreKind.Enter or ManoeuvreKind.Turn when m.Side != ManoeuvreSide.Keep:
                    lastTurn = m.Distance;
                    break;
                case ManoeuvreKind.MergeCaution:
                    if (m.Distance - lastTurn < QuietAfterForkMeters) m.Announce = false;
                    lastMerge = m.Distance;
                    break;
                case ManoeuvreKind.Join:
                    // Turning into the side of another road: the turn was the sentence
                    if (m.Distance - lastTurn < 1) m.Announce = false;
                    lastMerge = m.Distance;
                    break;
                case ManoeuvreKind.LaneDrop when m.Distance - lastMerge < MergeTaperMeters:
                    manoeuvres.RemoveAt(i--);
                    break;
            }
        }
    }

    private static NaviManoeuvre Arrival(RoadGraph graph, RoutePath path, Vector3[] points, float[] distance, Vector3 destination)
    {
        int edge = path.Edges[^1];
        var end = points[^1];
        var direction = graph.DirectionBetween(edge, path.To.Offset - 20, path.To.Offset + 5);
        float lateral = RoadGraph.Lateral(direction, destination - end);
        // On the carriageway: ahead. Beside it (a parking slot, a pin next to the road): that side
        float half = graph.EdgeLanes[edge] * graph.LaneWidth / 2 + 1.5f;
        return new NaviManoeuvre
        {
            Kind = ManoeuvreKind.Arrive,
            Side = lateral > half ? ManoeuvreSide.Left : lateral < -half ? ManoeuvreSide.Right : ManoeuvreSide.Ahead,
            Distance = distance[^1],
            Position = end,
            Edge = edge,
            Lanes = graph.EdgeLanes[edge],
            LanesBefore = graph.EdgeLanes[edge],
            Template = NaviClips.TemplateArrive
        };
    }
}
