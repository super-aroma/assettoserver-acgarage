using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AssettoServer.Server.Navi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AssettoServer.Tests;

/// <summary>
/// HLS streams for the relay's tests, made with ffmpeg from a tone that rises (so no two AAC frames are alike): the
/// same 12 seconds as MPEG-TS with ADTS AAC, as packed audio (.aac with ID3), as fMP4 and as MPEG-TS with MP3, in
/// segments of about a second. Made once per test run; without ffmpeg the tests that need them are skipped.
/// </summary>
internal static class NaviRadioFixtures
{
    public const string Tone = "aevalsrc=0.5*sin(2*PI*(220+40*t)*t):s=44100:d=12";

    private static readonly Lazy<string?> Made = new(Make);

    /// <summary>The folder of the fixtures, null without ffmpeg</summary>
    public static string? Root => Made.Value;

    public static string RequireRoot()
    {
        if (Root is not { } root) Assert.Ignore("ffmpeg is needed for the HLS fixtures");
        return Root!;
    }

    public static bool HaveFfmpeg => NaviMp3Encoder.IsAvailable("ffmpeg");

    public static (int ExitCode, byte[] Output, string Errors) Ffmpeg(byte[]? input, params string[] arguments)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        var errors = process.StandardError.ReadToEndAsync();
        if (input != null) process.StandardInput.BaseStream.Write(input);
        process.StandardInput.Close();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(true);
            throw new TimeoutException("ffmpeg " + string.Join(' ', arguments));
        }

        copy.Wait();
        return (process.ExitCode, output.ToArray(), errors.Result);
    }

    private static void Run(params string[] arguments)
    {
        var (code, _, errors) = Ffmpeg(null, ["-v", "error", "-y", .. arguments]);
        if (code != 0) throw new InvalidOperationException($"ffmpeg {string.Join(' ', arguments)}: {errors}");
    }

    private static string? Make()
    {
        if (!HaveFfmpeg) return null;
        string root = Path.Join(Path.GetTempPath(), $"acg_navi_radio_{Guid.NewGuid():N}");
        foreach (string folder in new[] { "ts", "fmp4", "mp3ts", "packed" }) Directory.CreateDirectory(Path.Join(root, folder));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
                // Left in the temp folder
            }
        };

        string Where(string path) => Path.Join(root, path);
        Run("-f", "lavfi", "-i", Tone, "-ac", "1", "-c:a", "aac", "-b:a", "64k", Where("source.aac"));
        Run("-f", "lavfi", "-i", Tone, "-ac", "1", "-c:a", "libmp3lame", "-b:a", "64k", Where("source.mp3"));
        Run("-i", Where("source.aac"), "-c", "copy", "-f", "hls", "-hls_time", "1", "-hls_list_size", "0", "-hls_segment_filename", Where("ts/s%03d.ts"), Where("ts/index.m3u8"));
        Run("-i", Where("source.aac"), "-c", "copy", "-bsf:a", "aac_adtstoasc", "-f", "hls", "-hls_time", "1", "-hls_list_size", "0", "-hls_segment_type", "fmp4",
            "-hls_fmp4_init_filename", "init.mp4", "-hls_segment_filename", Where("fmp4/s%03d.m4s"), Where("fmp4/index.m3u8"));
        Run("-i", Where("source.mp3"), "-c", "copy", "-f", "hls", "-hls_time", "1", "-hls_list_size", "0", "-hls_segment_filename", Where("mp3ts/s%03d.ts"), Where("mp3ts/index.m3u8"));
        MakePacked(File.ReadAllBytes(Where("source.aac")), Where("packed"));
        return root;
    }

    /// <summary>Packed audio as Apple's tools make it: each segment an ID3 tag with the timestamp, then ADTS frames</summary>
    private static void MakePacked(byte[] adts, string folder)
    {
        var frames = AdtsFrames(adts);
        var playlist = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:0\n");
        int n = 0;
        for (int at = 0; at < frames.Count; at += 43, n++)
        {
            var segment = new MemoryStream();
            byte[] owner = Encoding.ASCII.GetBytes("com.apple.streaming.transportStreamTimestamp\0");
            int frameSize = owner.Length + 8;
            int tagSize = 10 + frameSize;
            segment.Write("ID3\x04\0\0"u8);
            segment.Write(SyncSafe(tagSize));
            segment.Write("PRIV"u8);
            segment.Write(SyncSafe(frameSize));
            segment.Write([0, 0]);
            segment.Write(owner);
            segment.Write(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((long)at * 1024 * 90000 / 44100)));
            int count = Math.Min(43, frames.Count - at);
            for (int i = at; i < at + count; i++) segment.Write(frames[i].Frame);
            File.WriteAllBytes(Path.Join(folder, $"s{n:D3}.aac"), segment.ToArray());
            playlist.Append(CultureInfo.InvariantCulture, $"#EXTINF:{count * 1024.0 / 44100:F6},\ns{n:D3}.aac\n");
        }

        playlist.Append("#EXT-X-ENDLIST\n");
        File.WriteAllText(Path.Join(folder, "index.m3u8"), playlist.ToString());
    }

    private static byte[] SyncSafe(int value) => [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];

    /// <summary>The ADTS frames of a file, and each one's payload (without the header)</summary>
    public static List<(byte[] Frame, byte[] Payload)> AdtsFrames(byte[] adts)
    {
        var frames = new List<(byte[], byte[])>();
        for (int at = 0; at + 7 <= adts.Length;)
        {
            Assert.That((adts[at], adts[at + 1] & 0xF6), Is.EqualTo(((byte)0xFF, 0xF0)), $"an ADTS frame at {at}");
            int length = ((adts[at + 3] & 3) << 11) | (adts[at + 4] << 3) | (adts[at + 5] >> 5);
            int header = (adts[at + 1] & 1) == 1 ? 7 : 9;
            frames.Add((adts[at..(at + length)], adts[(at + header)..(at + length)]));
            at += length;
        }

        return frames;
    }

    public static List<byte[]> SourcePayloads() => AdtsFrames(File.ReadAllBytes(Path.Join(RequireRoot(), "source.aac"))).Select(f => f.Payload).ToList();

    /// <summary>
    /// Where the relay's output starts in the source; asserts that from there it is the source frame by frame, with
    /// nothing left out and nothing twice, up to the end of the output
    /// </summary>
    public static int AssertContiguous(List<byte[]> source, List<byte[]> output)
    {
        Assert.That(output, Is.Not.Empty, "audio was relayed");
        int start = source.FindIndex(p => p.AsSpan().SequenceEqual(output[0]));
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "the first frame is one of the source");
        for (int i = 0; i < output.Count; i++)
        {
            Assert.That(start + i, Is.LessThan(source.Count), "no more frames than the source has");
            if (!source[start + i].AsSpan().SequenceEqual(output[i])) Assert.Fail($"frame {i} of the output is not frame {start + i} of the source: a gap or a repeat");
        }

        return start;
    }

    /// <summary>The segments of a playlist ffmpeg wrote: file name and duration</summary>
    public static List<(string File, double Duration)> Segments(string folder)
    {
        var lines = File.ReadAllLines(Path.Join(RequireRoot(), folder, "index.m3u8"));
        var list = new List<(string, double)>();
        for (int i = 0; i < lines.Length - 1; i++)
        {
            if (lines[i].StartsWith("#EXTINF:", StringComparison.Ordinal))
                list.Add((lines[i + 1], double.Parse(lines[i][8..].TrimEnd(','), CultureInfo.InvariantCulture)));
        }

        return list;
    }

    /// <summary>
    /// A live playlist of a folder's segments: a window of <paramref name="window"/> segments that moves on by
    /// <paramref name="step"/> with every load. With <paramref name="loop"/> it goes on for ever (the segments again,
    /// with higher numbers), else it ends with the last segment.
    /// </summary>
    public static Func<string> Live(string folder, int window, int step, bool loop = false)
    {
        var segments = Segments(folder);
        int loads = 0;
        return () =>
        {
            int first = Interlocked.Increment(ref loads) * step - step;
            if (!loop) first = Math.Min(first, Math.Max(0, segments.Count - window));
            int last = loop ? first + window - 1 : Math.Min(segments.Count - 1, first + window - 1);
            var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:{first}\n");
            for (int n = first; n <= last; n++)
            {
                var (file, duration) = segments[n % segments.Count];
                if (loop && n > first && n % segments.Count == 0) text.Append("#EXT-X-DISCONTINUITY\n");
                text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{duration:F6},\n/{folder}/{file}\n");
            }

            if (!loop && last == segments.Count - 1) text.Append("#EXT-X-ENDLIST\n");
            return text.ToString();
        };
    }
}

