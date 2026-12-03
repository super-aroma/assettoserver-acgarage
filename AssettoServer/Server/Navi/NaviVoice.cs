using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>
/// One voice pack of the navi: a folder
/// <code>
/// navi/voice/&lt;pack&gt;/manifest.json
/// navi/voice/&lt;pack&gt;/clips/&lt;clip id&gt;.mp3      (or .wav, "format": "wav" in the manifest)
/// navi/voice/&lt;pack&gt;/CREDITS.txt
/// </code>
/// manifest.json: { "id", "name", "language", "credit", "version", "loudness", "format", "fallback",
/// "clips": { "&lt;clip id&gt;": { "text": "...", "ms": 1830 }, ... } }. The id of the pack is the name of its folder.
/// A clip counts when the manifest lists it and its file is there.
/// </summary>
public sealed partial class NaviVoicePack
{
    public const string Mp3 = "mp3";
    public const string Wav = "wav";

    [GeneratedRegex(@"^[a-z0-9_]+(\.[a-z0-9_]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ClipIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackIdRegex();

    public required string Id { get; init; }
    public required string Folder { get; init; }
    public string Name { get; init; } = "";
    public string Language { get; init; } = "ja";
    public string Credit { get; init; } = "";
    public int Version { get; init; }
    public string Format { get; init; } = Mp3;
    /// <summary>Pack the clips this one lacks are taken from, empty for none</summary>
    public string Fallback { get; init; } = "";
    /// <summary>Clip id to its length in milliseconds (0 when the manifest doesn't say)</summary>
    public required IReadOnlyDictionary<string, int> Clips { get; init; }
    /// <summary>
    /// Stands for this pack's own manifest and clip files. What the players get under a pack also comes from its
    /// fallback: the revision their addresses carry is <see cref="NaviVoice.Revision"/>.
    /// </summary>
    public required string OwnRevision { get; init; }
    /// <summary>The kind of audio of the clips (<see cref="NaviAudio.Kind"/> of the first one), empty when unknown</summary>
    public string Audio { get; init; } = "";

    public string ContentType => Format == Wav ? "audio/wav" : "audio/mpeg";

    public static bool IsClipId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && ClipIdRegex().IsMatch(id);
    public static bool IsPackId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && PackIdRegex().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    public string ClipPath(string id) => Path.Join(Folder, "clips", $"{id}.{Format}");

    /// <summary>Reads a pack folder, null when it has no manifest that can be read</summary>
    public static NaviVoicePack? Load(string folder)
    {
        string path = Path.Join(folder, "manifest.json");
        if (!File.Exists(path)) return null;

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = json.RootElement;
            string id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            if (!IsPackId(id)) return null;

            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            string format = Text("format").ToLowerInvariant() == Wav ? Wav : Mp3;
            var clips = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var hasher = new XxHash64();
            int listed = 0;
            if (root.TryGetProperty("clips", out var list) && list.ValueKind == JsonValueKind.Object)
            {
                foreach (var clip in list.EnumerateObject())
                {
                    listed++;
                    if (!IsClipId(clip.Name)) continue;
                    var file = new FileInfo(Path.Join(folder, "clips", $"{clip.Name}.{format}"));
                    if (!file.Exists || file.Length == 0) continue;
                    int ms = clip.Value.ValueKind == JsonValueKind.Object && clip.Value.TryGetProperty("ms", out var length) && length.TryGetInt32(out int value) ? Math.Max(0, value)
                        : clip.Value.ValueKind == JsonValueKind.Number && clip.Value.TryGetInt32(out int plain) ? Math.Max(0, plain) : 0;
                    clips[clip.Name] = ms;
                    // The length too: the script times the voice by it
                    hasher.Append(Encoding.UTF8.GetBytes($"{clip.Name}:{ms}:{file.Length}:{file.LastWriteTimeUtc.Ticks};"));
                }
            }

            int version = root.TryGetProperty("version", out var v) && v.TryGetInt32(out int number) ? number : 0;
            string fallback = Text("fallback");
            hasher.Append(Encoding.UTF8.GetBytes($"{id}\n{version}\n{format}\n{fallback}\n{Text("name")}\n{Text("language")}\n{Text("credit")}"));
            if (clips.Count < listed) Log.Warning("Navi: voice pack {Pack}: {Missing} of {Listed} clips of the manifest have no file", id, listed - clips.Count, listed);

            return new NaviVoicePack
            {
                Id = id,
                Folder = folder,
                Name = Text("name"),
                Language = Text("language") is { Length: > 0 } language ? language : "ja",
                Credit = Text("credit"),
                Version = version,
                Format = format,
                Fallback = IsPackId(fallback) && fallback != id ? fallback : "",
                Clips = clips,
                OwnRevision = Convert.ToHexString(hasher.GetCurrentHash()),
                Audio = clips.Count > 0 ? NaviAudio.Kind(File.ReadAllBytes(Path.Join(folder, "clips", $"{clips.Keys.First()}.{format}")), format) : ""
            };
        }
        catch (Exception ex)
        {
            // A broken pack must not stop the server: the navi then shows its guidance without speaking
            Log.Warning(ex, "Navi: voice pack {Path} can't be read", path);
            return null;
        }
    }
}

/// <summary>
/// ACGarage (Navi): the voice packs of this server. Serves the manifest (which clips there are and how long they
/// are), single clips, and a sentence as one file: the clips of the sentence joined, so the script plays it with one
/// player and without gaps. Without a pack nothing is served and the script shows the guidance only.
/// </summary>
public sealed class NaviVoice
{
    public const string DefaultPack = "default";
    /// <summary>Clips of one sentence at most</summary>
    public const int MaxSentenceClips = 12;
    /// <summary>Joined sentences kept in memory (a few hundred distinct ones exist in practice)</summary>
    public const long CacheBytes = 64 * 1024 * 1024;

    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, NaviVoicePack> _packs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _revisions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _sentences = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, byte[] Bytes)> _sentenceOrder = new();
    private readonly object _lock = new();
    private readonly long _cacheBytes;
    private long _sentenceBytes;

