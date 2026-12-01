using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;

namespace AssettoServer.Tests;

/// <summary>ACGarage Online on the game server: money entries, entitlements at join, the server browser heartbeat, /acg/cars</summary>
public class OnlineTests
{
    private const string Taro = "76561198000000001";
    private const string Hanako = "76561198000000002";
    // The ranking server's TX_ID
    private static readonly Regex TxId = new("^[A-Za-z0-9_.:-]{1,64}$");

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
        Assert.That(done.Select(d => (d.Entry.Reason, d.TakenAt)), Is.EqualTo(new[] { ("ticket", 1000L), ("escape", 1000L) }));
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
    public void Entitlements_MoneyIsTheWalletsPlusThePendingEntries()
    {
        var tiers = new DrivingParams().Tiers;
        var ledger = new MoneyLedger(new List<MoneyEntry>());
        ledger.Add(Taro, 300, MoneyReasons.Distance);
        ledger.Take(500, 1000);
        ledger.Add(Taro, -15000, MoneyReasons.Ticket);
        ledger.Add(Hanako, 999, MoneyReasons.Distance);

        var r = new DriverRecord { Money = 1_000_000, Tiers = ["S"] };
        OnlineWallet.Apply(r, new Entitlement { Tiers = ["C", "B"], Money = 50_000 }, ledger.Pending(Taro));
        Assert.That(r.Money, Is.EqualTo(50_000 + 300 - 15_000), "the local money and classes are only a cache");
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

        // An answer from after the entry was taken has it already
        ledger.Add(Taro, 300, MoneyReasons.Distance);
        ledger.Take(500, 250);
        cache.Set(Taro, new Entitlement { Money = 1500 }, 300);
        cache.Acknowledged(ledger.Acknowledge(ledger.Entries.Select(m => m.Tx).ToArray()));
        Assert.That(cache.Get(Taro)!.Money, Is.EqualTo(1500));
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
        var official = new RankingParams { Url = "https://acg.example.com", ServerId = "shutoko-1", Key = "server-key-0123456789abcdef", Salt = "official-salt-0123456789" };
        Assert.That(official.IsOfficial, Is.True);
        Assert.That(new RankingParams { ServerId = "s", Key = official.Key, Salt = official.Salt }.IsOfficial, Is.False, "no Url");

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
            Is.EqualTo("B クラスは未購入です（50,000 円、所持金 1,200 円）。クラスは AC Garage アプリで購入してください"));
        Assert.That(new DrivingMessages("en").TierLocked("B", 50000, 1200), Does.EndWith("type /buy B in the chat"));
    }
}
