using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi): which edges are surface streets and which nodes are intersections. The AI spline has no road
/// class (the fork keeps no speed, tag or width per point), so this comes from the geometry: expressways never cross
/// at grade, streets do. A node is an intersection when lines cross at grade close to it (the turn of one approach
/// over the lanes of another), the edges there are streets, and from them the streets spread to the nodes where a
/// way turns sharply and along the pieces of road between. The annotation can say otherwise for an area or a node.
/// What this can't tell: a parking area with crossing aisles looks like streets, and a street network whose AI lanes
/// never cross (one-way streets with left turns only) looks like ramps.
/// </summary>
public sealed class RoadClasses
{
    /// <summary>Two lines this close in height where they cross in x/z cross at grade</summary>
    public const float CrossingHeightMeters = 3;
    /// <summary>Lines that cross at less than this angle are lanes running side by side (a weave, a gore)</summary>
    public const float CrossingMinDegrees = 30;
    /// <summary>A crossing this far along the roads from a node makes the node an intersection</summary>
    public const float NearCrossingMeters = 80;
    /// <summary>Lines that meet at a node touch there: a crossing this near to their shared node, or to an end of either line, is that joint</summary>
    private const float JointMeters = 4;
    /// <summary>A way that turns at least this much at a node next to a street makes the node an intersection</summary>
    public const float SharpDegrees = 45;
    /// <summary>Speed of a street for the travel time</summary>
    public const float SurfaceKph = 40;
    private const float CellMeters = 32;
    // Where the way in and the way out are looked at to tell the turn: before and after the joints of the intersection
    private const float ApproachFrom = 40, ApproachTo = 10, DepartFrom = 15, DepartTo = 45;

    private static readonly ConditionalWeakTable<RoadGraph, RoadClasses> Plain = new();

    /// <summary>Per edge: a surface street</summary>
    public bool[] Surface { get; }
    /// <summary>Per node: an intersection of streets (where a turn is said as 左折 / 右折)</summary>
    public bool[] Intersection { get; }
    /// <summary>Per edge: distances along its line where another road crosses it at grade (null for none)</summary>
    public float[]?[] CrossingOffsets { get; }
    public int Crossings { get; }
    public int SurfaceEdges { get; }
    public int Intersections { get; }

    private RoadClasses(bool[] surface, bool[] intersection, float[]?[] crossingOffsets, int crossings)
    {
        Surface = surface;
        Intersection = intersection;
        CrossingOffsets = crossingOffsets;
        Crossings = crossings;
        foreach (bool s in surface)
        {
            if (s) SurfaceEdges++;
        }

        foreach (bool i in intersection)
        {
            if (i) Intersections++;
        }
    }

    /// <summary>The classes of a graph with an annotation laid on it; without one the result is kept with the graph</summary>
    public static RoadClasses Of(RoadGraph graph, NaviAnnotations? notes = null) =>
        notes == null ? Plain.GetValue(graph, g => Compute(g, null)) : Compute(graph, notes);

    /// <summary>
    /// The angle from the way into a node to the way out of it (degrees, right positive), taken where both run
    /// straight; with <paramref name="further"/> the way out is looked at that much further down (where a lane that
    /// parts before a corner has turned)
    /// </summary>
    public static float TurnDegrees(RoadGraph graph, int x, int y, float further = 0)
    {
        var a0 = NaviGuidance.Behind(graph, x, ApproachFrom);
        var a1 = NaviGuidance.Behind(graph, x, ApproachTo);
        var d0 = NaviGuidance.Ahead(graph, y, DepartFrom + further);
        var d1 = NaviGuidance.Ahead(graph, y, DepartTo + further);
        return Degrees(a1 - a0, d1 - d0);
    }

    /// <summary>Signed angle between two directions in x/z, right positive</summary>
    public static float Degrees(Vector3 from, Vector3 to)
    {
        float lateral = RoadGraph.Lateral(from, to);
        float forward = from.X * to.X + from.Z * to.Z;
        if (MathF.Abs(lateral) < 1e-6f && MathF.Abs(forward) < 1e-6f) return 0;
        return -MathF.Atan2(lateral, forward) * 180 / MathF.PI;
    }

