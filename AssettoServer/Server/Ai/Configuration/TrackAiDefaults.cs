using System;
using System.IO;
using System.Linq;
using Serilog;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AssettoServer.Server.Ai.Configuration;

/// <summary>
/// Traffic settings that come with a track: ai/config.yml can carry AiParams values as comment lines starting with
/// <c>#ai: </c>. They replace the server's defaults on this track only; every value set in extra_cfg.yml wins over them.
/// They are comments so that other AssettoServer versions, which refuse unknown keys in config.yml, still load the track.
/// </summary>
public static class TrackAiDefaults
{
    private const string Prefix = "#ai: ";

    /// <summary>The values as YAML text (the content of AiParams), or null when the track has none.</summary>
    public static string? Read(string trackConfigPath)
    {
        if (!File.Exists(trackConfigPath)) return null;
        var lines = File.ReadLines(trackConfigPath).Where(l => l.StartsWith(Prefix, StringComparison.Ordinal)).Select(l => l[Prefix.Length..]).ToList();
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    /// <summary>extra_cfg.yml with the track's values filled in where it sets none. The first document only.</summary>
    public static string Merge(string extraCfg, string trackAiParams)
    {
        YamlMappingNode? track;
        try
        {
            track = Root(trackAiParams);
        }
        catch (YamlException ex)
        {
            Log.Warning(ex, "The track's traffic settings (ai/config.yml) can't be read, using the server's defaults");
            return extraCfg;
        }
        if (track == null) return extraCfg;

        var extra = Root(extraCfg) ?? new YamlMappingNode();
        var key = new YamlScalarNode("AiParams");
        if (extra.Children.TryGetValue(key, out var ai) && ai is YamlMappingNode aiParams)
            Fill(aiParams, track);
        else
            extra.Children[key] = track;

        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(extra)).Save(writer, false);
        return writer.ToString();
    }

    private static YamlMappingNode? Root(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
    }

    private static void Fill(YamlMappingNode target, YamlMappingNode defaults)
    {
        foreach (var (key, value) in defaults.Children)
        {
            if (!target.Children.TryGetValue(key, out var existing))
                target.Children[key] = value;
            else if (existing is YamlMappingNode existingMap && value is YamlMappingNode valueMap)
                Fill(existingMap, valueMap);
        }
    }
}
