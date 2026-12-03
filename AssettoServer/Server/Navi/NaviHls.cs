using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AssettoServer.Server.Navi;

/// <summary>A byte range of a resource (EXT-X-BYTERANGE, EXT-X-MAP's BYTERANGE)</summary>
public readonly record struct HlsRange(long Offset, long Length);

/// <summary>The init segment of fragmented MP4 (EXT-X-MAP)</summary>
public sealed record HlsMap(Uri Uri, HlsRange? Range);

/// <param name="Gap">EXT-X-GAP: the segment is missing and must not be fetched</param>
public sealed record HlsSegment(long Sequence, Uri Uri, double Duration, bool Discontinuity, HlsRange? Range, HlsMap? Map, bool Gap = false);

/// <summary>One variant of a master playlist (EXT-X-STREAM-INF)</summary>
public sealed record HlsVariant(Uri Uri, long Bandwidth, string? Codecs, string? AudioGroup)
{
    private static readonly string[] OtherAudio = ["ac-3", "ec-3", "ac-4", "opus", "flac", "alac", "dtsc", "dtse", "dtsh", "dtsl", "mhm1", "mha1"];

    public IEnumerable<string> CodecList => (Codecs ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(c => c.ToLowerInvariant());
    /// <summary>AAC or MPEG audio (mp4a.40.x, mp4a.67, mp4a.6b, ...)</summary>
    public bool HasOurAudio => CodecList.Any(c => c.StartsWith("mp4a.", StringComparison.Ordinal));
    public bool HasVideo => CodecList.Any(c => !c.StartsWith("mp4a.", StringComparison.Ordinal) && !OtherAudio.Any(c.StartsWith) && !c.StartsWith("wvtt", StringComparison.Ordinal) && !c.StartsWith("stpp", StringComparison.Ordinal));
    public bool KnownCodecs => !string.IsNullOrWhiteSpace(Codecs);
}

/// <summary>An audio rendition of a master playlist (EXT-X-MEDIA:TYPE=AUDIO)</summary>
public sealed record HlsRendition(Uri? Uri, string GroupId, string? Name, bool Default, bool AutoSelect);

/// <summary>
/// ACGarage (Navi radio relay): an HLS playlist as far as the relay needs it. A master playlist lists variants and
/// audio renditions; a media playlist the segments, numbered from its media sequence. Encryption is noted, not
/// handled: the relay refuses encrypted streams.
/// </summary>
public sealed class HlsPlaylist
{
    public bool IsMaster => Variants.Count > 0;
    public List<HlsVariant> Variants { get; } = [];
    public List<HlsRendition> Audio { get; } = [];
    public double TargetDuration { get; private set; }
    public long MediaSequence { get; private set; }
    public List<HlsSegment> Segments { get; } = [];
    public bool EndList { get; private set; }
    /// <summary>The METHOD of an EXT-X-KEY (or EXT-X-SESSION-KEY) other than NONE, null when nothing is encrypted</summary>
    public string? Encryption { get; private set; }

    public long LastSequence => Segments.Count > 0 ? Segments[^1].Sequence : MediaSequence - 1;

    /// <summary>The playlist at <paramref name="address"/> (after redirects: the address its relative URIs are resolved against)</summary>
    public static HlsPlaylist Parse(string text, Uri address)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var lines = text.Split('\n');
        if (lines.Length == 0 || !lines[0].TrimEnd('\r', ' ', '\t').Equals("#EXTM3U", StringComparison.Ordinal))
            throw new NaviRadioException(NaviRadioProblem.NotHls, "not an HLS playlist (no #EXTM3U)");

        var playlist = new HlsPlaylist();
        Dictionary<string, string>? streamInf = null;
        double? duration = null;
        bool discontinuity = false;
        bool gap = false;
        HlsRange? range = null;
        long nextRangeOffset = 0;
        Uri? lastRangeUri = null;
        HlsMap? map = null;
        long sequence = 0;
        bool sequenceSet = false;

