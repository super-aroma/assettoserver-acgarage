using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Server.OpenSlotFilters;
using YamlDotNet.Serialization;

namespace AssettoServer.Tests;

/// <summary>ACGarage Online on the game server: money entries, entitlements at join, the server browser heartbeat, /acg/cars</summary>
public class OnlineTests
{
    private const string Taro = "76561198000000001";
    private const string Hanako = "76561198000000002";
    // The ranking server's TX_ID
    private static readonly Regex TxId = new("^[A-Za-z0-9_.:-]{1,64}$");

    private static RankingParams OfficialRanking() => new()
    {
        Url = RankingParams.OfficialRankingUrl, ServerId = "shutoko-1", Key = "server-key-0123456789abcdef", Salt = "official-salt-0123456789"
    };

    /// <summary>The same values with a ranking server of one's own: a community server</summary>
    private static RankingParams OwnRanking()
    {
        var r = OfficialRanking();
        r.Url = "https://acg.example.com";
        return r;
    }

    /// <summary>Driving on an official server the ranking server confirmed at the start (OfficialCheck)</summary>
    private static DrivingParams OfficialDriving() => new() { Enabled = true, Ranking = OfficialRanking(), Registered = true };

    /// <summary>A configuration with only these extra settings: the constructor would read server_cfg.ini and entry_list.ini</summary>
    private static ACServerConfiguration Configuration(ACExtraConfiguration extra)
    {
        var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, extra);
        return configuration;
    }

    [Test]
    public void MoneyLedger_SmallAmountsAddUpPerDriverAndReason()
    {
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 10, MoneyReasons.Distance);
        ledger.Add(Taro, 5, MoneyReasons.Distance);
        ledger.Add(Taro, 1000, MoneyReasons.Streak);
        ledger.Add(Hanako, 7, MoneyReasons.Distance);
        ledger.Add(Taro, -15000, MoneyReasons.Ticket);
        ledger.Add(Taro, -15000, MoneyReasons.Ticket);
        ledger.Add(Taro, 0, MoneyReasons.Reward);

        var e = ledger.Entries;
        Assert.That(e.Select(m => (m.Driver, m.Delta, m.Reason)), Is.EqualTo(new[]
        {
            (Taro, 15L, "distance"), (Taro, 1000L, "streak"), (Hanako, 7L, "distance"), (Taro, -15000L, "ticket"), (Taro, -15000L, "ticket")
        }), "distance and streaks add up, a ticket is one entry each, nothing for 0");
        Assert.That(e.Select(m => m.Tx).Distinct().Count(), Is.EqualTo(5));
        Assert.That(e.All(m => TxId.IsMatch(m.Tx)));
        Assert.That(ledger.Pending(Taro), Is.EqualTo(15 + 1000 - 30000));
        Assert.That(ledger.Queued, Is.EqualTo(5));
    }

    [Test]
    public void MoneyLedger_ASentEntryNeverChanges_AndGoesAgainTheSame()
    {
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 10, MoneyReasons.Distance);
        var first = ledger.Take(500, 1000).Single();
        Assert.That((first.Delta, ledger.Queued), Is.EqualTo((10L, 0)));

        ledger.Add(Taro, 5, MoneyReasons.Distance);
        Assert.That(first.Delta, Is.EqualTo(10), "in flight: not changed");
        Assert.That(ledger.Entries, Has.Count.EqualTo(2));
        Assert.That(ledger.Take(500, 2000).Single().Delta, Is.EqualTo(5), "only the new one is waiting");

        // Both reports failed: everything again, the first one as it was
        ledger.Restore(ledger.Entries.Select(m => m.Tx).ToArray());
        ledger.Add(Taro, 3, MoneyReasons.Distance);
        var again = ledger.Take(500, 3000);
        Assert.That(again.Select(m => (m.Tx, m.Delta)), Is.EqualTo(new[] { (first.Tx, 10L), (ledger.Entries[1].Tx, 5L), (ledger.Entries[2].Tx, 3L) }),
            "sent before: never added to again, even when it is back in the queue");
        Assert.That(ledger.Pending(Taro), Is.EqualTo(18), "entries in flight still count");
    }

    [Test]
    public void MoneyLedger_AcknowledgeClearsOnlyTheEntriesOfThatReport()
    {
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, -15000, MoneyReasons.Ticket);
        ledger.Add(Hanako, -50000, MoneyReasons.Escape);
        ledger.Add(Taro, 5000, MoneyReasons.Reward);
        var taken = ledger.Take(2, 1000);
        Assert.That(taken.Select(m => m.Reason), Is.EqualTo(new[] { "ticket", "escape" }), "the oldest first, at most 2");
        Assert.That(ledger.Queued, Is.EqualTo(1));

        ledger.Add(Taro, 100, MoneyReasons.Distance);
        var done = ledger.Acknowledge([taken[0].Tx, taken[1].Tx, "unknown"]);
        Assert.That(done.Select(d => (d.Entry.Reason, d.FirstSentAt)), Is.EqualTo(new[] { ("ticket", 1000L), ("escape", 1000L) }));
        Assert.That(ledger.Entries.Select(m => m.Reason), Is.EqualTo(new[] { "reward", "distance" }));
        Assert.That((ledger.Pending(Taro), ledger.Pending(Hanako)), Is.EqualTo((5100L, 0L)));

        // An entry not in flight is not taken as done
        Assert.That(ledger.Acknowledge([ledger.Entries[0].Tx]), Is.Empty);
        Assert.That(ledger.Entries, Has.Count.EqualTo(2));
    }

    [Test]
    public void MoneyLedger_SplitsAmountsBeyondTheRankingServersLimit()
    {
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, -2_500_000_000, MoneyReasons.Other);
        Assert.That(ledger.Entries.Select(m => m.Delta), Is.EqualTo(new[] { -1_000_000_000L, -1_000_000_000L, -500_000_000L }));

        ledger.Add(Hanako, MoneyLedger.MaxDelta, MoneyReasons.Distance);
        ledger.Add(Hanako, 1, MoneyReasons.Distance);
        Assert.That(ledger.Entries.Skip(3).Select(m => m.Delta), Is.EqualTo(new[] { MoneyLedger.MaxDelta, 1L }), "a full entry takes no more");
    }

    [Test]
    public void MoneyLedger_SurvivesARestart_InFlightEntriesGoAgainWithTheSameTx()
    {
        string dir = Path.Join(Path.GetTempPath(), "acg-online-" + Guid.NewGuid().ToString("N"));
        string path = Path.Join(dir, "driving.json");
        try
        {
            var data = new DrivingData();
            var ledger = new MoneyLedger(data.PendingMoney);
            ledger.Add(Taro, 100, MoneyReasons.Distance);
            var sent = ledger.Take(500, 1000).Single();
            ledger.Add(Taro, 50, MoneyReasons.Distance);
            ledger.Add(Taro, -15000, MoneyReasons.Ticket);
            // The server stops before the answer (the entry of 50 may have gone out too, after the last save)
            DrivingStore.Save(path, data);

            var read = DrivingStore.Load(path);
            Assert.That(read.PendingMoney.Select(m => (m.Driver, m.Delta, m.Reason)), Is.EqualTo(new[]
            {
                (Taro, 100L, "distance"), (Taro, 50L, "distance"), (Taro, -15000L, "ticket")
            }));

            var restarted = new MoneyLedger(read.PendingMoney);
            restarted.Add(Taro, 25, MoneyReasons.Distance);
            Assert.That(read.PendingMoney.Select(m => m.Delta), Is.EqualTo(new[] { 100L, 50L, -15000L, 25L }), "entries from before the stop never change");
            Assert.That(restarted.Pending(Taro), Is.EqualTo(100 + 50 - 15000 + 25));
            var again = restarted.Take(500, 5000);
            Assert.That(again.Select(m => (m.Tx, m.Delta)).Take(3), Is.EqualTo(data.PendingMoney.Select(m => (m.Tx, m.Delta))),
                "the same tx and amount: the ranking server applies each once");
            Assert.That(again[0].Tx, Is.EqualTo(sent.Tx));

            restarted.Acknowledge(again.Select(m => m.Tx));
            DrivingStore.Save(path, read);
            Assert.That(DrivingStore.Load(path).PendingMoney, Is.Empty);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public void Report_CarriesMoneyEntriesOnlyWhenThereAreSome()
    {
        Assert.That(RankingProtocol.Serialize(new RankingReport()), Is.EqualTo("{\"drivers\":[],\"laps\":[]}"), "as before: the signature vectors hold");
        string body = RankingProtocol.Serialize(new RankingReport { Money = [new RankingMoney { Id = "ab", Delta = -15000, Reason = MoneyReasons.Ticket, Tx = "t1" }] });
        Assert.That(body, Is.EqualTo("{\"drivers\":[],\"laps\":[],\"money\":[{\"id\":\"ab\",\"delta\":-15000,\"reason\":\"ticket\",\"tx\":\"t1\"}]}"));
    }

    [Test]
    public void Entitlements_MoneyIsTheWalletsPlusTheEntriesItCantHave()
    {
        var tiers = new DrivingParams().Tiers;
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 300, MoneyReasons.Distance);
        ledger.Take(500, 1000);
        ledger.Add(Taro, -15000, MoneyReasons.Ticket);
        ledger.Add(Hanako, 999, MoneyReasons.Distance);

        long notIn = ledger.NotIn(Taro, 2000, out bool unsure);
        Assert.That((notIn, unsure), Is.EqualTo((-15_000L, true)), "the 300 went out before the answer: it may have it already");
        Assert.That((ledger.NotIn(Taro, 500, out unsure), unsure), Is.EqualTo((300L - 15_000, false)), "an answer from before it went out can't have it");
        Assert.That((ledger.NotIn(Hanako, 2000, out unsure), unsure), Is.EqualTo((999L, false)));
        var r = new DriverRecord { Money = 1_000_000, Tiers = ["S"] };
        OnlineWallet.Apply(r, new Entitlement { Tiers = ["C", "B"], Money = 50_000 }, notIn);
        Assert.That(r.Money, Is.EqualTo(50_000 - 15_000), "the local money and classes are only a cache");
        Assert.That(r.Tiers, Is.EqualTo(new[] { "C", "B" }));
        Assert.That((TierRules.HasAccess(r, tiers, "B"), TierRules.HasAccess(r, tiers, "A")), Is.EqualTo((true, false)));
    }

    [Test]
    public void EntitlementCache_FreshForAMinute_AndKeepsUpWithAcknowledgedEntries()
    {
        var cache = new EntitlementCache();
        Assert.That((cache.Get(Taro), cache.IsFresh(Taro, 0)), Is.EqualTo(((Entitlement?)null, false)));

        cache.Set(Taro, new Entitlement { Tiers = ["C"], Money = 1000 }, 100);
        Assert.That(cache.IsFresh(Taro, 100 + 59_999), Is.True);
        Assert.That(cache.IsFresh(Taro, 100 + 60_000), Is.False, "asked again after a minute, kept as the fallback");
        Assert.That(cache.Get(Taro)!.Money, Is.EqualTo(1000));

        // Taken for a report after the answer: the answer doesn't have it, the pending entries won't either once it is done
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 200, MoneyReasons.Distance);
        ledger.Take(500, 150);
        cache.Acknowledged(ledger.Acknowledge(ledger.Entries.Select(m => m.Tx).ToArray()));
        Assert.That(cache.Get(Taro)!.Money + ledger.Pending(Taro), Is.EqualTo(1200));

        // An answer from after the entry went out may or may not have it (the lookup and the report cross): asked again
        ledger.Add(Taro, 300, MoneyReasons.Distance);
        ledger.Take(500, 250);
        cache.Set(Taro, new Entitlement { Money = 1500 }, 300);
        cache.Acknowledged(ledger.Acknowledge(ledger.Entries.Select(m => m.Tx).ToArray()));
        Assert.That((cache.Get(Taro)!.Money, cache.IsFresh(Taro, 310)), Is.EqualTo((1500L, false)));
        cache.Set(Taro, new Entitlement { Money = 1500 }, 320);
        Assert.That(cache.IsFresh(Taro, 330), Is.True, "a new answer is sure again");
    }

    [Test]
    public void EntitlementCache_AResendAfterTheAnswerIsNotAddedTwice()
    {
        // Sent at 100 and applied, but the reply was lost; the answer at 200 has it; the resend at 300 is acknowledged
        var cache = new EntitlementCache();
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 500, MoneyReasons.Ticket);
        string[] sent = ledger.Take(500, 100).Select(m => m.Tx).ToArray();
        ledger.Restore(sent);
        cache.Set(Taro, new Entitlement { Money = 1500 }, 200);
        ledger.Take(500, 300);
        cache.Acknowledged(ledger.Acknowledge(sent));
        Assert.That((cache.Get(Taro)!.Money, cache.IsFresh(Taro, 310)), Is.EqualTo((1500L, false)));

        // Read from driving.json: it may have gone out before the stop, so any answer is unsure about it
        var loaded = new MoneyLedger(new List<MoneyEntry> { new() { Driver = Taro, Delta = 50, Reason = MoneyReasons.Distance, Tx = "t1" } });
        cache.Set(Taro, new Entitlement { Money = 1500 }, 400);
        loaded.Take(500, 410);
        cache.Acknowledged(loaded.Acknowledge(["t1"]));
        Assert.That((cache.Get(Taro)!.Money, cache.IsFresh(Taro, 420)), Is.EqualTo((1500L, false)));
    }

    [Test]
    public void Entitlements_ParseTheRankingServersAnswer()
    {
        var answer = RankingProtocol.ParseEntitlements("{\"e8ffe19b452148d111e8da4e7b666e6b\":{\"tiers\":[\"C\",\"B\"],\"money\":-12345},\"x\":{\"tiers\":null,\"money\":0}}");
        Assert.That(answer, Is.Not.Null);
        var e = answer!["e8ffe19b452148d111e8da4e7b666e6b"];
        Assert.That(e.Tiers, Is.EqualTo(new[] { "C", "B" }));
        Assert.That(e.Money, Is.EqualTo(-12345));
        Assert.That(answer["x"].Tiers, Is.Empty);
        Assert.That(RankingProtocol.ParseEntitlements("[]"), Is.Null);
        Assert.That(RankingProtocol.ParseEntitlements("<html>"), Is.Null);
    }

    private static string Hmac(string key, string message) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(message))).ToLowerInvariant();

    [Test]
    public void SignedGet_SignsThePathAndQueryLikeTheWorker()
    {
        var uri = RankingProtocol.EntitlementsUri("https://acg.example.com/", ["abc"]);
        Assert.That(uri.ToString(), Is.EqualTo("https://acg.example.com/v1/entitlements?ids=abc"));
        Assert.That(RankingProtocol.SignedGet(uri), Is.EqualTo("GET /v1/entitlements?ids=abc"));
        Assert.That(RankingProtocol.Sign("k", "s", 1, RankingProtocol.SignedGet(uri)), Is.EqualTo(Hmac("k", "s\n1\nGET /v1/entitlements?ids=abc")));

        // A Url with a path: everything after the origin is signed (wallet.ts: url.href.slice(url.origin.length))
        var prefixed = RankingProtocol.EntitlementsUri("https://example.com/acg", ["a", "b"]);
        Assert.That(RankingProtocol.SignedGet(prefixed), Is.EqualTo("GET /acg/v1/entitlements?ids=a,b"));

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        RankingProtocol.SignRequest(request, "shutoko-1", "server-key-0123456789abcdef", RankingProtocol.SignedGet(uri));
        string time = request.Headers.GetValues(RankingProtocol.TimeHeader).Single();
        Assert.That(request.Headers.GetValues(RankingProtocol.ServerHeader).Single(), Is.EqualTo("shutoko-1"));
        Assert.That(long.Parse(time), Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Within(60_000));
        Assert.That(request.Headers.GetValues(RankingProtocol.SignatureHeader).Single(),
            Is.EqualTo(Hmac("server-key-0123456789abcdef", $"shutoko-1\n{time}\nGET /v1/entitlements?ids=abc")));
    }

    [Test]
    public void Heartbeat_TheServerAsTheServerBrowserListsIt()
    {
        var server = new ServerConfiguration
        {
            Name = "ACG Shutoko", TcpPort = 9601, UdpPort = 9602, HttpPort = 8082, Track = "csp/2144/../H/../shutoko_revival_project_beta", TrackConfig = "main"
        };
        var heartbeat = OnlineLobby.Heartbeat(server, new OnlineParams(), clients: 3, playerSlots: 20, ["driving", "online"], "0.0.55-acg.1");
        Assert.That(RankingProtocol.Serialize(heartbeat), Is.EqualTo(
            "{\"port\":9601,\"httpPort\":8082,\"name\":\"ACG Shutoko\",\"track\":\"shutoko_revival_project_beta\",\"layout\":\"main\",\"kind\":\"driving\"," +
            "\"clients\":3,\"maxClients\":20,\"features\":[\"driving\",\"online\"],\"version\":\"0.0.55-acg.1\"}"));

        heartbeat = OnlineLobby.Heartbeat(server, new OnlineParams { Name = " Night run ", Kind = "timeattack" }, clients: 5, playerSlots: 0, [], "v");
        Assert.That((heartbeat.Name, heartbeat.Kind, heartbeat.Clients, heartbeat.MaxClients), Is.EqualTo(("Night run", "timeattack", 1, 1)),
            "the ranking server needs 1 slot at least and no more players than slots");
        Assert.That(OnlineLobby.Heartbeat(new ServerConfiguration { Track = "ks_nordschleife" }, new OnlineParams(), 0, 1, [], "v").Track, Is.EqualTo("ks_nordschleife"));
    }

    [Test]
    public async Task HeartbeatClient_ConnectsOverIpv4Only()
    {
        using var client = Ipv4HttpClient.Create(TimeSpan.FromSeconds(10));
        using var v4 = new TcpListener(IPAddress.Loopback, 0);
        v4.Start();
        var accepted = Task.Run(async () =>
        {
            using var peer = await v4.AcceptTcpClientAsync();
            var stream = peer.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
            return ((IPEndPoint)peer.Client.RemoteEndPoint!).AddressFamily;
        });
        Assert.That(await client.GetStringAsync($"http://localhost:{((IPEndPoint)v4.LocalEndpoint).Port}/"), Is.EqualTo("ok"));
        Assert.That(await accepted, Is.EqualTo(AddressFamily.InterNetwork));

        if (!Socket.OSSupportsIPv6) return;
        using var v6 = new TcpListener(IPAddress.IPv6Loopback, 0);
        v6.Start();
        int port = ((IPEndPoint)v6.LocalEndpoint).Port;
        Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync($"http://localhost:{port}/"));
        Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync($"http://[::1]:{port}/"));
        Assert.That(v6.Pending(), Is.False, "nothing came in over IPv6");
    }

    [Test]
    public void Features_OfThisBuild_AsTheServerBrowserTakesThem()
    {
        var features = OnlineLobby.Features();
        Assert.That(features, Does.Contain("online").And.Contain("driving"));
        Assert.That(features, Has.Count.LessThanOrEqualTo(16));
        Assert.That(features.All(f => Regex.IsMatch(f, "^[a-z0-9][a-z0-9-]{0,31}$")), "lobby.ts FEATURE");
        Assert.That(OnlineLobby.ParseFeatures("{\"features\":[\"a\",1,\"a\",\"b\"]}"), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(OnlineLobby.ParseFeatures("{}"), Is.Empty);
        Assert.That(OnlineLobby.ParseFeatures("{ broken"), Is.Empty);
    }

    [Test]
    public void Cars_GroupedByModelClassAndPolice()
    {
        var tiers = new DrivingParams().Tiers;
        var rows = CarSlots.Group([
            new CarSlot("ks_toyota_gt86", null, false),
            new CarSlot("ks_toyota_gt86", "b", false),
            new CarSlot("ks_toyota_gt86", null, false),
            new CarSlot("crown_police", null, true),
            new CarSlot("ks_toyota_gt86", "B", false),
            new CarSlot("ks_toyota_gt86", "x", false)
        ], tiers);
        Assert.That(rows, Is.EqualTo(new[]
        {
            new CarRow("ks_toyota_gt86", null, false, 3),
            new CarRow("ks_toyota_gt86", "B", false, 2),
            new CarRow("crown_police", null, true, 1)
        }), "in the entry list's order; a class not in Driving.Tiers is open to all, like none");

        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.That(JsonSerializer.Serialize(new CarsInfo("driving", [new TierRow("C", 0)], [rows[1]], null), web), Is.EqualTo(
            "{\"kind\":\"driving\",\"tiers\":[{\"id\":\"C\",\"price\":0}],\"cars\":[{\"model\":\"ks_toyota_gt86\",\"tier\":\"B\",\"police\":false,\"slots\":2}],\"online\":null}"));
        Assert.That(JsonSerializer.Serialize(new CarsInfo("driving", [], [], new OnlineServer(true, "shutoko-1")), web),
            Does.EndWith("\"online\":{\"official\":true,\"serverId\":\"shutoko-1\"}}"));
    }

    [Test]
    public void Official_NeedsTheServerIdKeyAndSalt_TheUrlAloneIsForTheServerBrowser()
    {
        Assert.That(new RankingParams { Url = "https://acg.example.com" }.IsOfficial, Is.False);
        var official = OfficialRanking();
        Assert.That(official.IsOfficial, Is.True);
        Assert.That(new RankingParams { ServerId = "s", Key = official.Key, Salt = official.Salt }.IsOfficial, Is.False, "no Url");
        Assert.That(OwnRanking().IsOfficial, Is.False, "another ranking server: official mode only talks to the ACGarage one");
        Assert.That(new RankingParams { Url = "http://ac-garage-ranking.studioaroma-game.workers.dev", ServerId = "s", Key = official.Key, Salt = official.Salt }.IsOfficial, Is.False, "http");
        Assert.That(new RankingParams { Url = RankingParams.OfficialRankingUrl + "/", ServerId = "s", Key = official.Key, Salt = official.Salt }.IsOfficial, Is.True, "a trailing slash");
        Assert.That(RankingParams.IsOfficialUrl(" " + RankingParams.OfficialRankingUrl.ToUpperInvariant() + "/ "), Is.True);
        Assert.That(RankingParams.IsOfficialUrl(RankingParams.OfficialRankingUrl + "/v1"), Is.False);
        Assert.That(RankingParams.IsOfficialUrl(null), Is.False);
        Assert.That(RankingParams.OfficialRankingUrl, Is.EqualTo("https://ac-garage-ranking.studioaroma-game.workers.dev"), "the app's RANKING_SERVER");

        var p = new DrivingParams { Ranking = official };
        var status = HudPackets.Status(new DriverRecord(), LicenseColor.Green, p, policeSlot: false, 0);
        Assert.That(status.Flags, Is.EqualTo(HudStatusFlags.Official), "the HUD knows classes are bought in the app");
    }

    [Test]
    public void Messages_OfficialServersSellClassesInTheApp()
    {
        Assert.That(new DrivingMessages("ja").BuyInApp(), Is.EqualTo("クラスは AC Garage アプリで購入してください"));
        Assert.That(new DrivingMessages("en").BuyInApp(), Is.EqualTo("Buy classes in the AC Garage app"));
        Assert.That(new DrivingMessages("ja").TierLocked("B", 50000, 1200, inApp: true),
            Is.EqualTo("B クラスは未購入です（50,000 Cr、所持金 1,200 Cr）。クラスは AC Garage アプリで購入してください"));
        Assert.That(new DrivingMessages("en").TierLocked("B", 50000, 1200), Does.EndWith("type /buy B in the chat"));
    }

    [Test]
    public void Driving_RunsOnOfficialServersOnly()
    {
        Assert.That(new DrivingParams().IsActive, Is.False, "off by default");
        Assert.That(new DrivingParams { Enabled = true }.IsActive, Is.False, "a community server: AI driver types only");
        Assert.That(new DrivingParams { Enabled = true, Ranking = { Url = "https://acg.example.com" } }.IsActive, Is.False, "listed in the server browser, not official");
        Assert.That(new DrivingParams { Enabled = true, Ranking = { Url = RankingParams.OfficialRankingUrl, ServerId = "shutoko-1", Key = "server-key-0123456789abcdef" } }.IsActive,
            Is.False, "no Salt");
        Assert.That(new DrivingParams { Enabled = true, Ranking = OwnRanking(), Registered = true }.IsActive, Is.False, "a ranking server of one's own: a community server");
        Assert.That(new DrivingParams { Enabled = true, Ranking = OwnRanking() }.ClaimsOfficial, Is.False);
        Assert.That(new DrivingParams { Enabled = false, Ranking = OfficialRanking() }.IsActive, Is.False, "an official server with driving off");
        Assert.That(new DrivingParams { Enabled = true, Ranking = OfficialRanking() }.IsActive, Is.False, "anyone can type the values: the ranking server has not confirmed them");
        Assert.That(OfficialDriving().IsActive, Is.True);

        // Enabled x a complete Ranking x the ranking server's word: only all three
        foreach (bool enabled in new[] { false, true })
        foreach (bool official in new[] { false, true })
        foreach (bool registered in new[] { false, true })
        {
            var p = new DrivingParams { Enabled = enabled, Ranking = official ? OfficialRanking() : new RankingParams { Url = "https://acg.example.com" }, Registered = registered };
            Assert.That(p.ClaimsOfficial, Is.EqualTo(enabled && official), $"claims: enabled {enabled}, official {official}, registered {registered}");
            Assert.That(p.IsActive, Is.EqualTo(enabled && official && registered), $"active: enabled {enabled}, official {official}, registered {registered}");
        }

        Assert.That(new DrivingParams { Enabled = true, Ranking = null!, Registered = true }.IsActive, Is.False, "an empty Ranking section");
    }

    private static bool SteamAuthRefused(bool enabled, RankingParams ranking, bool useSteamAuth)
    {
        var extra = new ACExtraConfiguration { UseSteamAuth = useSteamAuth, Driving = new DrivingParams { Enabled = enabled, Ranking = ranking } };
        var result = new ACServerConfigurationValidator().Validate(Configuration(extra));
        return result.Errors.Any(e => e.PropertyName.EndsWith(nameof(ACExtraConfiguration.UseSteamAuth)));
    }

    [Test]
    public void Validator_AnOfficialServerNeedsSteamAuth()
    {
        Assert.That(SteamAuthRefused(true, OfficialRanking(), useSteamAuth: false), Is.True, "anyone could claim another player's Steam ID and wallet");
        Assert.That(SteamAuthRefused(true, OfficialRanking(), useSteamAuth: true), Is.False);
        Assert.That(SteamAuthRefused(true, new RankingParams { Url = "https://acg.example.com" }, useSteamAuth: false), Is.False, "not official");
        Assert.That(SteamAuthRefused(true, OwnRanking(), useSteamAuth: false), Is.False, "a ranking server of one's own: a community server");
        Assert.That(SteamAuthRefused(true, new RankingParams(), useSteamAuth: false), Is.False);
        Assert.That(SteamAuthRefused(false, OfficialRanking(), useSteamAuth: false), Is.False, "driving off: not an official server");
    }

    [Test]
    public void Cars_OnAServerThatIsNotOfficial_EverySlotIsAnOrdinaryOpenOne()
    {
        CarSlot[] slots =
        [
            new("ks_toyota_gt86", null, false),
            new("ks_toyota_gt86", "B", false),
            new("crown_police", null, true),
            new("ks_toyota_gt86", "b", false)
        ];

        var community = CarSlots.Info(new DrivingParams { Enabled = true, Online = { Kind = "timeattack" }, Ranking = { Url = "https://acg.example.com" } }, slots);
        Assert.That(community.Tiers, Is.Empty, "no classes on sale");
        Assert.That(community.Cars, Is.EqualTo(new[] { new CarRow("ks_toyota_gt86", null, false, 3), new CarRow("crown_police", null, false, 1) }),
            "no class and no police: anyone takes any slot");
        Assert.That((community.Kind, community.Online), Is.EqualTo(("timeattack", (OnlineServer?)null)));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.That(JsonSerializer.Serialize(community, web), Is.EqualTo(
            "{\"kind\":\"timeattack\",\"tiers\":[],\"cars\":[{\"model\":\"ks_toyota_gt86\",\"tier\":null,\"police\":false,\"slots\":3}," +
            "{\"model\":\"crown_police\",\"tier\":null,\"police\":false,\"slots\":1}],\"online\":null}"));

        var unconfirmed = CarSlots.Info(new DrivingParams { Enabled = true, Ranking = OfficialRanking() }, slots);
        Assert.That(unconfirmed.Tiers, Is.Empty, "a complete Ranking the ranking server did not confirm: no classes on sale");
        Assert.That(unconfirmed.Cars, Is.EqualTo(new[] { new CarRow("ks_toyota_gt86", null, false, 3), new CarRow("crown_police", null, false, 1) }), "and no police");
        Assert.That(unconfirmed.Online, Is.Null);

        var official = CarSlots.Info(OfficialDriving(), slots);
        Assert.That(official.Tiers.Select(t => t.Id), Is.EqualTo(new[] { "C", "B", "A", "S" }));
        Assert.That(official.Cars, Is.EqualTo(new[]
        {
            new CarRow("ks_toyota_gt86", null, false, 1), new CarRow("ks_toyota_gt86", "B", false, 2), new CarRow("crown_police", null, true, 1)
        }));
        Assert.That(official.Online, Is.EqualTo(new OnlineServer(true, "shutoko-1")));
    }

    [Test]
    public void EntitlementCache_DropsTheAnswersOfDriversGoneForTenMinutes()
    {
        const long minute = 60_000;
        var cache = new EntitlementCache();
        cache.Set(Taro, new Entitlement { Money = 1 }, 0);
        cache.Set(Hanako, new Entitlement { Money = 2 }, 0);
        cache.Seen(Taro, 9 * minute);
        cache.Seen(Taro, 5 * minute);
        cache.Evict(10 * minute);
        Assert.That((cache.Get(Taro)?.Money, cache.Get(Hanako)), Is.EqualTo(((long?)1, (Entitlement?)null)), "still here or seen lately: kept as the fallback");
        Assert.That(cache.IsFresh(Taro, 10 * minute), Is.False, "seen is not answered: asked again at the next join");
        cache.Evict(19 * minute - 1);
        Assert.That(cache.Count, Is.EqualTo(1));
        cache.Evict(19 * minute);
        Assert.That(cache.Count, Is.EqualTo(0));

        // Many joins in a short time: never more than MaxAnswers, the ones seen longest ago go first
        for (int i = 0; i <= EntitlementCache.MaxAnswers; i++) cache.Set($"7656119900{i:D7}", new Entitlement(), i);
        Assert.That(cache.Count, Is.LessThanOrEqualTo(EntitlementCache.MaxAnswers));
        Assert.That(cache.Get($"7656119900{EntitlementCache.MaxAnswers:D7}"), Is.Not.Null);
        Assert.That(cache.Get($"7656119900{0:D7}"), Is.Null);
    }

    [Test]
    public async Task WalletLookups_OneCallPerDriver_AndOnlyAFewAtOnce()
    {
        var calls = new ConcurrentDictionary<string, int>();
        var release = new TaskCompletionSource();
        int running = 0, mostAtOnce = 0;
        async Task<Entitlement?> Fetch(string id)
        {
            calls.AddOrUpdate(id, 1, (_, n) => n + 1);
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostAtOnce, now);
            await release.Task;
            Interlocked.Decrement(ref running);
            return new Entitlement { Money = id.Length };
        }

        var lookups = new WalletLookups(Fetch, maxConcurrent: 2, wait: TimeSpan.FromMilliseconds(200));
        var taro = lookups.LookupAsync(Taro);
        var taroAgain = lookups.LookupAsync(Taro);
        var hanako = lookups.LookupAsync(Hanako);
        for (int i = 0; i < 500 && Volatile.Read(ref running) < 2; i++) await Task.Delay(10);
        Assert.That(Volatile.Read(ref running), Is.EqualTo(2));

        Assert.That(await lookups.LookupAsync("76561198000000003"), Is.Null, "both lookups busy: no answer, the last known counts");
        release.SetResult();
        var answers = await Task.WhenAll(taro, taroAgain, hanako);
        Assert.That(answers.Select(a => a?.Money), Is.EqualTo(new long?[] { Taro.Length, Taro.Length, Hanako.Length }));
        Assert.That(calls, Is.EquivalentTo(new Dictionary<string, int> { [Taro] = 1, [Hanako] = 1 }), "the second join of Taro waited for the same answer");
        Assert.That(mostAtOnce, Is.EqualTo(2));
        Assert.That(lookups.InFlight, Is.EqualTo(0));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    [Test]
    public void Report_TheRankingServerTookTheMoneyOnlyWhenItsAnswerCountsThem()
    {
        Assert.That(RankingProtocol.ReportTookMoney("{\"ok\":true,\"drivers\":1,\"laps\":0,\"skipped\":0,\"money\":2}"), Is.True);
        Assert.That(RankingProtocol.ReportTookMoney("{\"ok\":true,\"drivers\":1,\"laps\":0,\"skipped\":0,\"money\":0}"), Is.True, "all of them known already");
        Assert.That(RankingProtocol.ReportTookMoney("{\"ok\":true,\"drivers\":1,\"laps\":0,\"skipped\":0}"), Is.False, "a ranking server without money entries");
        Assert.That(RankingProtocol.ReportTookMoney("{\"money\":\"2\"}"), Is.False);
        Assert.That(RankingProtocol.ReportTookMoney(""), Is.False);
        Assert.That(RankingProtocol.ReportTookMoney("<html>"), Is.False);
    }

    [Test]
    public void Report_MoneyEntriesStayPendingWhenTheRankingServerDidNotTakeThem()
    {
        var extra = new ACExtraConfiguration { UseSteamAuth = true, Driving = new DrivingParams { Enabled = true, Hud = false, Ranking = OfficialRanking(), Registered = true } };
        var configuration = Configuration(extra);
        var driving = new DrivingService(configuration, null!, null!, [], new DrivingHud(configuration, null!, null!, null!));
        const ulong guid = 76561198000000001;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        driving.ApplyEntitlements(guid, "Taro", new Entitlement { Tiers = ["C"], Money = 100_000 }, now);
        driving.TicketOffline(guid, 200);

        var first = driving.TakeRankingChanges(extra.Driving.Ranking.Salt)!.Value;
        Assert.That((first.Drivers.Length, first.Money.Length), Is.EqualTo((1, 1)));
        string tx = first.Money.Single();
        driving.AcknowledgeRankingChanges(first.Drivers, first.Laps, first.Money, moneyTaken: false);

        var again = driving.TakeRankingChanges(extra.Driving.Ranking.Salt)!.Value;
        Assert.That(again.Drivers, Is.Empty, "the driver was taken");
        Assert.That(again.Money, Is.EqualTo(new[] { tx }), "the money entry goes again, the same");
        Assert.That(again.Report.Money!.Single().Delta, Is.LessThan(0));
        driving.AcknowledgeRankingChanges(again.Drivers, again.Laps, again.Money);
        Assert.That(driving.TakeRankingChanges(extra.Driving.Ranking.Salt), Is.Null);
    }

    [Test]
    public void ServerIdChange_DropsTheMoneyEntriesNotAcknowledged()
    {
        string dir = Path.Join(Path.GetTempPath(), "acg-online-" + Guid.NewGuid().ToString("N"));
        string path = Path.Join(dir, "driving.json");
        try
        {
            var data = new DrivingData { RankingServerId = "shutoko-1" };
            var ledger = new MoneyLedger(data.PendingMoney);
            ledger.Add(Taro, -15000, MoneyReasons.Ticket);
            ledger.Add(Hanako, 300, MoneyReasons.Distance);
            DrivingStore.Save(path, data);

            var same = DrivingStore.Load(path);
            Assert.That(DrivingStore.ForRankingServer(same, "shutoko-1", out var none), Is.False);
            Assert.That((none.Count, same.PendingMoney.Count), Is.EqualTo((0, 2)), "the same ServerId: sent again, the same tx");

            var moved = DrivingStore.Load(path);
            Assert.That(DrivingStore.ForRankingServer(moved, "shutoko-2", out var dropped), Is.True);
            Assert.That((dropped.Count, dropped.Sum(m => m.Delta)), Is.EqualTo((2, -14700L)), "another ServerId would apply them again");
            Assert.That(moved.PendingMoney, Is.Empty);
            Assert.That(moved.RankingServerId, Is.EqualTo("shutoko-2"));
            Assert.That(new MoneyLedger(moved.PendingMoney).Pending(Taro), Is.EqualTo(0));
            DrivingStore.Save(path, moved);
            Assert.That(DrivingStore.Load(path).PendingMoney, Is.Empty);

            Assert.That(DrivingStore.ForRankingServer(new DrivingData(), "shutoko-1", out var first), Is.True, "the first official start");
            Assert.That(first, Is.Empty);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public void Messages_DrivingCommandsSayTheyAreForOfficialServers()
    {
        Assert.That(new DrivingMessages("ja").OfficialOnly(), Is.EqualTo("ドライバーポイント・クラス・警察は公式サーバーだけの機能です"));
        Assert.That(new DrivingMessages("en").OfficialOnly(), Is.EqualTo("Driver points, classes and the police are on official ACGarage servers only"));
    }

    [Test]
    public void Commands_AnswerOnlyWhereTheOperatorTurnedDrivingOn()
    {
        Assert.That(Driving(new DrivingParams()).NotOfficialReply(), Is.Null, "never turned on: silent, as before ACGarage Online");
        Assert.That(Driving(new DrivingParams { Ranking = OfficialRanking() }).NotOfficialReply(), Is.Null);
        Assert.That(Driving(new DrivingParams { Enabled = true, Ranking = { Url = "https://acg.example.com" } }).NotOfficialReply(),
            Is.EqualTo("ドライバーポイント・クラス・警察は公式サーバーだけの機能です"));
        Assert.That(Driving(new DrivingParams { Enabled = true, Ranking = OfficialRanking() }).NotOfficialReply(),
            Is.EqualTo("ドライバーポイント・クラス・警察は公式サーバーだけの機能です"), "not confirmed by the ranking server");
        Assert.That(Driving(OfficialDriving()).NotOfficialReply(), Is.Null, "driving runs: the commands answer");
    }

    private const ulong TaroGuid = 76561198000000001;

    private static DrivingService Driving(DrivingParams p)
    {
        p.Hud = false;
        var configuration = Configuration(new ACExtraConfiguration { UseSteamAuth = true, Driving = p });
        return new DrivingService(configuration, null!, null!, [], new DrivingHud(configuration, null!, null!, null!));
    }

    /// <summary>A free slot of this class (only what DrivingService reads of it)</summary>
    private static EntryCar Slot(string tier)
    {
        var car = (EntryCar)RuntimeHelpers.GetUninitializedObject(typeof(EntryCar));
        car.Tier = tier;
        return car;
    }

    [Test]
    public async Task Join_AClassBoughtInTheAppWithinTheMinuteCounts_TheWalletIsAskedAgainBeforeRefusing()
    {
        var p = OfficialDriving();
        var driving = Driving(p);
        int calls = 0;
        // The central wallet's answer now, counting the calls
        OnlineWallet Wallet(Func<Entitlement?> now) => new(driving, Configuration(new ACExtraConfiguration { Driving = p }), _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(now());
        });

        var answer = new Entitlement { Tiers = ["C", "B"], Money = 1_300_000 };
        var wallet = Wallet(() => answer);
        var bCar = Slot("B");
        var sCar = Slot("S");

        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, TaroGuid, "Taro", [bCar]), Is.Null);
        Assert.That(calls, Is.EqualTo(1));

        // S bought in the app a few seconds later; back within the minute
        answer = new Entitlement { Tiers = ["C", "B", "S"], Money = 300_000 };
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, TaroGuid, "Taro", [bCar]), Is.Null);
        Assert.That(calls, Is.EqualTo(1), "a class the answer of the last minute allows: not asked again");
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, TaroGuid, "Taro", [sCar]), Is.Null, "the S car is taken at once");
        Assert.That(calls, Is.EqualTo(2), "asked again before refusing the class");
        Assert.That(driving.IsSlotOpenFor(sCar, TaroGuid), Is.True, "the slot too (EntryCarManager picks it next)");
        Assert.That(driving.HasFreshEntitlements(TaroGuid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Is.True, "the new answer is kept");

        // Still not bought: refused on the new answer, with its money
        Entitlement? hanakoAnswer = new Entitlement { Tiers = ["C"], Money = 10_000 };
        const ulong hanako = 76561198000000002;
        wallet = Wallet(() => hanakoAnswer);
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, hanako, "Hanako", [Slot("B")]), Is.Not.Null);
        Assert.That(calls, Is.EqualTo(3), "just asked: not again");
        hanakoAnswer = new Entitlement { Tiers = ["C"], Money = 40_000 };
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, hanako, "Hanako", [Slot("B")]),
            Is.EqualTo(driving.Messages.TierLocked("B", 50_000, 40_000, inApp: true)), "no stale money in the refusal");
        Assert.That(calls, Is.EqualTo(4));

        // The ranking server can't be reached: the last answer known counts
        hanakoAnswer = null;
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, hanako, "Hanako", [Slot("B")]),
            Is.EqualTo(driving.Messages.TierLocked("B", 50_000, 40_000, inApp: true)));
        Assert.That(calls, Is.EqualTo(5));
        Assert.That(await DrivingSlotFilter.JoinRefusalAsync(driving, wallet, hanako, "Hanako", [Slot("C")]), Is.Null);
    }

    [Test]
    public void Join_MoneyLeavesOutTheEntriesTheWalletMayHaveApplied()
    {
        var driving = Driving(OfficialDriving());
        string salt = driving.Params.Ranking.Salt;
        string S(long money) => driving.Messages.TierLocked("S", 1_000_000, money, inApp: true);
        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 10_000;
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 100_000 }, before);
        driving.TicketOffline(TaroGuid, 200);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(75_000)), "a fine of 25,000");

        // Never sent: no answer has it, it is added
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 100_000 }, before + 1);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(75_000)));
        Assert.That(driving.HasFreshEntitlements(TaroGuid, before + 2), Is.True);

        // Sent after the answer known: it can't have it either
        var report = driving.TakeRankingChanges(salt)!.Value;
        driving.ApplyEntitlements(TaroGuid, "Taro", null, before + 3);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(75_000)));
        Assert.That(driving.HasFreshEntitlements(TaroGuid, before + 4), Is.True);

        // An answer from after it went out, the ranking server applied it and its reply is not here yet: not counted twice, asked again at the next join
        long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1;
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 75_000 }, after);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(75_000)), "not 50,000");
        Assert.That(driving.HasFreshEntitlements(TaroGuid, after + 1), Is.False);

        // Back in the queue after a lost reply: the same
        driving.RestoreRankingChanges(report.Drivers, report.Laps, report.Money);
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 75_000 }, after + 2);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(75_000)));
        Assert.That(driving.HasFreshEntitlements(TaroGuid, after + 3), Is.False);

        // An answer from after it went out but before the ranking server applied it misses it until the next answer
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 100_000 }, after + 4);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(100_000)));
        Assert.That(driving.HasFreshEntitlements(TaroGuid, after + 5), Is.False);

        // Acknowledged: a new answer is sure again, entries made since are added
        var again = driving.TakeRankingChanges(salt)!.Value;
        Assert.That(again.Money, Is.EqualTo(report.Money));
        driving.AcknowledgeRankingChanges(again.Drivers, again.Laps, again.Money);
        driving.TicketOffline(TaroGuid, 180);
        driving.ApplyEntitlements(TaroGuid, "Taro", new Entitlement { Tiers = ["C"], Money = 75_000 }, after + 6);
        Assert.That(driving.RefusalReason(Slot("S"), TaroGuid), Is.EqualTo(S(60_000)));
        Assert.That(driving.HasFreshEntitlements(TaroGuid, after + 7), Is.True);
    }

    [Test]
    public void Heartbeat_MaxClientsKeepsToTheAiMaxPlayerCount()
    {
        var withAi = new ACExtraConfiguration { EnableAi = true, AiParams = { MaxPlayerCount = 8 } };
        Assert.That(OnlineLobby.PlayerSlots(withAi, 20), Is.EqualTo(8), "AiSlotFilter takes no more players");
        Assert.That(OnlineLobby.PlayerSlots(withAi, 5), Is.EqualTo(5));
        Assert.That(OnlineLobby.PlayerSlots(new ACExtraConfiguration { EnableAi = true }, 20), Is.EqualTo(20), "MaxPlayerCount 0: no limit");
        Assert.That(OnlineLobby.PlayerSlots(new ACExtraConfiguration { EnableAi = false, AiParams = { MaxPlayerCount = 8 } }, 20), Is.EqualTo(20), "no AI: no AiSlotFilter");

        var heartbeat = OnlineLobby.Heartbeat(new ServerConfiguration { Track = "shutoko_revival_project_beta" }, new OnlineParams(), clients: 9,
            OnlineLobby.PlayerSlots(withAi, 20), [], "v");
        Assert.That((heartbeat.Clients, heartbeat.MaxClients), Is.EqualTo((8, 8)));
    }

    private static List<string> Errors(ACExtraConfiguration extra) =>
        new ACServerConfigurationValidator().Validate(Configuration(extra)).Errors.Select(e => e.PropertyName).ToList();

    [Test]
    public void Validator_EmptyDrivingSectionsAreErrorsNotACrash()
    {
        var yaml = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();
        var driving = yaml.Deserialize<DrivingParams>("Enabled: true\nRanking:\n");
        Assert.That(driving.Ranking, Is.Null, "an empty section in YAML is null");
        Assert.That(driving.IsActive, Is.False);

        Assert.That(Errors(new ACExtraConfiguration { Driving = driving }), Does.Contain("Extra.Driving.Ranking"));
        var errors = Errors(new ACExtraConfiguration { Driving = new DrivingParams { Enabled = true, Police = null!, Tiers = null!, Online = null!, Ranking = null! } });
        Assert.That(errors, Is.SupersetOf(new[] { "Extra.Driving.Police", "Extra.Driving.Tiers", "Extra.Driving.Online", "Extra.Driving.Ranking" }));
    }

    [Test]
    public void Validator_TheServerIdKeyAndSaltAreCheckedForTheACGarageRankingServer()
    {
        bool Incomplete(RankingParams r) => Errors(new ACExtraConfiguration { Driving = new DrivingParams { Ranking = r } }).Any(e => e.EndsWith("Ranking.Key") || e.EndsWith("Ranking.Salt"));
        Assert.That(Incomplete(new RankingParams { Url = RankingParams.OfficialRankingUrl, ServerId = "shutoko-1" }), Is.True, "an official server needs all three");
        Assert.That(Incomplete(OfficialRanking()), Is.False);
        Assert.That(Incomplete(new RankingParams { Url = "https://acg.example.com", ServerId = "shutoko-1" }), Is.False, "not used with another Url");
    }

    [Test]
    public void Validator_TheRankingUrlIsAnHttpAddress()
    {
        bool Refused(string url) => Errors(new ACExtraConfiguration { Driving = new DrivingParams { Ranking = { Url = url } } }).Any(e => e.EndsWith("Ranking.Url"));
        Assert.That(Refused("acg.example.com"), Is.True, "no scheme: HttpClient throws at every heartbeat and report");
        Assert.That(Refused("ftp://acg.example.com"), Is.True);
        Assert.That(Refused("/v1"), Is.True);
        Assert.That(Refused("https://acg.example.com"), Is.False);
        Assert.That(Refused("http://localhost:8787/"), Is.False);
        Assert.That(Refused(""), Is.False, "off");
    }

    [Test]
    public void DistinctProblems_EachOnceInTheLog()
    {
        var problems = new DistinctProblems();
        Assert.That(problems.IsNew(new InvalidOperationException("no base address")), Is.True);
        Assert.That(problems.IsNew(new InvalidOperationException("no base address")), Is.False, "the next round");
        Assert.That(problems.IsNew(new InvalidOperationException("another")), Is.True);
        Assert.That(problems.IsNew(new UriFormatException("no base address")), Is.True);
        for (int i = 0; i < 100; i++) problems.IsNew(new InvalidOperationException($"at {i}"));
        Assert.That(problems.IsNew(new InvalidOperationException("at 1000")), Is.False, "not without bound");
    }

    [Test]
    public void ServerCheck_SignsGetV1ServerLikeTheEntitlements()
    {
        var uri = RankingProtocol.ServerUri(RankingParams.OfficialRankingUrl + "/");
        Assert.That(uri.ToString(), Is.EqualTo("https://ac-garage-ranking.studioaroma-game.workers.dev/v1/server"));
        Assert.That(RankingProtocol.SignedGet(uri), Is.EqualTo("GET /v1/server"));
        // Python hmac, as the ranking server checks it
        Assert.That(RankingProtocol.Sign("server-key-0123456789abcdef", "shutoko-1", 1_800_000_000_000, RankingProtocol.SignedGet(uri)),
            Is.EqualTo("cb4de7fe81ccf2c4dcdb1e249a88f7512e057e07f7bf4585115e78c2d6df7e00"));
        Assert.That(RankingProtocol.SignedGet(RankingProtocol.ServerUri("https://example.com/acg")), Is.EqualTo("GET /acg/v1/server"), "everything after the origin");

        Assert.That(RankingProtocol.ServerIdOf("{\"id\":\"shutoko-1\",\"name\":\"ACG Shutoko\"}"), Is.EqualTo("shutoko-1"));
        Assert.That(RankingProtocol.ServerIdOf("{\"id\":1}"), Is.Null);
        Assert.That(RankingProtocol.ServerIdOf("[\"shutoko-1\"]"), Is.Null);
        Assert.That(RankingProtocol.ServerIdOf("<html>"), Is.Null);
        Assert.That(RankingProtocol.ErrorOf("{\"error\":\"unknown-server\"}"), Is.EqualTo("unknown-server"));
        Assert.That(RankingProtocol.ErrorOf(""), Is.EqualTo(""));
    }

    [Test]
    public void OfficialCheck_OnlyTheRankingServersAnswerDecides()
    {
        (int? Status, string Body, OfficialAnswer Answer)[] answers =
        [
            (200, "{\"id\":\"shutoko-1\",\"name\":\"ACG Shutoko\"}", OfficialAnswer.Registered),
            (200, "{\"id\":\"shutoko-2\",\"name\":\"ACG Shutoko 2\"}", OfficialAnswer.Unknown),
            (200, "<html>", OfficialAnswer.Unknown),
            (401, "{\"error\":\"stale\"}", OfficialAnswer.Refused),
            (401, "{\"error\":\"bad-signature\"}", OfficialAnswer.Refused),
            (403, "{\"error\":\"unknown-server\"}", OfficialAnswer.Refused),
            (404, "{\"error\":\"not-found\"}", OfficialAnswer.Unknown),
            (429, "{\"error\":\"busy\"}", OfficialAnswer.Unknown),
            (500, "{\"error\":\"server\"}", OfficialAnswer.Unknown),
            (503, "", OfficialAnswer.Unknown),
            (null, "", OfficialAnswer.Unknown)
        ];
        foreach (var a in answers)
            Assert.That(OfficialCheck.Classify(a.Status, a.Body, "shutoko-1"), Is.EqualTo(a.Answer), a.Status == null ? "timeout" : $"{a.Status} {a.Body}");
        Assert.That(OfficialCheck.Classify(200, "{\"id\":\"\"}", ""), Is.EqualTo(OfficialAnswer.Unknown));

        Assert.That(Enumerable.Range(1, 7).Select(n => OfficialCheck.Backoff(n).TotalSeconds), Is.EqualTo(new double[] { 2, 4, 8, 16, 30, 30, 30 }));
        Assert.That(OfficialCheck.MaxWait, Is.EqualTo(TimeSpan.FromMinutes(2)));
    }

    /// <summary>The ranking server for OfficialCheck: <paramref name="answer"/> gives each answer</summary>
    private sealed class FakeRankingServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
    }

    private static Task<HttpResponseMessage> Answer(int status, string body) =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });

    /// <summary>OfficialCheck against a ranking server of the test's own: its answers in turn (the last one again), the requests it got</summary>
    private sealed class CheckRun : IDisposable
    {
        private readonly HttpClient _http;
        private int _next;

        public CheckRun(params Func<CancellationToken, Task<HttpResponseMessage>>[] answers)
        {
            _http = new HttpClient(new FakeRankingServer((request, token) =>
            {
                string Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : "";
                lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString(), Header(RankingProtocol.ServerHeader), Header(RankingProtocol.TimeHeader), Header(RankingProtocol.SignatureHeader)));
                return answers[Math.Min(Interlocked.Increment(ref _next) - 1, answers.Length - 1)](token);
            })) { Timeout = TimeSpan.FromMilliseconds(300) };
        }

        public List<(HttpMethod Method, string Url, string Server, string Time, string Signature)> Requests { get; } = new();

        public Task<OfficialOutcome?> RunAsync(DrivingParams p, TimeSpan maxWait, TimeSpan backoff, CancellationToken token = default) =>
            OfficialCheck.RunAsync(p, _http, maxWait, _ => backoff, token);

        public void Dispose() => _http.Dispose();
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Replies(int status, string body) => _ => Answer(status, body);
    private static readonly Func<CancellationToken, Task<HttpResponseMessage>> Registered = Replies(200, "{\"id\":\"shutoko-1\",\"name\":\"ACG Shutoko\"}");
    private static readonly Func<CancellationToken, Task<HttpResponseMessage>> NoAnswer = async token =>
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException("never");
    };

    [Test]
    public async Task OfficialCheck_AtTheStart_TheRankingServersLiveAnswer()
    {
        var wait = TimeSpan.FromSeconds(20);
        var quick = TimeSpan.FromMilliseconds(5);

        // 200 with its ServerId: on, at the first try
        var p = new DrivingParams { Enabled = true, Ranking = OfficialRanking() };
        using (var run = new CheckRun(Registered))
        {
            Assert.That(await run.RunAsync(p, wait, quick), Is.EqualTo(OfficialOutcome.Confirmed));
            Assert.That((p.Registered, p.IsActive), Is.EqualTo((true, true)));
            var sent = run.Requests.Single();
            Assert.That((sent.Method, sent.Url, sent.Server), Is.EqualTo((HttpMethod.Get, "https://ac-garage-ranking.studioaroma-game.workers.dev/v1/server", "shutoko-1")));
            Assert.That(sent.Signature, Is.EqualTo(Hmac("server-key-0123456789abcdef", $"shutoko-1\n{sent.Time}\nGET /v1/server")));
        }

        // Not registered, the wrong Key or clock: off at once, not asked again
        foreach (var (status, error) in new[] { (403, "unknown-server"), (401, "bad-signature"), (401, "stale") })
        {
            using var run = new CheckRun(Replies(status, $"{{\"error\":\"{error}\"}}"), Registered);
            Assert.That(await run.RunAsync(p, wait, quick), Is.EqualTo(OfficialOutcome.NotRegistered), error);
            Assert.That((p.Registered, p.IsActive, run.Requests.Count), Is.EqualTo((false, false, 1)), error);
        }

        // No answer, the network, an older ranking server without the route, busy, its errors: asked again, then on
        using (var run = new CheckRun(NoAnswer, _ => throw new HttpRequestException("Connection refused"), Replies(404, "{\"error\":\"not-found\"}"),
                   Replies(429, "{\"error\":\"busy\"}"), Replies(500, "{\"error\":\"server\"}"), Replies(200, "{\"id\":\"shutoko-2\"}"), Registered))
        {
            Assert.That(await run.RunAsync(p, wait, quick), Is.EqualTo(OfficialOutcome.Confirmed), "200 after the retries");
            Assert.That((p.Registered, run.Requests.Count), Is.EqualTo((true, 7)));
            Assert.That(run.Requests.Select(r => r.Url).Distinct(), Is.EqualTo(new[] { "https://ac-garage-ranking.studioaroma-game.workers.dev/v1/server" }));
        }

        // ... and a refusal after a retry is final
        using (var run = new CheckRun(Replies(503, ""), Replies(403, "{\"error\":\"unknown-server\"}"), Registered))
        {
            Assert.That(await run.RunAsync(p, wait, quick), Is.EqualTo(OfficialOutcome.NotRegistered));
            Assert.That(run.Requests.Count, Is.EqualTo(2));
        }

        // Never an answer: off once the wait is over, not much later
        using (var run = new CheckRun(Replies(503, "")))
        {
            p.Registered = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.That(await run.RunAsync(p, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(50)), Is.EqualTo(OfficialOutcome.Unreachable));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
            Assert.That((p.Registered, p.IsActive), Is.EqualTo((false, false)));
            Assert.That(run.Requests.Count, Is.GreaterThan(2), "asked again meanwhile");
        }

        using (var run = new CheckRun(NoAnswer))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.That(await run.RunAsync(p, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30)), Is.EqualTo(OfficialOutcome.Unreachable), "the wait ends a long backoff");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
        }
    }

    [Test]
    public async Task OfficialCheck_CtrlCWhileItWaits_StopsAtOnce()
    {
        var p = new DrivingParams { Enabled = true, Ranking = OfficialRanking() };
        foreach (var answer in new[] { Replies(503, ""), NoAnswer })
        {
            using var run = new CheckRun(answer);
            using var ctrlC = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.That(async () => await run.RunAsync(p, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30), ctrlC.Token), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)), "not the 2 minutes");
            Assert.That(p.Registered, Is.False);
        }
    }

    [Test]
    public async Task OfficialCheck_AnotherRankingServer_ACommunityServer_NotAsked()
    {
        string dir = Path.Join(Path.GetTempPath(), "acg-official-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var run = new CheckRun(Registered);
            var own = new DrivingParams { Enabled = true, Ranking = OwnRanking(), DataFolder = dir, Registered = true };
            Assert.That(await run.RunAsync(own, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(5)), Is.Null);
            Assert.That((own.Registered, own.IsActive, run.Requests.Count), Is.EqualTo((false, false, 0)), "anyone can answer 200 at their own Url");

            var off = new DrivingParams { Enabled = false, Ranking = OfficialRanking(), DataFolder = dir, Registered = true };
            Assert.That(await run.RunAsync(off, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(5)), Is.Null);
            Assert.That((off.Registered, run.Requests.Count), Is.EqualTo((false, 0)));

            // The confirmation an earlier build kept: gone, it counts for nothing
            Directory.CreateDirectory(dir);
            string old = Path.Join(dir, "official.json");
            File.WriteAllText(old, "{\"serverId\":\"shutoko-1\",\"confirmedAt\":1800000000000}");
            using var unreachable = new CheckRun(Replies(503, ""));
            var p = new DrivingParams { Enabled = true, Ranking = OfficialRanking(), DataFolder = dir };
            Assert.That(await unreachable.RunAsync(p, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20)), Is.EqualTo(OfficialOutcome.Unreachable));
            Assert.That((p.Registered, File.Exists(old)), Is.EqualTo((false, false)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public void OfficialRefusals_LoggedOnce_WhatRunsStaysOn()
    {
        var p = OfficialDriving();
        var refusals = new OfficialRefusals(p);
        Assert.That(refusals.Refused(403, "unknown-server"), Is.True);
        Assert.That(refusals.Refused(401, "bad-signature"), Is.False, "once");
        Assert.That(p.IsActive, Is.True, "until the next start");
        Assert.That(new OfficialRefusals(new DrivingParams { Enabled = true, Ranking = OfficialRanking() }).Refused(403, "unknown-server"), Is.False, "not running as official");
    }
}
