using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssettoServer.Network.Http;
using AssettoServer.Network.Http.Authentication;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using AssettoServer.Shared.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AssettoServer.Tests;

/// <summary>/acg/navi/radio over a real HTTP server: the players' key in the query (the media player sends no headers), formats, refusals</summary>
public class NaviRadioHttpTests
{
    private const string Key = "0123456789ABCDEF0123456789ABCDEF";

    private NaviRadioTestServer _stations = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private NaviService _navi = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        string root = NaviRadioFixtures.RequireRoot();
        _stations = await NaviRadioTestServer.StartAsync(root);
        _stations.Playlist("/enc.m3u8", () => "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:6,\na.ts\n");
        _stations.Playlist("/loop.m3u8", NaviRadioFixtures.Live("ts", window: 4, step: 1, loop: true));
        var p = new NaviParams
        {
            Enabled = true, RadioRelayLocalStations = true,
            RadioStations =
            [
                new() { Name = "Plain", Url = "https://example.test/stream.mp3" },
                new() { Name = "HLS", Url = _stations.Url("ts/index.m3u8").AbsoluteUri },
                new() { Name = "Encrypted", Url = _stations.Url("enc.m3u8").AbsoluteUri },
                new() { Name = "Live", Url = _stations.Url("loop.m3u8").AbsoluteUri }
            ]
        };
        _navi = new NaviService(p, "test_track", false, null, null, []);
        _navi.Radio.Dispose();
        _navi.Radio = new NaviRadioRelay(p, () => [], null) { Timing = new NaviRadioTiming { ReloadScale = 0.05, LeadSeconds = 2, Linger = TimeSpan.FromMilliseconds(200) } };

        var manager = (EntryCarManager)RuntimeHelpers.GetUninitializedObject(typeof(EntryCarManager));
        var cars = new EntryCar[2];
        for (int i = 0; i < cars.Length; i++)
        {
            cars[i] = (EntryCar)RuntimeHelpers.GetUninitializedObject(typeof(EntryCar));
            typeof(EntryCar).GetProperty(nameof(EntryCar.Status))!.SetValue(cars[i], new CarStatus());
        }

