using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace AssettoServer.Server.Navi;

public sealed record NaviLandmarkPoint(string Name, Vector3 Position, float HeadingDegrees);

/// <summary>A destination of the navi: one GROUP of [TELEPORT_DESTINATIONS] with its points (the places a car can be put)</summary>
public sealed class NaviLandmark
{
    /// <summary>The GROUP as written: other tools read the same list, and the annotation finds its names by it</summary>
    public required string Group { get; init; }
    /// <summary>PA, ST or SP as FastTravelPlugin has them, for the icon</summary>
    public string Type { get; set; } = NaviLandmarks.DefaultType;
    public List<NaviLandmarkPoint> Points { get; } = [];
    public string? Ja { get; set; }
    public string? Kana { get; set; }
    public string? En { get; set; }
    public string? Clip { get; set; }
}

/// <summary>
/// ACGarage (Navi): the landmark list. It is the [TELEPORT_DESTINATIONS] section of the CSP extra options (the list
/// FastTravelPlugin, Comfy Map and CSP's chat app read), from csp_extra_options.ini or from a file of the navi's own
/// for servers that don't want CSP's teleport button.
/// </summary>
public static partial class NaviLandmarks
{
    public const string Section = "TELEPORT_DESTINATIONS";
    public const string DefaultType = "SP";

    [GeneratedRegex(@"^POINT_(\d+)(?:_(POS|HEADING|GROUP|TYPE))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();

    private sealed class RawPoint
    {
        public string? Name;
        public Vector3? Position;
        public float Heading;
        public string? Group;
        public string? Type;
    }

    /// <summary>
    /// Reads every [TELEPORT_DESTINATIONS] section of the text. Forgiving, as the lists going around are typed by
    /// hand: keys it doesn't know are skipped (the published SRP list has POOINT_17_TYPE and POINTS_28_TYPE), a point
    /// without a type takes the type of its group, a point without a group is a landmark of its own, headings are
    /// taken modulo 360, a point without a position is left out.
    /// </summary>
    public static List<NaviLandmark> Parse(string? ini)
    {
        var points = new SortedDictionary<int, RawPoint>();
        bool inSection = false;
        foreach (string raw in (ini ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[')
            {
                int end = line.IndexOf(']');
                inSection = end > 0 && line[1..end].Trim().Equals(Section, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            int equals = line.IndexOf('=');
            if (!inSection || equals <= 0) continue;
            var match = KeyRegex().Match(line[..equals].Trim());
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) continue;

            string value = line[(equals + 1)..].Trim().Trim('"', '\'').Trim();
            if (!points.TryGetValue(index, out var point)) points[index] = point = new RawPoint();
            switch (match.Groups[2].Value.ToUpperInvariant())
            {
                case "":
                    point.Name = value;
                    break;
                case "POS":
                    point.Position = ParsePosition(value);
                    break;
                case "HEADING":
                    if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float heading) && float.IsFinite(heading))
                        point.Heading = (heading % 360 + 360) % 360;
                    break;
                case "GROUP":
                    point.Group = value;
                    break;
                case "TYPE":
                    point.Type = value.ToUpperInvariant();
                    break;
            }
        }

        var landmarks = new List<NaviLandmark>();
        var byGroup = new Dictionary<string, NaviLandmark>(StringComparer.OrdinalIgnoreCase);
        var typed = new HashSet<NaviLandmark>();
        foreach (var (index, point) in points)
        {
            if (point.Position is not { } position) continue;
            string name = string.IsNullOrEmpty(point.Name) ? $"Point {index}" : point.Name;
            string group = string.IsNullOrEmpty(point.Group) ? name : point.Group;
            if (!byGroup.TryGetValue(group, out var landmark))
            {
                landmark = new NaviLandmark { Group = group };
                byGroup[group] = landmark;
                landmarks.Add(landmark);
            }

            landmark.Points.Add(new NaviLandmarkPoint(name, position, point.Heading));
            // The first point of the group that has a type decides for all of them
            if (!string.IsNullOrEmpty(point.Type) && typed.Add(landmark)) landmark.Type = point.Type;
        }

        return landmarks;
    }

    private static Vector3? ParsePosition(string value)
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3) return null;
        Span<float> v = stackalloc float[3];
        for (int i = 0; i < 3; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !float.IsFinite(v[i])) return null;
        }

        return new Vector3(v[0], v[1], v[2]);
    }

    /// <summary>Lists joined, the first one wins for a group that is in both; then the names of the annotation, by group</summary>
    public static List<NaviLandmark> Merge(NaviAnnotationFile? names, params List<NaviLandmark>[] lists)
    {
        var result = new List<NaviLandmark>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists)
        {
            foreach (var landmark in list)
            {
                if (seen.Add(landmark.Group)) result.Add(landmark);
            }
        }

        foreach (var landmark in result)
        {
            landmark.En ??= landmark.Group;
            if (names == null) continue;
            var entry = names.Landmarks.FirstOrDefault(l => l.Key.Equals(landmark.Group, StringComparison.OrdinalIgnoreCase)).Value;
            if (entry == null) continue;
            landmark.Ja = entry.Ja;
            landmark.Kana = entry.Kana;
            landmark.Clip = entry.Clip;
            if (!string.IsNullOrEmpty(entry.En)) landmark.En = entry.En;
        }

        return result;
    }
}
