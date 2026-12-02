using System;
using System.Collections.Generic;

namespace AssettoServer.Server.Navi;

/// <summary>A way through the graph: the edges in driving order, from a distance into the first to a distance into the last</summary>
public sealed record RoutePath(int[] Edges, RoadSnap From, RoadSnap To, float Seconds);

/// <summary>
/// Quickest way on a <see cref="RoadGraph"/>: Dijkstra over the edges. An edge leads only to the edges its lanes lead
/// to, so one-way roads and junctions are followed as the AI traffic drives them; inside an edge the car may change
/// lanes. Time is length by speed class (ramps are slower), or by the speed the annotation gives a route.
/// </summary>
public sealed class NaviRouter
{
    public const float RoadKph = 80;
    public const float RampKph = 50;
    /// <summary>
    /// A destination beside the road counts as this many metres of driving per metre. Of the roads near a pin the
    /// nearest wins, unless another one saves a real detour (the other carriageway instead of a lap of the loop)
    /// </summary>
    private const float OffRoadFactor = 30;

    private readonly RoadGraph _graph;
    private readonly float[] _secondsPerMeter;

    /// <param name="speedKph">Speed of an edge, 0 or less for its class</param>
    public NaviRouter(RoadGraph graph, Func<int, float>? speedKph = null)
    {
        _graph = graph;
        _secondsPerMeter = new float[graph.EdgeCount];
        for (int e = 0; e < graph.EdgeCount; e++)
        {
            float kph = speedKph?.Invoke(e) ?? 0;
            if (kph <= 0) kph = (graph.EdgeFlags[e] & RoadEdgeFlags.Ramp) != 0 ? RampKph : RoadKph;
            _secondsPerMeter[e] = 3.6f / kph;
        }
    }

    public float SecondsPerMeter(int edge) => _secondsPerMeter[edge];

    /// <summary>The quickest way to one of the targets, null when none can be reached in the driving direction</summary>
    public RoutePath? Find(RoadSnap from, IReadOnlyList<RoadSnap> targets)
    {
        if (targets.Count == 0 || (uint)from.Edge >= (uint)_graph.EdgeCount) return null;

        int count = _graph.EdgeCount;
        // Time to the start of each edge
        var cost = new float[count];
        Array.Fill(cost, float.PositiveInfinity);
        // The edge before; ~edge when that edge was the start of the route (entered at 'from', not at its start)
        var previous = new int[count];
        var settled = new bool[count];
        var queue = new PriorityQueue<int, float>();

        int target = -1;
        float best = float.PositiveInfinity;
        bool direct = false;

        // Ahead on the edge the route starts on
        for (int t = 0; t < targets.Count; t++)
        {
            if (targets[t].Edge != from.Edge || targets[t].Offset < from.Offset - 0.01f) continue;
            float total = Math.Max(0, targets[t].Offset - from.Offset) * _secondsPerMeter[from.Edge] + Penalty(targets[t]);
            if (total < best) (best, target, direct) = (total, t, true);
        }

        float toEnd = Math.Max(0, _graph.EdgeLength[from.Edge] - from.Offset) * _secondsPerMeter[from.Edge];
        foreach (int next in _graph.Out(from.Edge))
        {
            if (toEnd >= cost[next]) continue;
            cost[next] = toEnd;
            previous[next] = ~from.Edge;
            queue.Enqueue(next, toEnd);
        }

        while (queue.TryDequeue(out int edge, out float at))
        {
            if (settled[edge] || at > cost[edge]) continue;
            if (at >= best) break;
            settled[edge] = true;

            for (int t = 0; t < targets.Count; t++)
            {
                if (targets[t].Edge != edge) continue;
                float total = at + targets[t].Offset * _secondsPerMeter[edge] + Penalty(targets[t]);
                if (total < best) (best, target, direct) = (total, t, false);
            }

            float end = at + _graph.EdgeLength[edge] * _secondsPerMeter[edge];
            foreach (int next in _graph.Out(edge))
            {
                if (settled[next] || end >= cost[next]) continue;
                cost[next] = end;
                previous[next] = edge;
                queue.Enqueue(next, end);
            }
        }

        if (target < 0) return null;

        var to = targets[target];
        var edges = new List<int> { to.Edge };
        if (!direct)
        {
            for (int edge = to.Edge;;)
            {
                int before = previous[edge];
                if (before < 0)
                {
                    edges.Add(~before);
                    break;
                }

                edges.Add(before);
                edge = before;
            }

            edges.Reverse();
        }

        return new RoutePath(edges.ToArray(), from, to, best - Penalty(to));
    }

    private float Penalty(RoadSnap target) => target.Distance * OffRoadFactor * 3.6f / RoadKph;
}
