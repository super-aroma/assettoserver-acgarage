using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Ai;

/// <summary>Which spline points lie inside a tunnel (AiParams.Tunnels): AI cars switch their headlights on there.</summary>
public class AiTunnels
{
    // Same tunnel only: a road passing above or below doesn't count
    private const float MaxHeightDifference = 8;
    private const float CellSize = 100;

    private readonly BitArray _inside;

    public AiTunnels(AiSpline spline, ACServerConfiguration configuration)
    {
        var aiParams = configuration.Extra.AiParams;
        var points = spline.Points;
        _inside = new BitArray(points.Length);
        if (aiParams.Tunnels is not { Count: > 0 }) return;

        var cells = BuildCells(aiParams.Tunnels, aiParams.TunnelHalfWidthMeters);
        int count = 0;
        for (int i = 0; i < points.Length; i++)
        {
            if (!IsInside(points[i].Position, cells, aiParams.TunnelHalfWidthMeters)) continue;
            _inside[i] = true;
            count++;
        }
        Log.Information("Tunnels for AI headlights: {TunnelCount}, {PointCount} spline points inside", aiParams.Tunnels.Count, count);
    }

    public bool Contains(int pointId) => pointId >= 0 && pointId < _inside.Length && _inside[pointId];

    /// <summary>For a single position, see <see cref="AiTunnels(AiSpline, ACServerConfiguration)"/></summary>
    public static bool IsInside(Vector3 position, IReadOnlyList<List<float>> tunnels, float halfWidth)
        => IsInside(position, BuildCells(tunnels, halfWidth), halfWidth);

    private static (int, int) Cell(float x, float z) => ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    private static Dictionary<(int, int), List<(Vector3 A, Vector3 B)>> BuildCells(IReadOnlyList<List<float>> tunnels, float halfWidth)
    {
        var cells = new Dictionary<(int, int), List<(Vector3, Vector3)>>();
        foreach (var axis in tunnels)
        {
            for (int i = 0; i + 5 < axis.Count; i += 3)
            {
                var a = new Vector3(axis[i], axis[i + 1], axis[i + 2]);
                var b = new Vector3(axis[i + 3], axis[i + 4], axis[i + 5]);
                var min = Cell(MathF.Min(a.X, b.X) - halfWidth, MathF.Min(a.Z, b.Z) - halfWidth);
                var max = Cell(MathF.Max(a.X, b.X) + halfWidth, MathF.Max(a.Z, b.Z) + halfWidth);
                for (int x = min.Item1; x <= max.Item1; x++)
                {
                    for (int z = min.Item2; z <= max.Item2; z++)
                    {
                        if (!cells.TryGetValue((x, z), out var list)) cells[(x, z)] = list = [];
                        list.Add((a, b));
                    }
                }
            }
        }
        return cells;
    }

    private static bool IsInside(Vector3 position, Dictionary<(int, int), List<(Vector3 A, Vector3 B)>> cells, float halfWidth)
    {
        if (!cells.TryGetValue(Cell(position.X, position.Z), out var segments)) return false;
        foreach (var (a, b) in segments)
        {
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float lengthSquared = dx * dx + dz * dz;
            if (lengthSquared <= 0) continue;
            // No round ends: the tunnel starts and ends at its portals. A little overlap between the segments of a bend
            float t = ((position.X - a.X) * dx + (position.Z - a.Z) * dz) / lengthSquared;
            float overlap = 0.5f / MathF.Sqrt(lengthSquared);
            if (t < -overlap || t > 1 + overlap) continue;
            float px = position.X - a.X - t * dx, pz = position.Z - a.Z - t * dz;
            if (px * px + pz * pz <= halfWidth * halfWidth && MathF.Abs(position.Y - a.Y - t * (b.Y - a.Y)) <= MaxHeightDifference) return true;
        }
        return false;
    }
}

/// <summary>Headlights of one car: on a moment after driving into a tunnel, off again a moment after driving out.</summary>
public struct TunnelLights
{
    private long _changeAt;

    public bool On { get; private set; }

    /// <summary>A newly spawned car already has them on inside a tunnel</summary>
    public void Reset(bool inside)
    {
        On = inside;
        _changeAt = 0;
    }

    public void Update(bool inside, long now, float onDelaySeconds, float offDelaySeconds)
    {
        if (inside == On)
        {
            _changeAt = 0;
            return;
        }
        if (_changeAt == 0) _changeAt = now + (long)((inside ? onDelaySeconds : offDelaySeconds) * 1000);
        if (now < _changeAt) return;
        On = inside;
        _changeAt = 0;
    }
}
