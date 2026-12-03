using System;
using System.Collections.Generic;
using System.Numerics;

namespace AssettoServer.Server.Navi;

internal static class Polyline
{
    /// <summary>
    /// Douglas-Peucker to the first tolerance. Every vertex that stays also gets the highest level (index into
    /// <paramref name="tolerances"/>) it would survive, so the coarser lines are subsets of the fine one.
    /// </summary>
    public static (Vector3[] Line, byte[] Level) Simplify(List<Vector3> raw, float[] tolerances)
    {
        int n = raw.Count;
        if (n <= 2)
        {
            var all = raw.ToArray();
            var top = new byte[n];
            Array.Fill(top, (byte)(tolerances.Length - 1));
            return (all, top);
        }

        // How far off the line a vertex was when it was kept; never more than the vertices kept before it
        var weight = new float[n];
        weight[0] = weight[n - 1] = float.PositiveInfinity;
        var stack = new Stack<(int A, int B, float Limit)>();
        stack.Push((0, n - 1, float.PositiveInfinity));
        while (stack.Count > 0)
        {
            var (a, b, limit) = stack.Pop();
            if (b - a < 2) continue;

            int farthest = -1;
            float farthestSquared = 0;
            var pa = raw[a];
            var ab = raw[b] - pa;
            float lengthSquared = ab.LengthSquared();
            for (int i = a + 1; i < b; i++)
            {
                var ap = raw[i] - pa;
                float t = lengthSquared > 1e-9f ? Math.Clamp(Vector3.Dot(ap, ab) / lengthSquared, 0, 1) : 0;
                float d = (ap - ab * t).LengthSquared();
                if (d > farthestSquared)
                {
                    farthestSquared = d;
                    farthest = i;
                }
            }

            float distance = MathF.Sqrt(farthestSquared);
            if (farthest < 0 || distance <= tolerances[0]) continue;
            weight[farthest] = Math.Min(distance, limit);
            stack.Push((a, farthest, weight[farthest]));
            stack.Push((farthest, b, weight[farthest]));
        }

        int kept = 0;
        for (int i = 0; i < n; i++)
        {
            if (weight[i] > 0) kept++;
        }

        var line = new Vector3[kept];
        var level = new byte[kept];
        for (int i = 0, k = 0; i < n; i++)
        {
            if (weight[i] <= 0) continue;
            line[k] = raw[i];
            byte l = 0;
            for (int t = 1; t < tolerances.Length; t++)
            {
                if (weight[i] > tolerances[t]) l = (byte)t;
            }

            level[k++] = l;
        }

        return (line, level);
    }

    /// <summary>Distance along the line at each vertex</summary>
    public static float[] Distances(IReadOnlyList<Vector3> line)
    {
        var distance = new float[line.Count];
        for (int i = 1; i < line.Count; i++) distance[i] = distance[i - 1] + Vector3.Distance(line[i - 1], line[i]);
        return distance;
    }

    /// <summary>Appends the part of a line between two distances from its start</summary>
    public static void AppendBetween(List<Vector3> target, Vector3[] line, float[] distance, float from, float to)
    {
        if (line.Length == 1)
        {
            target.Add(line[0]);
            return;
        }

        float length = distance[^1];
        from = Math.Clamp(from, 0, length);
        to = Math.Clamp(to, from, length);

        int i = RoadGraph.SegmentIndex(distance, from);
        target.Add(Interpolate(line, distance, i, from));
        for (int k = i + 1; k < line.Length && distance[k] < to; k++)
        {
            if (distance[k] > from) target.Add(line[k]);
        }

        if (to > from) target.Add(Interpolate(line, distance, RoadGraph.SegmentIndex(distance, to), to));
    }

    private static Vector3 Interpolate(Vector3[] line, float[] distance, int i, float at)
    {
        float span = distance[i + 1] - distance[i];
        return span > 1e-6f ? Vector3.Lerp(line[i], line[i + 1], Math.Clamp((at - distance[i]) / span, 0, 1)) : line[i];
    }
}
