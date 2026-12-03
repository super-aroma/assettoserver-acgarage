using System.Net;
using System.Text;
using System.Text.Json;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;

namespace AssettoServer.Tests;

/// <summary>The radio relay: HLS stations fetched by the server and handed to the game as one continuous stream</summary>
public class NaviRadioRelayTests
{
    private const int Player = 1;

    private static readonly NaviRadioTiming Fast = new()
    {
        Linger = TimeSpan.FromMilliseconds(300), ReloadScale = 0.05, LeadSeconds = 2, RefusalMemory = TimeSpan.FromSeconds(60)
    };

    /// <summary>A relay whose own stations may be on this machine (the fixture server)</summary>
    private static NaviRadioRelay Relay(NaviParams p, Func<IPAddress, bool>? treatAsPublic = null) => new(p, () => [], treatAsPublic) { Timing = Fast };

    private static NaviParams Params(params NaviRadioStation[] stations) => new()
    {
        Enabled = true, RadioStations = [..stations], RadioRelayLocalStations = true
    };

    private static NaviRadioStation Station(Uri url, string name = "Test FM", bool hls = false) => new() { Name = name, Url = url.AbsoluteUri, Hls = hls };

    /// <summary>Everything a listener gets until the stream ends (or <paramref name="seconds"/> of audio)</summary>
    private static async Task<List<NaviRadioChunk>> ReadAll(NaviRadioListener listener, double seconds = double.MaxValue)
    {
        var chunks = new List<NaviRadioChunk>();
        double total = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (total < seconds && await listener.NextAsync(TimeSpan.FromSeconds(20), timeout.Token) is { } chunk)
        {
            chunks.Add(chunk);
            total += chunk.Seconds;
        }

        return chunks;
    }

    private static List<byte[]> Payloads(IEnumerable<NaviRadioChunk> chunks) =>
        NaviRadioFixtures.AdtsFrames(chunks.SelectMany(c => c.Data).ToArray()).Select(f => f.Payload).ToList();

    /// <summary>Decodes with ffmpeg: the number of samples (mono, as the fixtures), and what ffmpeg complained about</summary>
    private static (long Samples, string Errors) Decode(byte[] audio, string format)
    {
        var (code, pcm, errors) = NaviRadioFixtures.Ffmpeg(audio, "-v", "error", "-f", format, "-i", "pipe:0", "-ac", "1", "-f", "s16le", "pipe:1");
        Assert.That(code, Is.EqualTo(0), errors);
        return (pcm.Length / 2, errors);
    }

    [Test]
    public async Task Ts_IsHandedOnAsAdts_FrameByFrame()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        using var relay = Relay(Params(Station(server.Url("ts/index.m3u8"))));
        var source = relay.OwnerSource(0)!;

        using var listener = relay.Join(Player, source, NaviRadioRelayFormat.Aac);
        var chunks = await ReadAll(listener);
        var output = Payloads(chunks);
        var all = NaviRadioFixtures.SourcePayloads();
        int start = NaviRadioFixtures.AssertContiguous(all, output);
        var (samples, errors) = Decode(chunks.SelectMany(c => c.Data).ToArray(), "aac");

        Assert.Multiple(() =>
        {
            Assert.That(chunks.All(c => c.Codec == NaviRadioCodec.Aac));
            Assert.That(start, Is.EqualTo(0), "a playlist with an end is played from its start");
            Assert.That(output, Has.Count.EqualTo(all.Count), "to the end, nothing left out");
            Assert.That(samples, Is.EqualTo(all.Count * 1024L), "ffmpeg decodes every frame");
            Assert.That(errors, Is.Empty);
            Assert.That(chunks.Sum(c => c.Seconds), Is.EqualTo(12).Within(0.1));
        });
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task Live_FollowsTheUpdates_WithoutGapsOrRepeats(int step)
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        server.Playlist("/live.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: step));
        using var relay = Relay(Params(Station(server.Url("live.m3u8"))));

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var chunks = await ReadAll(listener);
        var all = NaviRadioFixtures.SourcePayloads();
        var output = Payloads(chunks);
        int start = NaviRadioFixtures.AssertContiguous(all, output);
        var segments = NaviRadioFixtures.Segments("ts");
        int firstSegmentFrames = (int)Math.Round(segments[0].Duration * 44100 / 1024);

        Assert.Multiple(() =>
        {
            Assert.That(start, Is.GreaterThan(0), "a live stream starts near its live edge, not at the start of the window");
            Assert.That(start, Is.LessThanOrEqualTo(firstSegmentFrames + 44), "...two target durations (the lead) before the end of the first window");
            Assert.That(start + output.Count, Is.EqualTo(all.Count), "every segment after that, once, up to the end");
            Assert.That(server.Count("/ts/"), Is.EqualTo(segments.Count - CountBefore(segments, start)), "each segment fetched once");
            Assert.That(server.Count("/live.m3u8"), Is.GreaterThan(3), "the playlist was loaded again and again");
        });
    }