        foreach (string raw in lines.Skip(1))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] != '#')
            {
                if (!TryUri(address, line, out var uri)) continue;
                if (streamInf != null)
                {
                    long bandwidth = long.TryParse(streamInf.GetValueOrDefault("BANDWIDTH"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long b) ? b : 0;
                    playlist.Variants.Add(new HlsVariant(uri, bandwidth, streamInf.GetValueOrDefault("CODECS"), streamInf.GetValueOrDefault("AUDIO")));
                    streamInf = null;
                }
                else if (duration is { } d)
                {
                    if (!sequenceSet)
                    {
                        sequence = playlist.MediaSequence;
                        sequenceSet = true;
                    }

                    HlsRange? segmentRange = null;
                    if (range is { } r)
                    {
                        // Without an offset the range follows the previous one of the same resource
                        long offset = r.Offset >= 0 ? r.Offset : (lastRangeUri == uri ? nextRangeOffset : 0);
                        segmentRange = new HlsRange(offset, r.Length);
                        nextRangeOffset = offset + r.Length;
                        lastRangeUri = uri;
                    }

                    playlist.Segments.Add(new HlsSegment(sequence++, uri, d, discontinuity, segmentRange, map, gap));
                    duration = null;
                    discontinuity = false;
                    gap = false;
                    range = null;
                }

                continue;
            }

            int colon = line.IndexOf(':');
            string tag = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? "" : line[(colon + 1)..];
            switch (tag)
            {
                case "#EXT-X-STREAM-INF":
                    streamInf = Attributes(value);
                    break;
                case "#EXT-X-MEDIA":
                {
                    var a = Attributes(value);
                    if (!string.Equals(a.GetValueOrDefault("TYPE"), "AUDIO", StringComparison.OrdinalIgnoreCase)) break;
                    Uri? uri = a.TryGetValue("URI", out string? u) && TryUri(address, u, out var resolved) ? resolved : null;
                    playlist.Audio.Add(new HlsRendition(uri, a.GetValueOrDefault("GROUP-ID") ?? "", a.GetValueOrDefault("NAME"),
                        Yes(a.GetValueOrDefault("DEFAULT")), Yes(a.GetValueOrDefault("AUTOSELECT"))));
                    break;
                }
                case "#EXT-X-KEY":
                case "#EXT-X-SESSION-KEY":
                {
                    string method = Attributes(value).GetValueOrDefault("METHOD") ?? "NONE";
                    if (!method.Equals("NONE", StringComparison.OrdinalIgnoreCase)) playlist.Encryption ??= method;
                    break;
                }
                case "#EXT-X-TARGETDURATION":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double target)) playlist.TargetDuration = target;
                    break;
                case "#EXT-X-MEDIA-SEQUENCE":
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long media) && media >= 0) playlist.MediaSequence = media;
                    break;
                case "#EXTINF":
                {
                    string number = value.Split(',')[0].Trim();
                    duration = double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : 0;
                    break;
                }
                case "#EXT-X-BYTERANGE":
                    range = ParseRange(value);
                    break;
                case "#EXT-X-DISCONTINUITY":
                    discontinuity = true;
                    break;
                case "#EXT-X-GAP":
                    gap = true;
                    break;
                case "#EXT-X-MAP":
                {
                    var a = Attributes(value);
                    if (a.TryGetValue("URI", out string? u) && TryUri(address, u, out var resolved))
                    {
                        var mapRange = a.TryGetValue("BYTERANGE", out string? br) ? ParseRange(br) : null;
                        map = new HlsMap(resolved, mapRange is { } mr ? new HlsRange(Math.Max(0, mr.Offset), mr.Length) : null);
                    }

                    break;
                }
                case "#EXT-X-ENDLIST":
                    playlist.EndList = true;
                    break;
            }
        }

        if (playlist.TargetDuration <= 0) playlist.TargetDuration = playlist.Segments.Count > 0 ? Math.Ceiling(playlist.Segments.Max(s => s.Duration)) : 6;
        return playlist;
    }

    private static bool Yes(string? value) => string.Equals(value, "YES", StringComparison.OrdinalIgnoreCase);

    /// <summary>"length[@offset]"; an offset of -1 means "after the previous range"</summary>
    private static HlsRange? ParseRange(string value)
    {
        var parts = value.Trim().Split('@');
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long length) || length <= 0) return null;
        long offset = -1;
        if (parts.Length > 1 && (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) || offset < 0)) return null;
        return new HlsRange(offset, length);
    }

    /// <summary>http and https only: a playlist can't send the relay to a file or anything else</summary>
    private static bool TryUri(Uri address, string text, out Uri uri)
    {
        if (Uri.TryCreate(address, text.Trim(), out uri!) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) return true;
        uri = null!;
        return false;
    }

    /// <summary>KEY=VALUE,KEY="quoted, value",...</summary>
    public static Dictionary<string, string> Attributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < text.Length)
        {
            int eq = text.IndexOf('=', i);
            if (eq < 0) break;
            string key = text[i..eq].Trim();
            i = eq + 1;
            string value;
            if (i < text.Length && text[i] == '"')
            {
                int end = text.IndexOf('"', i + 1);
                if (end < 0) end = text.Length;
                value = text[(i + 1)..end];
                i = end + 1;
                int comma = text.IndexOf(',', Math.Min(i, text.Length));
                i = comma < 0 ? text.Length : comma + 1;
            }
            else
            {
                int comma = text.IndexOf(',', i);
                if (comma < 0) comma = text.Length;
                value = text[i..comma].Trim();
                i = comma + 1;
            }

            if (key.Length > 0) result.TryAdd(key, value);
        }

        return result;
    }

    /// <summary>The highest bandwidth taken when there is a choice (a variant's peak, container included)</summary>
    public const long PreferredMaxBandwidth = 192_000;

    /// <summary>
    /// Where the audio of a master playlist is: an audio-only variant of AAC or MPEG audio (the highest bandwidth up
    /// to <see cref="PreferredMaxBandwidth"/>, else the lowest); else the audio rendition of the variants (its own
    /// playlist, DEFAULT first); else a variant without CODECS; else the smallest variant with video, whose audio is
    /// taken out of its segments. Null when the stream has no audio the relay can hand on (AC-3, Opus, ...).
    /// </summary>
    public (Uri Uri, string What)? ChooseAudio()
    {
        static HlsVariant ByBandwidth(IEnumerable<HlsVariant> variants)
        {
            var list = variants.OrderBy(v => v.Bandwidth).ToList();
            return list.LastOrDefault(v => v.Bandwidth <= PreferredMaxBandwidth) ?? list[0];
        }

        var audioOnly = Variants.Where(v => v.KnownCodecs && v.HasOurAudio && !v.HasVideo).ToList();
        if (audioOnly.Count > 0)
        {
            var v = ByBandwidth(audioOnly);
            return (v.Uri, $"audio-only variant of {v.Bandwidth / 1000} kbps ({v.Codecs})");
        }

        // Video variants with the audio as a rendition of its own: the group of variants with AAC, else any group
        var groups = Variants.Where(v => v.AudioGroup != null).OrderByDescending(v => v.HasOurAudio).Select(v => v.AudioGroup!).Distinct().ToList();
        foreach (string group in groups)
        {
            var renditions = Audio.Where(r => r.GroupId == group && r.Uri != null).ToList();
            var pick = renditions.FirstOrDefault(r => r.Default) ?? renditions.FirstOrDefault(r => r.AutoSelect) ?? renditions.FirstOrDefault();
            if (pick != null) return (pick.Uri!, $"audio rendition {pick.Name ?? group}");
        }

        var unknown = Variants.Where(v => !v.KnownCodecs).ToList();
        if (unknown.Count > 0)
        {
            var v = ByBandwidth(unknown);
            return (v.Uri, $"variant of {v.Bandwidth / 1000} kbps");
        }

        var muxed = Variants.Where(v => v.HasOurAudio).OrderBy(v => v.Bandwidth).FirstOrDefault();
        if (muxed != null) return (muxed.Uri, $"smallest variant with video, {muxed.Bandwidth / 1000} kbps ({muxed.Codecs})");
        return null;
    }

    /// <summary>
    /// Where a new upstream starts: at the live edge, so many segments back that they hold <paramref name="leadSeconds"/>
    /// (at least one). A playlist with an end is played from its start.
    /// </summary>
    public long StartSequence(double leadSeconds)
    {
        if (Segments.Count == 0) return MediaSequence;
        if (EndList) return Segments[0].Sequence;
        double sum = 0;
        for (int i = Segments.Count - 1; i >= 0; i--)
        {
            sum += Segments[i].Duration;
            if (sum >= leadSeconds) return Segments[i].Sequence;
        }

        return Segments[0].Sequence;
    }
}