        typeof(EntryCarManager).GetField($"<{nameof(EntryCarManager.EntryCars)}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, cars);
        var client = (ACTcpClient)RuntimeHelpers.GetUninitializedObject(typeof(ACTcpClient));
        typeof(ACTcpClient).GetField("<ApiKey>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, Key);
        client.SessionId = 1;
        client.Name = "Player";
        client.EntryCar = cars[1];
        cars[1].Client = client;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_navi);
        builder.Services.AddSingleton(manager);
        builder.Services.AddAuthentication(o => o.DefaultScheme = "")
            .AddScheme<ACClientAuthenticationSchemeOptions, ACClientAuthenticationHandler>(ACClientAuthenticationSchemeOptions.Scheme, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(NaviController).Assembly));
            parts.FeatureProviders.Add(new OnlyNavi());
        });
        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()), Timeout = TimeSpan.FromSeconds(60) };
    }

    private sealed class OnlyNavi : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == typeof(NaviController);
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        _http?.Dispose();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        _navi?.Dispose();
        if (_stations != null) await _stations.DisposeAsync();
    }

    private Task<HttpResponseMessage> Get(string address, string? carId = null, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (carId != null) request.Headers.Add("X-Car-Id", carId);
        if (key != null) request.Headers.Add("X-Api-Key", key);
        return _http.SendAsync(request);
    }

    [Test]
    public async Task Stream_IsForConnectedPlayersOnly()
    {
        int started = _navi.Radio.UpstreamStarts;
        using var none = await Get("/acg/navi/radio/1.aac");
        using var wrongKey = await Get($"/acg/navi/radio/1.aac?car=1&key={Key[..^1]}0");
        using var emptySlot = await Get($"/acg/navi/radio/1.aac?car=0&key={Key}");
        using var noSuchCar = await Get($"/acg/navi/radio/1.aac?car=9&key={Key}");
        using var wrongHeader = await Get("/acg/navi/radio/1.aac", "1", "nope");
        using var wrongPath = await Get($"/acg/navi/radio/1/{Key[..^1]}0/1.aac");

        Assert.Multiple(() =>
        {
            foreach (var response in new[] { none, wrongKey, emptySlot, noSuchCar, wrongHeader, wrongPath })
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(_navi.Radio.UpstreamStarts, Is.EqualTo(started), "nothing was fetched for them");
        });
    }

    [Test]
    public async Task Stream_IsAdtsThatFfmpegDecodes_WithTheKeyInThePathTheQueryOrTheHeaders()
    {
        // The script's form: the key in the path, so the address ends in the format's extension
        using var path = await Get($"/acg/navi/radio/1/{Key}/1.aac");
        byte[] body = await path.Content.ReadAsByteArrayAsync();
        using var headers = await Get("/acg/navi/radio/1?f=aac", "1", Key);
        byte[] again = await headers.Content.ReadAsByteArrayAsync();
        using var query = await Get($"/acg/navi/radio/1.aac?car=1&key={Key}");
        byte[] third = await query.Content.ReadAsByteArrayAsync();
        var all = NaviRadioFixtures.SourcePayloads();
        var (code, pcm, errors) = NaviRadioFixtures.Ffmpeg(body, "-v", "error", "-f", "aac", "-i", "pipe:0", "-f", "s16le", "-ac", "1", "pipe:1");

        Assert.Multiple(() =>
        {
            Assert.That(path.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(path.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/aac"));
            Assert.That(path.Headers.TransferEncodingChunked, Is.True, "a stream without a length, as the stations send theirs");
            Assert.That(path.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(NaviRadioFixtures.AssertContiguous(all, NaviRadioFixtures.AdtsFrames(body).Select(f => f.Payload).ToList()), Is.EqualTo(0));
            Assert.That((code, errors), Is.EqualTo((0, "")));
            Assert.That(pcm.Length / 2, Is.EqualTo(all.Count * 1024), "every frame decodes, the whole 12 s");
            Assert.That(headers.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(again, Is.EqualTo(body));
            Assert.That(third, Is.EqualTo(body));
        });
    }

    [Test]
    public async Task Mp3_IsOfferedWhenFfmpegIsThere()
    {
        using var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/acg/navi/radio/1/{Key}/3.mp3"));
        using var response = await _http.GetAsync($"/acg/navi/radio/1/{Key}/3.mp3", HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        byte[] start = new byte[4096];
        int read = 0;
        while (read < start.Length && await stream.ReadAsync(start.AsMemory(read)) is var n and > 0) read += n;

        Assert.Multiple(() =>
        {
            Assert.That(head.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(head.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/mpeg"));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/mpeg"));
            Assert.That(NaviRadioAudio.MpegFrame(start, out _, out _, out _), Is.GreaterThan(0), "it starts with an MPEG frame");
        });
    }

    [Test]
    public async Task Refusals_HaveTheirStatus()
    {
        using var plain = await Get($"/acg/navi/radio/0.aac?car=1&key={Key}");
        using var unknown = await Get($"/acg/navi/radio/7.aac?car=1&key={Key}");
        using var format = await Get($"/acg/navi/radio/1.ogg?car=1&key={Key}");
        using var player = await Get($"/acg/navi/radio/url.aac?car=1&key={Key}&u={Uri.EscapeDataString("https://example.test/a.m3u8")}");
        using var encrypted = await Get($"/acg/navi/radio/2.aac?car=1&key={Key}");
        string reason = await encrypted.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(plain.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "an MP3 stream plays without the relay");
            Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(format.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(player.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "players' addresses need RadioRelay: Any");
            Assert.That(encrypted.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(reason, Does.Contain("encrypted"));
        });
    }
}