/// <summary>A small web server for the fixtures: files of the fixture folder, and routes of a test</summary>
internal sealed class NaviRadioTestServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string? _root;

    public ConcurrentDictionary<string, Func<HttpContext, Task>> Routes { get; } = new();
    public ConcurrentDictionary<string, int> Requests { get; } = new();
    public Uri Base { get; }

    private NaviRadioTestServer(WebApplication app, string? root)
    {
        _app = app;
        _root = root;
        Base = new Uri(app.Urls.First().TrimEnd('/') + "/");
    }

    public static async Task<NaviRadioTestServer> StartAsync(string? root)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        NaviRadioTestServer? server = null;
        app.Run(context => server!.HandleAsync(context));
        await app.StartAsync();
        server = new NaviRadioTestServer(app, root);
        return server;
    }

    public Uri Url(string path) => new(Base, path.TrimStart('/'));

    public int Count(string prefix) => Requests.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(r => r.Value);

    /// <summary>A playlist made at each request</summary>
    public void Playlist(string path, Func<string> text) => Routes[path] = context =>
    {
        context.Response.ContentType = "application/vnd.apple.mpegurl";
        return context.Response.WriteAsync(text());
    };

    public void Redirect(string path, string to) => Routes[path] = context =>
    {
        context.Response.StatusCode = 302;
        context.Response.Headers.Location = to;
        return Task.CompletedTask;
    };

    private async Task HandleAsync(HttpContext context)
    {
        string path = context.Request.Path.Value ?? "/";
        Requests.AddOrUpdate(path, 1, (_, n) => n + 1);
        if (Routes.TryGetValue(path, out var route))
        {
            await route(context);
            return;
        }

        string? file = _root == null ? null : Path.GetFullPath(Path.Join(_root, path));
        if (file == null || !file.StartsWith(_root!, StringComparison.Ordinal) || !File.Exists(file))
        {
            context.Response.StatusCode = 404;
            return;
        }

        context.Response.ContentType = Path.GetExtension(file) switch
        {
            ".m3u8" => "application/vnd.apple.mpegurl",
            ".ts" => "video/mp2t",
            ".aac" => "audio/aac",
            _ => "application/octet-stream"
        };
        byte[] bytes = await File.ReadAllBytesAsync(file);
        if (context.Request.Headers.Range.ToString() is { Length: > 0 } range && range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            var parts = range[6..].Split('-');
            int from = int.Parse(parts[0], CultureInfo.InvariantCulture);
            int to = parts[1].Length > 0 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : bytes.Length - 1;
            context.Response.StatusCode = 206;
            await context.Response.Body.WriteAsync(bytes.AsMemory(from, to - from + 1));
            return;
        }

        await context.Response.Body.WriteAsync(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