    /// <summary>Segments wholly before a frame</summary>
    private static int CountBefore(List<(string File, double Duration)> segments, int frame)
    {
        double seconds = frame * 1024.0 / 44100;
        int n = 0;
        double at = 0;
        foreach (var (_, duration) in segments)
        {
            if (at + duration > seconds + 0.001) break;
            at += duration;
            n++;
        }

        return n;
    }

    [TestCase("packed")]
    [TestCase("fmp4")]
    public async Task PackedAacAndFmp4_AreHandedOnAsAdts(string folder)
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        using var relay = Relay(Params(Station(server.Url($"{folder}/index.m3u8"))));

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var chunks = await ReadAll(listener);
        var all = NaviRadioFixtures.SourcePayloads();
        var output = Payloads(chunks);
        int start = NaviRadioFixtures.AssertContiguous(all, output);
        var (samples, errors) = Decode(chunks.SelectMany(c => c.Data).ToArray(), "aac");

        Assert.Multiple(() =>
        {
            Assert.That((start, output.Count), Is.EqualTo((0, all.Count)), "every frame, in order");
            Assert.That(samples, Is.EqualTo(all.Count * 1024L));
            Assert.That(errors, Is.Empty);
        });
    }

    [Test]
    public async Task Mp3InTs_IsHandedOnAsMp3()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        using var relay = Relay(Params(Station(server.Url("mp3ts/index.m3u8"))));

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var chunks = await ReadAll(listener);
        byte[] mp3 = chunks.SelectMany(c => c.Data).ToArray();
        var (samples, _) = Decode(mp3, "mp3");

        Assert.Multiple(() =>
        {
            Assert.That(chunks.All(c => c.Codec == NaviRadioCodec.Mpeg), "MPEG audio stays MPEG audio (no AAC can be made of it without ffmpeg)");
            Assert.That(chunks.Sum(c => c.Seconds), Is.EqualTo(12).Within(0.2));
            Assert.That(samples / 44100.0, Is.EqualTo(12).Within(0.2));
        });
    }

    [Test]
    public async Task Mp3_IsMadeByFfmpeg_AtAConstantBitrate()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        server.Playlist("/live.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: 1, loop: true));
        using var relay = Relay(Params(Station(server.Url("live.m3u8"))));
        Assert.That(relay.Formats, Is.EqualTo(new[] { "aac", "mp3" }), "ffmpeg is here");

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Mp3);
        var chunks = await ReadAll(listener, seconds: 6);
        byte[] mp3 = chunks.SelectMany(c => c.Data).ToArray();
        var bitrates = new HashSet<int>();
        for (int at = 0; at + 4 <= mp3.Length;)
        {
            int length = NaviRadioAudio.MpegFrame(mp3.AsSpan(at), out _, out int rate, out _);
            Assert.That(length, Is.GreaterThan(0), $"an MPEG frame at {at}");
            bitrates.Add(mp3[at + 2] >> 4);
            Assert.That(rate, Is.EqualTo(44100));
            at += length;
        }

        var (samples, errors) = Decode(mp3, "mp3");
        Assert.Multiple(() =>
        {
            Assert.That(chunks.All(c => c.Codec == NaviRadioCodec.Mpeg));
            Assert.That(bitrates, Is.EqualTo(new[] { 9 }), "128 kbps in every frame");
            Assert.That(samples / 44100.0, Is.EqualTo(chunks.Sum(c => c.Seconds)).Within(0.1));
            Assert.That(errors, Is.Empty);
            Assert.That(relay.Session("o:" + server.Url("live.m3u8").AbsoluteUri)!.Encoding, Is.True);
        });
    }

    /// <summary>A playlist with an end: the MP3 is encoded to its last frame before the stream ends, even when the whole playlist came at once</summary>
    [Test]
    public async Task Mp3_OfAPlaylistWithAnEnd_IsEncodedToTheEnd()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        using var relay = Relay(Params(Station(server.Url("ts/index.m3u8"))));

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Mp3);
        var chunks = await ReadAll(listener);
        var (samples, errors) = Decode(chunks.SelectMany(c => c.Data).ToArray(), "mp3");
        Assert.Multiple(() =>
        {
            Assert.That(chunks.All(c => c.Codec == NaviRadioCodec.Mpeg));
            // ffmpeg holds back its last frames until its input ends (without them about 0.1 s was missing); the MP3
            // is a little longer than the AAC: the decoder's and the encoder's delay, the last frame padded
            Assert.That(chunks.Sum(c => c.Seconds), Is.InRange(12.0, 12.15), "all 12 s of the playlist");
            Assert.That(samples / 44100.0, Is.InRange(12.0, 12.15));
            Assert.That(errors, Is.Empty);
        });
    }

    [Test]
    public async Task Listeners_ShareOneUpstream_WhichStopsAfterTheyLeave()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        server.Playlist("/live.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: 1, loop: true));
        using var relay = Relay(Params(Station(server.Url("live.m3u8"))));
        var source = relay.OwnerSource(0)!;

        var first = relay.Join(1, source, NaviRadioRelayFormat.Aac);
        var heard = await ReadAll(first, seconds: 4);
        // A later listener gets the latest audio at once (the live edge), then the same as the first one
        var second = relay.Join(2, source, NaviRadioRelayFormat.Aac);
        var joined = await ReadAll(second, seconds: 2);
        await ReadAll(first, seconds: 2);
        var session = relay.Session(source.Key)!;

        Assert.Multiple(() =>
        {
            Assert.That(relay.UpstreamStarts, Is.EqualTo(1), "one upstream for both");
            Assert.That(relay.ActiveStations, Is.EqualTo(1));
            Assert.That(session.ListenerCount, Is.EqualTo(2));
            Assert.That(server.Requests.Where(r => r.Key.StartsWith("/ts/", StringComparison.Ordinal)).Max(r => r.Value),
                Is.LessThanOrEqualTo(Math.Ceiling(server.Count("/live.m3u8") / 12.0) + 1), "a segment is fetched once a round, not once a listener");
            Assert.That(joined.Sum(c => c.Seconds), Is.GreaterThanOrEqualTo(2));
            Assert.That(joined[0].Data, Is.Not.EqualTo(heard[0].Data), "the later listener starts at the live edge, not where the first one began");
        });

        first.Dispose();
        await Task.Delay(500);
        Assert.That(relay.ActiveStations, Is.EqualTo(1), "a listener is left");
        second.Dispose();
        await Task.Delay(100);
        Assert.That(relay.ActiveStations, Is.EqualTo(1), "it keeps running a moment");
        await Task.Delay(800);
        Assert.That(relay.ActiveStations, Is.EqualTo(0), "then it stops");
        int loads = server.Count("/live.m3u8");
        await Task.Delay(500);
        Assert.That(server.Count("/live.m3u8"), Is.EqualTo(loads), "nothing is fetched any more");

        // A new listener starts a new upstream
        using var third = relay.Join(3, source, NaviRadioRelayFormat.Aac);
        await ReadAll(third, seconds: 1);
        Assert.That(relay.UpstreamStarts, Is.EqualTo(2));
    }

    [Test]
    public async Task Limits_OfStationsAndOfListenersPerPlayer()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        server.Playlist("/a.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: 1, loop: true));
        server.Playlist("/b.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: 1, loop: true));
        var p = Params(Station(server.Url("a.m3u8"), "A"), Station(server.Url("b.m3u8"), "B"));
        p.RadioRelayMaxStations = 1;
        p.RadioRelayMaxListenersPerPlayer = 2;
        using var relay = Relay(p);

        var one = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var two = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        await ReadAll(two, seconds: 1);
        var busy = Assert.Throws<NaviRadioException>(() => relay.Join(2, relay.OwnerSource(1)!, NaviRadioRelayFormat.Aac));
        using var three = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var ended = Assert.ThrowsAsync<NaviRadioException>(async () => await ReadAll(one));

        Assert.Multiple(() =>
        {
            Assert.That((busy!.Problem, busy.Status), Is.EqualTo((NaviRadioProblem.Busy, 503)), "RadioRelayMaxStations");
            Assert.That(ended!.Message, Does.Contain("another stream"), "the player's oldest stream ended when a third one began");
            Assert.That(relay.Session(relay.OwnerSource(0)!.Key)!.ListenerCount, Is.EqualTo(3), "...and leaves once its game lets go");
        });

        one.Dispose();
        Assert.That(relay.Session(relay.OwnerSource(0)!.Key)!.ListenerCount, Is.EqualTo(2));
        two.Dispose();
    }

    [TestCase("#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"", "METHOD=AES-128")]
    [TestCase("#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"", "METHOD=SAMPLE-AES")]
    public async Task EncryptedHls_IsRefused(string key, string reason)
    {
        await using var server = await NaviRadioTestServer.StartAsync(null);
        server.Playlist("/enc.m3u8", () => $"#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:1\n{key}\n#EXTINF:6.0,\na.ts\n#EXTINF:6.0,\nb.ts\n");
        server.Playlist("/master.m3u8", () => "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=AES-128,URI=\"k\"\n#EXT-X-STREAM-INF:BANDWIDTH=64000,CODECS=\"mp4a.40.2\"\nenc.m3u8\n");
        using var relay = Relay(Params(Station(server.Url("enc.m3u8")), Station(server.Url("master.m3u8"))));

        using var listener = relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac);
        var refused = Assert.ThrowsAsync<NaviRadioException>(async () => await listener.NextAsync(TimeSpan.FromSeconds(10), default));
        using var master = relay.Join(Player, relay.OwnerSource(1)!, NaviRadioRelayFormat.Aac);
        var masterRefused = Assert.ThrowsAsync<NaviRadioException>(async () => await master.NextAsync(TimeSpan.FromSeconds(10), default));
        // Asked again: refused without asking the station again
        int loads = server.Count("/enc.m3u8");
        var again = Assert.Throws<NaviRadioException>(() => relay.Join(Player, relay.OwnerSource(0)!, NaviRadioRelayFormat.Aac));

        Assert.Multiple(() =>
        {
            Assert.That((refused!.Problem, refused.Status), Is.EqualTo((NaviRadioProblem.Encrypted, 403)));
            Assert.That(refused.Message, Does.Contain(reason).And.Not.Contain("key.bin").And.Not.Contain("127.0.0.1"));
            Assert.That(masterRefused!.Problem, Is.EqualTo(NaviRadioProblem.Encrypted), "a session key of the master playlist");
            Assert.That(server.Count("/a.ts") + server.Count("/b.ts"), Is.EqualTo(0), "no segment is fetched");
            Assert.That(again!.Problem, Is.EqualTo(NaviRadioProblem.Encrypted));
            Assert.That(server.Count("/enc.m3u8"), Is.EqualTo(loads));
        });
    }

    [Test]
    public void EncryptedSegments_AreRefused()
    {
        // SAMPLE-AES in MPEG-TS has stream types of its own; fMP4 with DRM has enca, sinf and pssh
        byte[] ts = new byte[188 * 2];
        ts[0] = 0x47; ts[1] = 0x40; ts[2] = 0x00; ts[3] = 0x10;
        byte[] pat = [0x00, 0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xF0, 0x00, 0, 0, 0, 0];
        pat.CopyTo(ts, 4);
        ts[188] = 0x47; ts[189] = 0x50; ts[190] = 0x00; ts[191] = 0x10;
        byte[] pmt = [0x00, 0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00, 0xE1, 0x00, 0xF0, 0x00, 0xCF, 0xE1, 0x00, 0xF0, 0x00, 0, 0, 0, 0];
        pmt.CopyTo(ts, 192);

        var error = Assert.Throws<NaviRadioException>(() => NaviRadioAudio.Segment(ts, null, new NaviAudioBuffer()));
        Assert.That(error!.Problem, Is.EqualTo(NaviRadioProblem.Encrypted));
    }

    [Test]
    public void Addresses_ThatReachInside_AreNotPublic()
    {
        string[] inside =
        [
            "127.0.0.1", "127.8.9.10", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.1.1", "169.254.169.254", "100.64.0.1", "0.0.0.0", "224.0.0.1",
            "239.255.255.250", "255.255.255.255", "192.0.2.1", "198.18.0.1", "::1", "::", "fe80::1", "fc00::1", "fd12:3456::1", "ff02::1", "::ffff:127.0.0.1",
            "::ffff:10.0.0.1", "64:ff9b::a00:1", "2002:c0a8:0101::1", "2001:db8::1", "2001:0::1"
        ];
        string[] outside = ["8.8.8.8", "1.1.1.1", "172.32.0.1", "100.128.0.1", "2606:4700:4700::1111", "64:ff9b::808:808", "::ffff:8.8.8.8"];

        Assert.Multiple(() =>
        {
            foreach (string a in inside) Assert.That(NaviRadioAddressPolicy.IsPublic(IPAddress.Parse(a)), Is.False, a);
            foreach (string a in outside) Assert.That(NaviRadioAddressPolicy.IsPublic(IPAddress.Parse(a)), Is.True, a);
            var policy = new NaviRadioAddressPolicy([], false, () => [IPAddress.Parse("8.8.4.4")]);
            Assert.That(policy.Allows(IPAddress.Parse("8.8.4.4")), Is.False, "the server's own public address");
            Assert.That(policy.Allows(IPAddress.Parse("8.8.8.8")), Is.True);
            Assert.That(new NaviRadioAddressPolicy([], true).Allows(IPAddress.Loopback), Is.True, "the owner's stations with RadioRelayLocalStations");
        });
    }

    [Test]
    public async Task PrivateAddresses_AreRefused_AlsoAfterARedirect()
    {
        string root = NaviRadioFixtures.RequireRoot();
        await using var server = await NaviRadioTestServer.StartAsync(root);
        int port = server.Base.Port;
        server.Redirect("/to-inside.m3u8", $"http://127.0.0.2:{port}/ts/index.m3u8");
        server.Redirect("/to-metadata.m3u8", "http://169.254.169.254/latest/meta-data/");
        server.Redirect("/to-ok.m3u8", "/ts/index.m3u8");
        server.Redirect("/loop.m3u8", "/loop.m3u8");

        // The owner's stations without RadioRelayLocalStations, and the players' addresses: public addresses only
        var p = new NaviParams { Enabled = true, RadioRelay = NaviRadioRelayMode.Any, RadioStations = [Station(server.Url("ts/index.m3u8"))] };
        using var strict = new NaviRadioRelay(p, () => []) { Timing = Fast };
        // The same, with the fixture server (127.0.0.1 only) taken for a public one: what it redirects to is checked again
        using var relay = Relay(p, a => a.Equals(IPAddress.Loopback));

        async Task<NaviRadioException?> Refusal(NaviRadioRelay r, NaviRadioSource source)
        {
            try
            {
                using var listener = r.Join(Player, source, NaviRadioRelayFormat.Aac);
                await listener.NextAsync(TimeSpan.FromSeconds(15), default);
                return null;
            }
            catch (NaviRadioException ex)
            {
                return ex;
            }
        }

        var owner = await Refusal(strict, strict.OwnerSource(0)!);
        var player = await Refusal(strict, strict.PlayerSource(server.Url("ts/index.m3u8?player=1").AbsoluteUri));
        var ownerAgain = await Refusal(strict, strict.PlayerSource(server.Url("ts/index.m3u8").AbsoluteUri));
        var inside = await Refusal(relay, relay.PlayerSource(server.Url("to-inside.m3u8").AbsoluteUri));
        var metadata = await Refusal(relay, relay.PlayerSource(server.Url("to-metadata.m3u8").AbsoluteUri));
        var name = await Refusal(strict, strict.PlayerSource($"http://localhost:{port}/ts/index.m3u8"));
        var loop = await Refusal(relay, relay.PlayerSource(server.Url("loop.m3u8").AbsoluteUri));
        var ok = await Refusal(relay, relay.PlayerSource(server.Url("to-ok.m3u8").AbsoluteUri));

        Assert.Multiple(() =>
        {
            Assert.That(owner?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "the owner's station on this machine, not allowed");
            Assert.That(owner?.Status, Is.EqualTo(403));
            Assert.That(player?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "a player's address on the server's machine");
            Assert.That(ownerAgain?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "the owner's station added by a player is the owner's station: refused (remembered)");
            Assert.That(inside?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "a redirect to another loopback address");
            Assert.That(metadata?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "a redirect to the cloud metadata address");
            Assert.That(name?.Problem, Is.EqualTo(NaviRadioProblem.PrivateAddress), "a name that resolves to loopback");
            Assert.That(loop?.Problem, Is.EqualTo(NaviRadioProblem.Upstream), "redirects without end");
            Assert.That(loop?.Message, Does.Contain("redirects"));
            Assert.That(ok, Is.Null, "a redirect to an allowed address is followed");
            Assert.That(server.Count("/loop.m3u8"), Is.EqualTo(NaviRadioFetcher.MaxRedirects + 1));
        });
    }

    [Test]
    public async Task DenyListedHosts_AreRefused_WithoutBeingAsked()
    {
        // An empty list of the owner's: NHK and radiko are built in
        var policy = new NaviRadioAddressPolicy([], false);
        string[] denied =
        [
            "radio-stream.nhk.jp", "www.nhk.or.jp", "nhk.or.jp", "simul.drdi.st.nhk", "nhkradioakr1-i.akamaihd.net", "radiko.jp", "www.radiko.jp",
            "f-radiko.smartstream.ne.jp", "RADIKO.JP.", "c-radiko.smartstream.ne.jp"
        ];
        string[] allowed = ["example.com", "nhk.example.com", "notradiko.jp", "smartstream.ne.jp", "akamaihd.net", "jenny.torontocast.com"];

        await using var server = await NaviRadioTestServer.StartAsync(null);
        server.Redirect("/to-radiko.m3u8", "https://radiko.jp/v2/api/ts/playlist.m3u8");
        var p = new NaviParams
        {
            Enabled = true, RadioRelay = NaviRadioRelayMode.Any, RadioRelayLocalStations = true,
            RadioStations = [new NaviRadioStation { Name = "NHK", Url = "https://radio-stream.nhk.jp/hls/live/x/master.m3u8" }, Station(server.Url("to-radiko.m3u8"))]
        };
        using var relay = Relay(p);
        var direct = Assert.Throws<NaviRadioException>(() => relay.PlayerSource("https://www.nhk.or.jp/radio/x.m3u8"));
        using var listener = relay.Join(Player, relay.OwnerSource(1)!, NaviRadioRelayFormat.Aac);
        var redirected = Assert.ThrowsAsync<NaviRadioException>(async () => await listener.NextAsync(TimeSpan.FromSeconds(10), default));

        Assert.Multiple(() =>
        {
            foreach (string host in denied) Assert.That(policy.IsDenied(host), Is.True, host);
            foreach (string host in allowed) Assert.That(policy.IsDenied(host), Is.False, host);
            Assert.That(new NaviRadioAddressPolicy(["*radio*.example.com"], false).IsDenied("myradio1.example.com"), Is.True, "a pattern of the owner");
            Assert.That(relay.OwnerStations[0].Relayed, Is.False, "the owner's NHK station isn't relayed (the game opens it itself)");
            Assert.That(relay.OwnerSource(0), Is.Null);
            Assert.That((direct!.Problem, direct.Status), Is.EqualTo((NaviRadioProblem.Denied, 403)));
            Assert.That(direct.Message, Does.Contain("www.nhk.or.jp").And.Contain("deny list"));
            Assert.That(redirected!.Problem, Is.EqualTo(NaviRadioProblem.Denied), "a redirect to a host of the list is not followed");
        });
    }

    [Test]
    public void PlayersAddresses_OnlyWithModeAny()
    {
        using var stations = Relay(new NaviParams { Enabled = true });
        using var any = Relay(new NaviParams { Enabled = true, RadioRelay = NaviRadioRelayMode.Any });
        using var off = Relay(new NaviParams { Enabled = true, RadioRelay = NaviRadioRelayMode.Off, RadioStations = [new() { Name = "x", Url = "https://example.test/a.m3u8" }] });

        Assert.Multiple(() =>
        {
            Assert.That(Assert.Throws<NaviRadioException>(() => stations.PlayerSource("https://example.test/a.m3u8"))!.Status, Is.EqualTo(403));
            Assert.That(any.PlayerSource("https://example.test/a.m3u8").Owner, Is.False);
            Assert.That(Assert.Throws<NaviRadioException>(() => any.PlayerSource("ftp://example.test/a.m3u8"))!.Problem, Is.EqualTo(NaviRadioProblem.Denied));
            Assert.That(Assert.Throws<NaviRadioException>(() => any.PlayerSource("file:///etc/passwd"))!.Problem, Is.EqualTo(NaviRadioProblem.Denied));
            Assert.That(Assert.Throws<NaviRadioException>(() => any.PlayerSource("https://example.test/" + new string('a', 3000)))!.Problem, Is.EqualTo(NaviRadioProblem.Denied));
            Assert.That(any.PlayerSource("https://user:secret@example.test/a.m3u8?token=1").Label, Does.Not.Contain("secret").And.Not.Contain("token"), "the log line has the host only");
            Assert.That(off.Mode, Is.EqualTo(NaviRadioRelayMode.Off));
            Assert.That(off.OwnerSource(0), Is.Null);
            Assert.That(off.Formats, Is.Empty);
        });
    }

    [Test]
    public void Playlists_AreRead()
    {
        var master = HlsPlaylist.Parse("""
            #EXTM3U
            #EXT-X-INDEPENDENT-SEGMENTS
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,CODECS="avc1.64001f,mp4a.40.2",RESOLUTION=1280x720
            video_720.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=290000,CODECS="mp4a.40.2"
            audio_256.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=140000,CODECS="mp4a.40.2"
            audio_128.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=56000,CODECS="mp4a.40.5"
            audio_48.m3u8
            """, new Uri("https://example.test/live/master.m3u8"));
        var onlyHigh = HlsPlaylist.Parse("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=320000,CODECS=\"mp4a.40.2\"\nhi.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=290000,CODECS=\"mp4a.40.2\"\nmid.m3u8\n",
            new Uri("https://example.test/m.m3u8"));
        var rendition = HlsPlaylist.Parse("""
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aac",NAME="English",DEFAULT=NO,URI="en.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aac",NAME="Japanese",DEFAULT=YES,AUTOSELECT=YES,URI="ja/index.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=1200000,CODECS="avc1.4d401f,mp4a.40.2",AUDIO="aac"
            v.m3u8
            """, new Uri("https://example.test/a/b.m3u8"));
        var unsupported = HlsPlaylist.Parse("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200000,CODECS=\"ec-3\"\na.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=200000,CODECS=\"opus\"\nb.m3u8\n",
            new Uri("https://example.test/"));
        var media = HlsPlaylist.Parse("""
            #EXTM3U
            #EXT-X-TARGETDURATION:10
            #EXT-X-MEDIA-SEQUENCE:7041
            #EXT-X-MAP:URI="init.mp4",BYTERANGE="720@0"
            #EXTINF:9.98,
            #EXT-X-BYTERANGE:1000@720
            all.mp4
            #EXT-X-DISCONTINUITY
            #EXTINF:10.0,title
            #EXT-X-BYTERANGE:2000
            all.mp4
            #EXTINF:10.0,
            https://cdn.example.test/x/seg3.aac?sig=abc
            #EXT-X-GAP
            #EXTINF:10.0,
            missing.aac
            """, new Uri("https://example.test/radio/live.m3u8"));

        Assert.Multiple(() =>
        {
            Assert.That(master.IsMaster);
            Assert.That(master.ChooseAudio()!.Value.Uri.AbsoluteUri, Is.EqualTo("https://example.test/live/audio_128.m3u8"), "audio only, the highest bandwidth up to 192 kbps");
            Assert.That(onlyHigh.ChooseAudio()!.Value.Uri.AbsoluteUri, Is.EqualTo("https://example.test/mid.m3u8"), "all above 192 kbps: the lowest");
            Assert.That(rendition.ChooseAudio()!.Value.Uri.AbsoluteUri, Is.EqualTo("https://example.test/a/ja/index.m3u8"), "the DEFAULT audio rendition of a video stream");
            Assert.That(unsupported.ChooseAudio(), Is.Null, "E-AC-3 and Opus can't be handed on");

            Assert.That(media.IsMaster, Is.False);
            Assert.That((media.TargetDuration, media.MediaSequence, media.EndList, media.Encryption), Is.EqualTo((10.0, 7041L, false, (string?)null)));
            Assert.That(media.Segments.Select(s => s.Sequence), Is.EqualTo(new[] { 7041L, 7042L, 7043L, 7044L }));
            Assert.That(media.Segments.Select(s => s.Gap), Is.EqualTo(new[] { false, false, false, true }), "a gap is listed, not fetched");
            Assert.That(media.Segments[0].Range, Is.EqualTo(new HlsRange(720, 1000)));
            Assert.That(media.Segments[1].Range, Is.EqualTo(new HlsRange(1720, 2000)), "a range without an offset follows the previous one");
            Assert.That(media.Segments[1].Discontinuity, Is.True);
            Assert.That(media.Segments[0].Map, Is.EqualTo(new HlsMap(new Uri("https://example.test/radio/init.mp4"), new HlsRange(0, 720))));
            Assert.That(media.Segments[2].Uri.AbsoluteUri, Is.EqualTo("https://cdn.example.test/x/seg3.aac?sig=abc"));
            Assert.That(media.StartSequence(20), Is.EqualTo(7043), "two segments of ten seconds before the live edge");
            Assert.That(media.StartSequence(10), Is.EqualTo(7044));

            Assert.That(Assert.Throws<NaviRadioException>(() => HlsPlaylist.Parse("<html>", new Uri("https://example.test/")))!.Problem, Is.EqualTo(NaviRadioProblem.NotHls));
            Assert.That(HlsPlaylist.Parse("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=NONE\n#EXTINF:6,\na.ts\n", new Uri("https://example.test/")).Encryption, Is.Null);
            Assert.That(HlsPlaylist.Parse("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nfile:///etc/passwd\n#EXTINF:6,\na.ts\n", new Uri("https://example.test/")).Segments,
                Has.Count.EqualTo(1), "a segment that isn't http(s) is left out");
        });
    }

    [Test]
    public void AacConfigs_BecomeAdtsHeaders()
    {
        // AAC-LC 44.1 kHz stereo; HE-AAC (SBR) signalled explicitly: 24 kHz core, 48 kHz with SBR; xHE-AAC
        Assert.That(NaviRadioAudio.AudioSpecificConfig([0x12, 0x10], out var lc, out _), Is.True);
        Assert.That(NaviRadioAudio.AudioSpecificConfig([0x2B, 0x12, 0x08, 0x80], out var he, out _), Is.True);
        Assert.That(NaviRadioAudio.AudioSpecificConfig([0xF9, 0x46, 0x43, 0x22, 0x2C], out _, out string? problem), Is.False);
        Span<byte> header = stackalloc byte[7];
        NaviRadioAudio.WriteAdtsHeader(header, lc, 100);
        int length = NaviRadioAudio.AdtsFrame([..header.ToArray(), ..new byte[100]], out int samples, out int rate, out int channels);

        Assert.Multiple(() =>
        {
            Assert.That(lc, Is.EqualTo(new NaviAacConfig(1, 4, 2)));
            Assert.That(he, Is.EqualTo(new NaviAacConfig(1, 6, 2)), "the AAC-LC core at 24 kHz");
            Assert.That(problem, Is.EqualTo("xHE-AAC (USAC)"));
            Assert.That((length, samples, rate, channels), Is.EqualTo((107, 1024, 44100, 2)));
        });
    }

    [Test]
    public async Task Info_SaysWhichStationsGoThroughTheRelay()
    {
        var p = new NaviParams
        {
            Enabled = true,
            RadioStations =
            [
                new() { Name = "MP3", Url = "https://example.test/stream" },
                new() { Name = "HLS", Url = "https://example.test/live/master.m3u8?x=1" },
                new() { Name = "Marked", Url = "https://example.test/playlist", Hls = true },
                new() { Name = "NHK", Url = "https://radio-stream.nhk.jp/hls/live/x/master.m3u8" }
            ],
            TestStreams = [new() { Name = "Test HLS", Url = "https://example.test/test.m3u8" }]
        };
        var navi = new NaviService(p, "test_track", false, null, null, []);
        using var info = JsonDocument.Parse(navi.Info());
        var radio = info.RootElement.GetProperty("radio").EnumerateArray().ToArray();
        var relay = info.RootElement.GetProperty("radioRelay");
        var off = JsonDocument.Parse(new NaviService(new NaviParams { Enabled = true, RadioRelay = NaviRadioRelayMode.Off, RadioStations = p.RadioStations }, "t", false, null, null, []).Info());

        Assert.Multiple(() =>
        {
            Assert.That(radio.Select(r => r.TryGetProperty("relay", out var id) ? id.GetInt32() : -1), Is.EqualTo(new[] { -1, 1, 2, -1 }),
                "the .m3u8 address and the station marked Hls; not the MP3 stream, not NHK (deny list)");
            Assert.That(info.RootElement.GetProperty("testStreams")[0].GetProperty("relay").GetInt32(), Is.EqualTo(4), "test streams come after the stations");
            Assert.That(relay.GetProperty("mode").GetString(), Is.EqualTo("stations"), "the default: the owner's stations only");
            Assert.That(relay.GetProperty("formats")[0].GetString(), Is.EqualTo("aac"));
            Assert.That(relay.GetProperty("format").GetString(), Is.EqualTo("aac"));
            Assert.That(off.RootElement.GetProperty("radioRelay").GetProperty("mode").GetString(), Is.EqualTo("off"));
            Assert.That(off.RootElement.GetProperty("radio").EnumerateArray().Any(r => r.TryGetProperty("relay", out _)), Is.False);
        });

        navi.Dispose();
        await Task.CompletedTask;
    }

    [Test]
    public void Script_PlaysRelayedStationsThroughTheServer()
    {
        string lua = Encoding.UTF8.GetString(NaviOnline.Script());

        Assert.Multiple(() =>
        {
            Assert.That(lua, Does.Contain("relay = tonumber(s.relay)"), "the station's relay id from the info");
            Assert.That(lua, Does.Contain("method(player, 'setSource', Radio.source(station))"), "the media player gets the relay's address");
            Assert.That(lua, Does.Contain("'/acg/navi/radio/' .. tostring(Net.headers['X-Car-Id']) .. '/' .. tostring(Net.headers['X-Api-Key']) .. '/' .. path .. '.' .. format"),
                "the form of GetRadioOfPlayer: the key in the path, the format as the extension");
            Assert.That(lua, Does.Contain("'#relay-' .. format").And.Contain("'#relay-none'"), "the diagnostics page tries both formats and the address itself");
        });
    }

    [Test]
    public void Settings_AreWrittenCheckedAndRead()
    {
        static List<string> Errors(NaviParams navi)
        {
            var configuration = (ACServerConfiguration)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
            typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, new ACExtraConfiguration { Navi = navi });
            return new ACServerConfigurationValidator().Validate(configuration).Errors.Where(e => e.PropertyName.Contains("Navi")).Select(e => e.ErrorMessage).ToList();
        }

        string path = Path.Join(Path.GetTempPath(), $"acg_navi_relay_{Guid.NewGuid():N}.yml");
        try
        {
            new ACExtraConfiguration().ToFile(path);
            string written = File.ReadAllText(path);
            File.WriteAllText(path, """
                Navi:
                  Enabled: true
                  RadioRelay: Any
                  RadioRelayFormat: Mp3
                  RadioRelayDenyHosts:
                  - example.com
                  RadioStations:
                  - Name: HLS
                    Url: https://example.test/playlist
                    Hls: true
                """);
            var read = ACExtraConfiguration.FromFile(path).Navi;

            Assert.Multiple(() =>
            {
                Assert.That(written, Does.Contain("RadioRelay: Stations").And.Contain("RadioRelayFormat: Aac").And.Contain("RadioRelayMaxStations: 4")
                    .And.Contain("RadioRelayDenyHosts: []").And.Contain("RadioRelayLocalStations: false"));
                Assert.That(written, Does.Not.Contain("BuiltInRelayDenyHosts"));
                Assert.That(read.RadioRelay, Is.EqualTo(NaviRadioRelayMode.Any));
                Assert.That(read.RadioRelayFormat, Is.EqualTo(NaviRadioRelayFormat.Mp3));
                Assert.That(read.RadioRelayDenyHosts, Is.EqualTo(new[] { "example.com" }));
                var policy = new NaviRadioAddressPolicy(read.RadioRelayDenyHosts, true);
                Assert.That(policy.IsDenied("example.com") && policy.IsDenied("www.nhk.or.jp") && policy.IsDenied("radiko.jp"), Is.True,
                    "the owner's list adds to NHK and radiko, which stay denied");
                Assert.That(read.RadioStations.Single().Hls, Is.True);

                Assert.That(Errors(new NaviParams()), Is.Empty);
                Assert.That(Errors(new NaviParams { RadioRelay = (NaviRadioRelayMode)9 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { RadioRelayMp3Kbps = 16 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { RadioRelayMaxStations = 0 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { RadioRelayMaxListenersPerPlayer = 9 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { RadioRelayDenyHosts = ["https://example.com/"] }), Has.Count.EqualTo(1), "a host, not an address");
                Assert.That(Errors(new NaviParams { RadioRelayDenyHosts = ["*.example.com", "radio*.example.org"] }), Is.Empty);
                Assert.That(AssettoServer.Server.Driving.OnlineLobby.Features(), Does.Contain("navi-radio-relay"), "AC Garage writes these keys only for builds that list the feature");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