    /// <summary>The pack the players get, null when the server has none</summary>
    public NaviVoicePack? Pack { get; }
    public IReadOnlyCollection<NaviVoicePack> Packs => _packs.Values;

    /// <param name="roots">Folders that hold pack folders; a pack of an earlier root hides the one of the same name in a later root</param>
    /// <param name="wanted">Navi.VoicePack: empty for "default", else the first pack by name</param>
    public NaviVoice(IEnumerable<string> roots, string? wanted, long cacheBytes = CacheBytes)
    {
        _cacheBytes = cacheBytes;
        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (string folder in Directory.GetDirectories(root).OrderBy(f => f, StringComparer.Ordinal))
            {
                string id = Path.GetFileName(folder);
                if (_packs.ContainsKey(id) || NaviVoicePack.Load(folder) is not { } pack) continue;
                _packs[id] = pack;
            }
        }

        if (!string.IsNullOrEmpty(wanted))
        {
            Pack = Find(wanted);
            if (Pack == null) Log.Warning("Navi: voice pack {Pack} not found (navi/voice/{Pack}/manifest.json), the guidance is shown but not spoken", wanted, wanted);
        }
        else
        {
            Pack = Find(DefaultPack) ?? _packs.Values.OrderBy(p => p.Id, StringComparer.Ordinal).FirstOrDefault();
        }