    private static RoadClasses Compute(RoadGraph graph, NaviAnnotations? notes)
    {
        int nodes = graph.NodeCount, edges = graph.EdgeCount;
        var nodeIn = new List<int>[nodes];
        var nodeOut = new List<int>[nodes];
        for (int v = 0; v < nodes; v++)
        {
            nodeIn[v] = [];
            nodeOut[v] = [];
        }

        for (int e = 0; e < edges; e++)
        {
            nodeOut[graph.EdgeFrom[e]].Add(e);
            nodeIn[graph.EdgeTo[e]].Add(e);
        }

        var offsets = FindCrossings(graph, out int crossings);
        var surface = new bool[edges];
        var intersection = new bool[nodes];
        bool Branching(int v) => nodeIn[v].Count > 1 || nodeOut[v].Count > 1;

        void Mark(int v)
        {
            intersection[v] = true;
            foreach (int e in nodeIn[v]) surface[e] = true;
            foreach (int e in nodeOut[v]) surface[e] = true;
        }

        for (int e = 0; e < edges; e++)
        {
            if (offsets[e] != null) surface[e] = true;
        }

        for (int v = 0; v < nodes; v++)
        {
            if (Branching(v) && CrossingNear(graph, offsets, nodeIn, nodeOut, v)) Mark(v);
        }

        // From the streets found so far: a node beside them where a way turns sharply is another intersection, a node
        // with one way in and one out carries the street on. Expressway ramps leave and join at shallow angles
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int v = 0; v < nodes; v++)
            {
                if (intersection[v] || !Touches(surface, nodeIn[v], nodeOut[v])) continue;
                if (Branching(v))
                {
                    if (Sharpest(graph, nodeIn[v], nodeOut[v]) < SharpDegrees) continue;
                    Mark(v);
                    changed = true;
                }
                else
                {
                    foreach (int e in nodeIn[v]) changed |= !surface[e];
                    foreach (int e in nodeOut[v]) changed |= !surface[e];
                    foreach (int e in nodeIn[v]) surface[e] = true;
                    foreach (int e in nodeOut[v]) surface[e] = true;
                }
            }
        }

        if (notes != null) Override(graph, notes, surface, intersection, nodeIn, nodeOut);
        return new RoadClasses(surface, intersection, offsets, crossings);
    }

    /// <summary>The annotation's word wins: areas of streets or of expressway, junctions that are or aren't intersections</summary>
    private static void Override(RoadGraph graph, NaviAnnotations notes, bool[] surface, bool[] intersection, List<int>[] nodeIn, List<int>[] nodeOut)
    {
        foreach (var area in notes.Areas)
        {
            foreach (int e in area.Edges) surface[e] = area.Surface;
            foreach (int v in area.Nodes) intersection[v] = area.Surface && (nodeIn[v].Count > 1 || nodeOut[v].Count > 1);
        }

        foreach (var (node, note) in notes.Junctions)
        {
            bool cross = note.Entry.Kind.Equals("cross", StringComparison.OrdinalIgnoreCase);
            // An entrance is where a street leads onto the expressway: it stays what the geometry says
            if (!cross && note.Entry.Kind.Equals("entrance", StringComparison.OrdinalIgnoreCase)) continue;
            intersection[node] = cross;
            if (!cross) continue;
            foreach (int e in nodeIn[node]) surface[e] = true;
            foreach (int e in nodeOut[node]) surface[e] = true;
        }
    }

    private static bool Touches(bool[] surface, List<int> ins, List<int> outs)
    {
        foreach (int e in ins)
        {
            if (surface[e]) return true;
        }

        foreach (int e in outs)
        {
            if (surface[e]) return true;
        }

        return false;
    }

    private static float Sharpest(RoadGraph graph, List<int> ins, List<int> outs)
    {
        float best = 0;
        foreach (int x in ins)
        {
            foreach (int y in graph.Out(x))
            {
                if (y == x || !outs.Contains(y)) continue;
                best = MathF.Max(best, MathF.Abs(TurnDegrees(graph, x, y)));
            }
        }

        return best;
    }

    /// <summary>A crossing within <see cref="NearCrossingMeters"/> along the roads out of or into a node</summary>
    private static bool CrossingNear(RoadGraph graph, float[]?[] offsets, List<int>[] nodeIn, List<int>[] nodeOut, int node)
    {
        var stack = new Stack<(int Edge, float Before)>();
        foreach (int e in nodeOut[node]) stack.Push((e, 0));
        for (int guard = 0; stack.Count > 0 && guard < 64; guard++)
        {
            var (e, before) = stack.Pop();
            if (offsets[e] is { } list && before + list[0] <= NearCrossingMeters) return true;
            float after = before + graph.EdgeLength[e];
            if (after >= NearCrossingMeters) continue;
            foreach (int next in nodeOut[graph.EdgeTo[e]])
            {
                if (next != e) stack.Push((next, after));
            }
        }

        stack.Clear();
        foreach (int e in nodeIn[node]) stack.Push((e, 0));
        for (int guard = 0; stack.Count > 0 && guard < 64; guard++)
        {
            var (e, before) = stack.Pop();
            float length = graph.EdgeLength[e];
            if (offsets[e] is { } list && before + length - list[^1] <= NearCrossingMeters) return true;
            float after = before + length;
            if (after >= NearCrossingMeters) continue;
            foreach (int previous in nodeIn[graph.EdgeFrom[e]])
            {
                if (previous != e) stack.Push((previous, after));
            }
        }

        return false;
    }

    private readonly record struct Piece(int Edge, Vector3 A, Vector3 B, float From, float To);

    /// <summary>Every place where the lines of two edges cross at grade, as distances along each (sorted per edge)</summary>
    private static float[]?[] FindCrossings(RoadGraph graph, out int count)
    {
        var pieces = new List<Piece>();
        for (int e = 0; e < graph.EdgeCount; e++)
        {
            var line = graph.EdgeLine[e];
            var distance = graph.EdgeLineDistance[e];
            for (int i = 0; i + 1 < line.Length; i++) pieces.Add(new Piece(e, line[i], line[i + 1], distance[i], distance[i + 1]));
        }

        var cells = new Dictionary<(int X, int Z), List<int>>();
        for (int p = 0; p < pieces.Count; p++)
        {
            var (a, b) = (pieces[p].A, pieces[p].B);
            int x0 = (int)MathF.Floor(MathF.Min(a.X, b.X) / CellMeters), x1 = (int)MathF.Floor(MathF.Max(a.X, b.X) / CellMeters);
            int z0 = (int)MathF.Floor(MathF.Min(a.Z, b.Z) / CellMeters), z1 = (int)MathF.Floor(MathF.Max(a.Z, b.Z) / CellMeters);
            // A long diagonal piece: only the cells along it
            for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            {
                if ((x1 > x0 || z1 > z0) && !NearPiece(a, b, x, z)) continue;
                if (!cells.TryGetValue((x, z), out var list)) cells[(x, z)] = list = [];
                list.Add(p);
            }
        }

        float minSine = MathF.Sin(CrossingMinDegrees * MathF.PI / 180);
        var found = new List<float>?[graph.EdgeCount];
        var seen = new HashSet<long>();
        count = 0;
        foreach (var list in cells.Values)
        {
            for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count; j++)
            {
                var (p, q) = (pieces[list[i]], pieces[list[j]]);
                if (p.Edge == q.Edge) continue;
                if (!Intersect(p.A, p.B, q.A, q.B, out float t, out float u)) continue;
                var dp = p.B - p.A;
                var dq = q.B - q.A;
                float lp = MathF.Sqrt(dp.X * dp.X + dp.Z * dp.Z), lq = MathF.Sqrt(dq.X * dq.X + dq.Z * dq.Z);
                if (lp < 1e-4f || lq < 1e-4f || MathF.Abs(dp.X * dq.Z - dp.Z * dq.X) / (lp * lq) < minSine) continue;
                var at = p.A + dp * t;
                if (MathF.Abs(at.Y - (q.A.Y + dq.Y * u)) > CrossingHeightMeters) continue;
                float alongP = p.From + (p.To - p.From) * t, alongQ = q.From + (q.To - q.From) * u;
                if (Joint(graph, p.Edge, q.Edge, at, alongP, alongQ)) continue;
                long key = (long)Math.Min(list[i], list[j]) << 32 | (uint)Math.Max(list[i], list[j]);
                if (!seen.Add(key)) continue;
                (found[p.Edge] ??= []).Add(alongP);
                (found[q.Edge] ??= []).Add(alongQ);
                count++;
            }
        }

        var offsets = new float[]?[graph.EdgeCount];
        for (int e = 0; e < offsets.Length; e++)
        {
            if (found[e] is not { } list) continue;
            list.Sort();
            offsets[e] = list.ToArray();
        }

        return offsets;
    }

    /// <summary>Whether a piece passes through (or next to) a cell</summary>
    private static bool NearPiece(Vector3 a, Vector3 b, int x, int z)
    {
        float cx = (x + 0.5f) * CellMeters, cz = (z + 0.5f) * CellMeters;
        float abx = b.X - a.X, abz = b.Z - a.Z;
        float length = MathF.Sqrt(abx * abx + abz * abz);
        if (length < 1e-4f) return true;
        float across = MathF.Abs((cx - a.X) * abz - (cz - a.Z) * abx) / length;
        return across <= CellMeters * 0.75f;
    }

    private static bool Intersect(Vector3 a, Vector3 b, Vector3 c, Vector3 d, out float t, out float u)
    {
        t = u = 0;
        float rx = b.X - a.X, rz = b.Z - a.Z, sx = d.X - c.X, sz = d.Z - c.Z;
        float denominator = rx * sz - rz * sx;
        if (MathF.Abs(denominator) < 1e-9f) return false;
        float qx = c.X - a.X, qz = c.Z - a.Z;
        t = (qx * sz - qz * sx) / denominator;
        u = (qx * rz - qz * rx) / denominator;
        return t is >= 0 and <= 1 && u is >= 0 and <= 1;
    }

    /// <summary>Two edges that meet at a node, crossing next to it or at an end of a line: their lines touching at the joint, not a crossing</summary>
    private static bool Joint(RoadGraph graph, int p, int q, Vector3 at, float alongP, float alongQ)
    {
        bool shared = false;
        Span<int> ends = [graph.EdgeFrom[p], graph.EdgeTo[p]];
        foreach (int v in ends)
        {
            if (v != graph.EdgeFrom[q] && v != graph.EdgeTo[q]) continue;
            shared = true;
            var n = graph.NodePosition[v];
            float dx = n.X - at.X, dz = n.Z - at.Z;
            if (dx * dx + dz * dz < JointMeters * JointMeters) return true;
        }

        return shared && (MathF.Min(alongP, graph.EdgeLength[p] - alongP) < JointMeters || MathF.Min(alongQ, graph.EdgeLength[q] - alongQ) < JointMeters);
    }
}
