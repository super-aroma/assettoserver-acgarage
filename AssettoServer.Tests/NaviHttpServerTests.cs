using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssettoServer.Network.Http;
using AssettoServer.Network.Http.Authentication;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Navi;
using AssettoServer.Shared.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>The same over a real HTTP server: addresses, the players' key, query strings, gzip</summary>
public class NaviHttpServerTests
{
    private const string Key = "0123456789ABCDEF0123456789ABCDEF";

    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _voiceRoot = null!;
    private NaviVoice _voice = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        _voiceRoot = Path.Join(Path.GetTempPath(), $"acg_navi_http_voice_{Guid.NewGuid():N}");
        NaviScriptFixtureTests.WritePack(_voiceRoot, "default", ["dist.soon", "dir.right", "rem.km.15"]);
        _voice = new NaviVoice([_voiceRoot], "");
        var navi = new NaviService(new AssettoServer.Server.Configuration.NaviParams { Enabled = true }, "test_track", false, NaviRoads.Exit().Graph(), null,
            NaviLandmarks.Parse("[TELEPORT_DESTINATIONS]\nPOINT_0 = Gate\nPOINT_0_POS = 2500,0.4,10\nPOINT_0_GROUP = 芝浦"), _voice);

        // Two car slots; a player sits in the second, on the right lane at x = 100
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
        cars[1].Status.Position = P(100, 3, 0.4f);
        cars[1].Status.Velocity = new Vector3(20, 0, 0);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(navi);
        builder.Services.AddSingleton(manager);
        builder.Services.AddAuthentication(o => o.DefaultScheme = "")
            .AddScheme<ACClientAuthenticationSchemeOptions, ACClientAuthenticationHandler>(ACClientAuthenticationSchemeOptions.Scheme, _ => { });
        builder.Services.AddAuthorization();
        // The navi's controller only: the server's other controllers need the whole server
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
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    private sealed class OnlyNavi : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == typeof(NaviController);
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_voiceRoot, true);
    }

    private Task<HttpResponseMessage> Get(string address, string? carId = null, string? key = null, string? acceptEncoding = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (carId != null) request.Headers.Add("X-Car-Id", carId);
        if (key != null) request.Headers.Add("X-Api-Key", key);
        if (acceptEncoding != null) request.Headers.Add("Accept-Encoding", acceptEncoding);
        return _http.SendAsync(request);
    }

    [Test]
    public async Task InfoAndGraph_AreForAnyone()
    {
        using var info = await Get("/acg/navi/info");
        using var graph = await Get("/acg/navi/graph");
        using var json = JsonDocument.Parse(await info.Content.ReadAsStringAsync());
        string hash = json.RootElement.GetProperty("graph").GetProperty("hash").GetString()!;
        using var cached = await Get($"/acg/navi/graph?v={hash}&format=lua&parts=1", acceptEncoding: "gzip");

        Assert.Multiple(async () =>
        {
            Assert.That(info.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(info.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/json"));
            Assert.That(json.RootElement.GetProperty("landmarks")[0].GetProperty("group").GetString(), Is.EqualTo("芝浦"));
            Assert.That(graph.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(JsonDocument.Parse(await graph.Content.ReadAsStringAsync()).RootElement.GetProperty("edges").GetArrayLength(), Is.EqualTo(4));
            Assert.That(graph.Headers.CacheControl?.NoCache, Is.True);

            Assert.That(cached.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/x-lua"));
            Assert.That(cached.Content.Headers.ContentEncoding, Is.EqualTo(new[] { "gzip" }));
            Assert.That(cached.Headers.CacheControl?.MaxAge, Is.EqualTo(TimeSpan.FromDays(365)));
            using var unzipped = new GZipStream(await cached.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
            string lua = await new StreamReader(unzipped).ReadToEndAsync();
            Assert.That(lua.Split('\n'), Has.Length.EqualTo(2));
            Assert.That(lua, Does.StartWith("{version=2,hash=\"" + hash + "\""));
        });
    }

    [Test]
    public async Task Voice_IsServedAsTheScriptAsksForIt()
    {
        string rev = _voice.Revision(_voice.Pack!);
        using var manifest = await Get($"/acg/navi/voice/default/manifest.json?format=lua&r={rev}");
        using var clip = await Get($"/acg/navi/voice/default/clips/rem.km.15.mp3?r={rev}");
        using var said = await Get($"/acg/navi/say/default/dist.soon,dir.right.mp3?r={rev}");
        using var byQuery = await Get("/acg/navi/say?v=default&c=dist.soon,dir.right");
        using var credits = await Get("/acg/navi/voice/default/CREDITS.txt");
        using var missing = await Get("/acg/navi/say/default/dist.soon,dir.left.mp3");
        using var outside = await Get("/acg/navi/voice/default/clips/..%2F..%2Fmanifest.json");
        var part = new HttpRequestMessage(HttpMethod.Get, $"/acg/navi/say/default/dist.soon,dir.right.mp3?r={rev}");
        part.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(192, 383);
        using var range = await _http.SendAsync(part);

        Assert.Multiple(async () =>
        {
            Assert.That(manifest.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/x-lua"));
            Assert.That(await manifest.Content.ReadAsStringAsync(), Does.StartWith("{id=\"default\"").And.Contain("[\"rem.km.15\"]="));
            Assert.That(manifest.Headers.CacheControl?.MaxAge, Is.EqualTo(TimeSpan.FromDays(365)), "by the pack's revision: for good");

            Assert.That(clip.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(clip.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/mpeg"));
            Assert.That((await clip.Content.ReadAsByteArrayAsync()).Length, Is.EqualTo(4 * 192));
            Assert.That(clip.Headers.AcceptRanges, Does.Contain("bytes"), "media players ask for parts of a file");

            Assert.That(said.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(said.Content.Headers.ContentType?.MediaType, Is.EqualTo("audio/mpeg"));
            Assert.That((await said.Content.ReadAsByteArrayAsync()).Length, Is.EqualTo(8 * 192));
            Assert.That(said.Headers.CacheControl?.MaxAge, Is.EqualTo(TimeSpan.FromDays(365)));
            Assert.That(range.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.PartialContent));
            Assert.That((await range.Content.ReadAsByteArrayAsync()).Length, Is.EqualTo(192));
            Assert.That((await byQuery.Content.ReadAsByteArrayAsync()).Length, Is.EqualTo(8 * 192));
            Assert.That(byQuery.Headers.CacheControl?.NoCache, Is.True, "without the revision: asked again each time");

            Assert.That(credits.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/plain"));
            Assert.That(credits.Content.Headers.ContentType?.CharSet, Is.EqualTo("utf-8"));
            Assert.That(await credits.Content.ReadAsStringAsync(), Does.Contain("VOICEVOX Nemo"));
            Assert.That(missing.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
            Assert.That(outside.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
        });
    }

    [Test]
    public async Task Route_NeedsThePlayersKey()
    {
        using var anonymous = await Get("/acg/navi/route?to=2500,0");
        using var wrongKey = await Get("/acg/navi/route?to=2500,0", "1", "FFFF");
        using var emptySlot = await Get("/acg/navi/route?to=2500,0", "0", Key);
        using var noSuchSlot = await Get("/acg/navi/route?to=2500,0", "99", Key);
        using var route = await Get("/acg/navi/route?to=2500,0&line=0", "1", Key);
        using var toLandmark = await Get("/acg/navi/route?lm=0&format=lua", "1", Key);
        using var nonsense = await Get("/acg/navi/route?to=here", "1", Key);

        Assert.Multiple(async () =>
        {
            Assert.That(anonymous.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Unauthorized));
            Assert.That(wrongKey.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Unauthorized));
            Assert.That(emptySlot.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Unauthorized));
            Assert.That(noSuchSlot.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Unauthorized), "a car id that is not a slot is a wrong key, not a server error");

            Assert.That(route.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            using var json = JsonDocument.Parse(await route.Content.ReadAsStringAsync());
            // From the player's car at x = 100
            Assert.That(json.RootElement.GetProperty("length").GetDouble(), Is.EqualTo(2400).Within(2));
            Assert.That(json.RootElement.TryGetProperty("line", out _), Is.False);

            Assert.That(toLandmark.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/x-lua"));
            Assert.That(await toLandmark.Content.ReadAsStringAsync(), Does.StartWith("{ok=true,length=2400").And.Contain("landmark={id=0,group=\"芝浦\""));
            Assert.That(nonsense.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest));
        });
    }
}