        foreach (var pack in _packs.Values)
        {
            var hasher = new XxHash64();
            foreach (var source in Chain(pack)) hasher.Append(Encoding.UTF8.GetBytes($"{source.Id}:{source.OwnRevision};"));
            _revisions[pack.Id] = Convert.ToHexString(hasher.GetCurrentHash());
        }
    }

    /// <summary>
    /// Stands for everything the players get under this pack: its manifest and clips and those of the packs it falls
    /// back to. Addresses with it can be cached for good: a change to any of these packs gives another revision.
    /// </summary>
    public string Revision(NaviVoicePack pack) => _revisions.TryGetValue(pack.Id, out string? revision) ? revision : pack.OwnRevision;

    /// <summary>
    /// Can any sentence of the pack's clips and its fallback's be joined into one file: only when they are the same
    /// kind of audio. If not, the script is told to play clip by clip (info: say).
    /// </summary>
    public bool CanJoin(NaviVoicePack pack)
    {
        var kinds = Chain(pack).Where(p => p.Clips.Count > 0).Select(p => p.Audio).ToList();
        return kinds.Count <= 1 || kinds.All(k => k.Length > 0 && k == kinds[0]);
    }

    public NaviVoicePack? Find(string? id) => id != null && NaviVoicePack.IsPackId(id) && _packs.TryGetValue(id, out var pack) ? pack : null;

    /// <summary>The pack and the packs it falls back to, in order (a pack is never visited twice)</summary>
    private IEnumerable<NaviVoicePack> Chain(NaviVoicePack pack)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var current = pack; current != null && seen.Add(current.Id); current = Find(current.Fallback))
        {
            // Clips of another format can't be joined with this pack's, and the script asks for one format
            if (current.Format == pack.Format) yield return current;
        }
    }

    /// <summary>The file of a clip: the pack's own, else its fallback's</summary>
    public string? ClipFile(NaviVoicePack pack, string clip)
    {
        if (!NaviVoicePack.IsClipId(clip)) return null;
        foreach (var source in Chain(pack))
        {
            if (source.Clips.ContainsKey(clip)) return source.ClipPath(clip);
        }

        return null;
    }

    /// <summary>
    /// What the script needs of the pack: its names and every clip it can ask for (the pack's and its fallback's)
    /// with its length in milliseconds.
    /// </summary>
    public byte[] Manifest(NaviVoicePack pack)
    {
        lock (_lock)
        {
            if (_manifests.TryGetValue(pack.Id, out var known)) return known;
        }

        var clips = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in Chain(pack))
        {
            foreach (var (id, ms) in source.Clips) clips.TryAdd(id, ms);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, Options))
        {
            w.WriteStartObject();
            w.WriteString("id", pack.Id);
            w.WriteString("name", pack.Name);
            w.WriteString("language", pack.Language);
            w.WriteString("credit", pack.Credit);
            w.WriteNumber("version", pack.Version);
            w.WriteString("format", pack.Format);
            w.WriteString("rev", Revision(pack));
            w.WriteString("fallback", pack.Fallback);
            w.WriteStartObject("clips");
            foreach (var (id, ms) in clips) w.WriteNumber(id, ms);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        byte[] bytes = buffer.WrittenSpan.ToArray();
        lock (_lock) _manifests[pack.Id] = bytes;
        return bytes;
    }

    /// <summary>How many clips the script can ask this pack for</summary>
    public int ClipCount(NaviVoicePack pack) => Chain(pack).SelectMany(p => p.Clips.Keys).Distinct(StringComparer.Ordinal).Count();

    /// <summary>
    /// A sentence as one file: its clips joined in order. One voice when one pack has the whole sentence: the asked
    /// pack, else its fallback. Else every clip from the first of them that has it (two voices rather than nothing:
    /// names of one's own over a base pack). Null when a clip is in no pack, when an id is not a clip id, when there
    /// are too many, or when the clips are not the same kind of audio.
    /// </summary>
    public byte[]? Say(NaviVoicePack pack, IReadOnlyList<string> clips)
    {
        if (clips.Count == 0 || clips.Count > MaxSentenceClips || clips.Any(c => !NaviVoicePack.IsClipId(c))) return null;
        var whole = Chain(pack).FirstOrDefault(p => clips.All(p.Clips.ContainsKey));
        var sources = new NaviVoicePack[clips.Count];
        for (int i = 0; i < clips.Count; i++)
        {
            if ((whole ?? Chain(pack).FirstOrDefault(p => p.Clips.ContainsKey(clips[i]))) is not { } source) return null;
            sources[i] = source;
        }

        string key = whole != null ? whole.Id + "|" + string.Join(',', clips) : string.Join(',', clips.Select((c, i) => sources[i].Id + ":" + c));
        lock (_lock)
        {
            if (_sentences.TryGetValue(key, out var node))
            {
                _sentenceOrder.Remove(node);
                _sentenceOrder.AddLast(node);
                return node.Value.Bytes;
            }
        }

        byte[] joined;
        try
        {
            var parts = clips.Select((c, i) => File.ReadAllBytes(sources[i].ClipPath(c))).ToList();
            bool wav = pack.Format == NaviVoicePack.Wav;
            // Frames of another sample rate in the middle of a file would be played at the wrong speed
            if (whole == null && !wav && parts.Select(part => NaviAudio.Kind(part, pack.Format)).Distinct().Count() != 1) return null;
            if ((wav ? NaviAudio.JoinWav(parts) : NaviAudio.JoinMp3(parts)) is not { } bytes) return null;
            joined = bytes;
        }
        catch (IOException)
        {
            // A clip removed while the server runs
            return null;
        }

        lock (_lock)
        {
            if (!_sentences.ContainsKey(key))
            {
                _sentences[key] = _sentenceOrder.AddLast((key, joined));
                _sentenceBytes += joined.Length;
                while (_sentenceBytes > _cacheBytes && _sentenceOrder.First is { } oldest && oldest.Value.Key != key)
                {
                    _sentenceBytes -= oldest.Value.Bytes.Length;
                    _sentences.Remove(oldest.Value.Key);
                    _sentenceOrder.RemoveFirst();
                }
            }
        }

        return joined;
    }
}

/// <summary>Joins the clips of a sentence into one file</summary>
public static class NaviAudio
{
    private static readonly int[] BitratesV1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] BitratesV2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] RatesV1 = [44100, 48000, 32000];

    /// <summary>
    /// MP3: the frames of the clips one after another. Tags (ID3v2 at the start, ID3v1 at the end) and the encoder's
    /// info frame are left out: in the middle of a file a player would take them for noise or for a frame of silence.
    /// The clips must share sample rate and channels (the pack's builder sees to that).
    /// </summary>
    public static byte[] JoinMp3(IReadOnlyList<byte[]> clips)
    {
        var buffer = new ArrayBufferWriter<byte>(clips.Sum(c => c.Length));
        foreach (byte[] clip in clips) buffer.Write(Mp3Frames(clip));
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The audio frames of an MP3 file</summary>
    public static ReadOnlySpan<byte> Mp3Frames(ReadOnlySpan<byte> file)
    {
        int start = 0, end = file.Length;
        // ID3v2: "ID3", version (2), flags (1), size (4 bytes of 7 bits), then the tag; 10 more bytes with a footer
        while (end - start >= 10 && file[start] == 'I' && file[start + 1] == 'D' && file[start + 2] == '3')
        {
            int size = (file[start + 6] & 0x7F) << 21 | (file[start + 7] & 0x7F) << 14 | (file[start + 8] & 0x7F) << 7 | file[start + 9] & 0x7F;
            int total = 10 + size + ((file[start + 5] & 0x10) != 0 ? 10 : 0);
            if (total > end - start) break;
            start += total;
        }

        // ID3v1: the last 128 bytes, "TAG"
        if (end - start >= 128 && file[end - 128] == 'T' && file[end - 127] == 'A' && file[end - 126] == 'G') end -= 128;

        // Up to the first frame (padding after the tag)
        int first = start;
        while (first + 4 <= end && FrameLength(file[first..end]) == 0) first++;
        if (first + 4 > end) return file[start..end];
        start = first;

        // "Xing" or "Info" (after the side information) or "VBRI" in the first frame: not audio
        int length = FrameLength(file[start..end]);
        if (length > 0 && start + length <= end)
        {
            var frame = file.Slice(start, length);
            if (frame.IndexOf("Xing"u8) is >= 4 and <= 40 || frame.IndexOf("Info"u8) is >= 4 and <= 40 || frame.IndexOf("VBRI"u8) is >= 4 and <= 40) start += length;
        }

        return file[start..end];
    }

    /// <summary>Length in bytes of the MPEG audio layer III frame that starts here, 0 when this is no frame header</summary>
    public static int FrameLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0) return 0;
        int version = data[1] >> 3 & 3, layer = data[1] >> 1 & 3;
        int bitrateIndex = data[2] >> 4, rateIndex = data[2] >> 2 & 3, padding = data[2] >> 1 & 1;
        // Version 1 is reserved; layer III only; no free or bad bitrate
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3) return 0;

        bool v1 = version == 3;
        int bitrate = (v1 ? BitratesV1 : BitratesV2)[bitrateIndex] * 1000;
        int rate = RatesV1[rateIndex] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        return (v1 ? 144 : 72) * bitrate / rate + padding;
    }

    /// <summary>
    /// What clips must have in common to follow each other in one file. MP3: version, sample rate and mono or stereo
    /// of the first frame; WAV: the format chunk. Empty when the file is neither.
    /// </summary>
    public static string Kind(byte[] file, string format)
    {
        if (format == NaviVoicePack.Wav) return TryWav(file, out var fmt, out _) ? Convert.ToHexString(fmt.Span) : "";
        var frames = Mp3Frames(file);
        return FrameLength(frames) > 0 ? $"{frames[1] >> 3 & 3}:{frames[2] >> 2 & 3}:{(frames[3] >> 6 == 3 ? 1 : 2)}" : "";
    }

    /// <summary>WAV: one header and the samples of all clips. Null when a clip is no WAV file or the formats differ</summary>
    public static byte[]? JoinWav(IReadOnlyList<byte[]> clips)
    {
        byte[]? format = null;
        var samples = new List<ReadOnlyMemory<byte>>();
        long total = 0;
        foreach (byte[] clip in clips)
        {
            if (!TryWav(clip, out var fmt, out var data)) return null;
            if (format == null) format = fmt.ToArray();
            else if (!fmt.Span.SequenceEqual(format)) return null;
            samples.Add(data);
            total += data.Length;
        }

        if (format == null || total > int.MaxValue - 64) return null;

        byte[] result = new byte[12 + 8 + format.Length + 8 + total];
        var span = result.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], result.Length - 8);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], format.Length);
        format.CopyTo(span[20..]);
        int at = 20 + format.Length;
        "data"u8.CopyTo(span[at..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[(at + 4)..], (int)total);
        at += 8;
        foreach (var data in samples)
        {
            data.Span.CopyTo(span[at..]);
            at += data.Length;
        }

        return result;
    }

    private static bool TryWav(byte[] file, out ReadOnlyMemory<byte> format, out ReadOnlyMemory<byte> data)
    {
        format = data = default;
        var span = file.AsSpan();
        if (span.Length < 12 || !span[..4].SequenceEqual("RIFF"u8) || !span.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;

        bool hasFormat = false, hasData = false;
        int at = 12;
        while (at + 8 <= span.Length)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(span[(at + 4)..]);
            int start = at + 8;
            if (size < 0) return false;
            // A data chunk that says more than the file has (a file cut short, or written as a stream): what is there
            int length = Math.Min(size, span.Length - start);
            if (span.Slice(at, 4).SequenceEqual("fmt "u8) && !hasFormat)
            {
                format = file.AsMemory(start, length);
                hasFormat = true;
            }
            else if (span.Slice(at, 4).SequenceEqual("data"u8) && !hasData)
            {
                data = file.AsMemory(start, length);
                hasData = true;
            }

            if (size > span.Length - start) break;
            // Chunks are padded to even sizes
            at = start + size + (size & 1);
        }

        return hasFormat && hasData && format.Length >= 16;
    }
}
