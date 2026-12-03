using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets;

namespace AssettoServer.Tests;

public class DrivingHudTests
{
    private static readonly DrivingParams P = new();
    private static readonly PoliceParams Police = new();
    private const long Now = 1_800_000_000_000;

    private static string Structure(Type type)
    {
        var info = OnlineEventGenerator.ParseClientMessage(type);
        return OnlineEventGenerator.GenerateStructure(info.Key, info.Fields);
    }

    // The layouts CSP builds from the declarations in acg_driving.lua (computed with the SDK's ac_struct_item.lua in LuaJIT)
    [TestCase(typeof(HudHelloPacket), "uint8_t state;uint8_t version;//ACG_DrivingHello")]
    [TestCase(typeof(HudStatusPacket), "int64_t money;float bonusKm;float cleanKm;float km;int points;uint16_t suspended;uint8_t flags;uint8_t license;uint8_t ticketsLimit;uint8_t ticketsToday;char tier[8];//ACG_DrivingStatus")]
    [TestCase(typeof(HudToastPacket), "int money;int points;int value;uint16_t rank;uint16_t speed;uint8_t flags;uint8_t kind;uint8_t license;uint8_t licenseBefore;uint8_t other;//ACG_DrivingToast")]
    [TestCase(typeof(HudStopPacket), "int fine;uint16_t cap;uint16_t distance;uint16_t speed;uint16_t ticketPoints;uint16_t timeLeft;uint16_t timeTotal;uint8_t flags;uint8_t hold;uint8_t holdTotal;uint8_t license;uint8_t licenseAfter;uint8_t phase;//ACG_PoliceStop")]
    [TestCase(typeof(HudRadioPacket), "uint16_t duty;uint16_t kph0;uint16_t kph1;uint16_t kph2;uint16_t kph3;uint16_t requestMeters;uint8_t id0;uint8_t id1;uint8_t id2;uint8_t id3;uint8_t next;uint8_t stopId;uint8_t stopPhase;//ACG_PoliceRadio")]
    // acg_closures.lua (lane closures, the cones)
    [TestCase(typeof(ClosureHelloPacket), "uint8_t version;//ACG_ClosuresHello")]
    [TestCase(typeof(ClosureConesPacket), "vec3 arrow;vec3 cones[12];uint16_t age;uint8_t count;uint8_t id;//ACG_Closure")]
    public void Packets_HaveTheLayoutsOfTheScript(Type type, string expected)
    {
        Assert.That(Structure(type), Is.EqualTo(expected));
    }

    private static readonly Dictionary<string, (string Type, int Size)> LuaTypes = new()
    {
        ["byte"] = ("uint8_t", 1),
        ["uint16"] = ("uint16_t", 2),
        ["int32"] = ("int", 4),
        ["float"] = ("float", 4),
        ["int64"] = ("int64_t", 8)
    };

    /// <summary>A declaration as CSP lays it out: strings (ac.StructItem.string(capacity)) are char arrays and go last</summary>
    private static (string Field, int Size) LuaField(string name, string type, string argument) => type == "string"
        ? ($"char {name}[{int.Parse(argument)}];", -int.Parse(argument))
        : ($"{LuaTypes[type].Type} {name};", LuaTypes[type].Size);

    /// <summary>The script's declarations, laid out like CSP does (size, then name): the same as the C# packets</summary>
    [Test]
    public void Script_DeclaresTheSameFieldsAsThePackets()
    {
        using var stream = typeof(DrivingHud).Assembly.GetManifestResourceStream("AssettoServer.Server.Driving.acg_driving.lua")!;
        string lua = new StreamReader(stream).ReadToEnd();
        var events = Regex.Matches(lua, @"ac\.OnlineEvent\(\{\s*ac\.StructItem\.key\('(?<key>[^']+)'\),(?<body>.*?)\}, function", RegexOptions.Singleline);
        var structures = new Dictionary<string, string>();
        foreach (Match e in events)
        {
            var fields = Regex.Matches(e.Groups["body"].Value, @"(?<name>\w+) = ac\.StructItem\.(?<type>\w+)\((?<arg>\d*)\)")
                .Select(f => (Name: f.Groups["name"].Value, Declared: LuaField(f.Groups["name"].Value, f.Groups["type"].Value, f.Groups["arg"].Value)))
                .OrderByDescending(f => f.Declared.Size).ThenBy(f => f.Name, StringComparer.Ordinal);
            structures[e.Groups["key"].Value] = string.Concat(fields.Select(f => f.Declared.Field)) + "//" + e.Groups["key"].Value;
        }

        Assert.That(structures, Has.Count.EqualTo(5));
        foreach (var type in new[] { typeof(HudHelloPacket), typeof(HudStatusPacket), typeof(HudToastPacket), typeof(HudStopPacket), typeof(HudRadioPacket) })
        {
            string key = type.GetCustomAttribute<OnlineEventAttribute>()!.Key!;
            Assert.That(structures[key], Is.EqualTo(Structure(type)), key);
        }
    }

    /// <summary>The cones script (acg_closures.lua, with vec3 and an array of vec3) declares the same fields as its packets</summary>
    [Test]
    public void ConesScript_DeclaresTheSameFieldsAsThePackets()
    {
        using var stream = typeof(ClosureHud).Assembly.GetManifestResourceStream("AssettoServer.Server.Driving.acg_closures.lua")!;
        string lua = new StreamReader(stream).ReadToEnd();
        var types = new Dictionary<string, (string Type, int Size)> { ["byte"] = ("uint8_t", 1), ["uint16"] = ("uint16_t", 2), ["vec3"] = ("vec3", 12) };
        var events = Regex.Matches(lua, @"ac\.OnlineEvent\(\{\s*ac\.StructItem\.key\('(?<key>[^']+)'\),(?<body>.*?)\}, function", RegexOptions.Singleline);
        var structures = new Dictionary<string, string>();
        foreach (Match e in events)
        {
            // name = ac.StructItem.type() or name = ac.StructItem.array(ac.StructItem.type(), count): ordered by the element size, then the name
            var fields = Regex.Matches(e.Groups["body"].Value, @"(?<name>\w+) = ac\.StructItem\.(?:array\(ac\.StructItem\.(?<type>\w+)\(\), (?<count>\d+)\)|(?<type>\w+)\(\))")
                .Select(f => (Name: f.Groups["name"].Value, Type: types[f.Groups["type"].Value], Count: f.Groups["count"].Value))
                .OrderByDescending(f => f.Type.Size).ThenBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"{f.Type.Type} {f.Name}{(f.Count != "" ? $"[{f.Count}]" : "")};");
            structures[e.Groups["key"].Value] = string.Concat(fields) + "//" + e.Groups["key"].Value;
        }

        Assert.That(structures, Has.Count.EqualTo(2));
        foreach (var type in new[] { typeof(ClosureHelloPacket), typeof(ClosureConesPacket) })
        {
            string key = type.GetCustomAttribute<OnlineEventAttribute>()!.Key!;
            Assert.That(structures[key], Is.EqualTo(Structure(type)), key);
        }
        Assert.That(lua, Does.Contain($"local MAX_CONES = {ClosureConesPacket.MaxCones}"));
        Assert.That(lua, Does.Contain($"local CONES_SECONDS = {ClosureService.ConesMilliseconds / 1000}"));
    }

    [Test]
    public void ConesPacket_FitsInAnOnlineEvent()
    {
        var buffer = new byte[512];
        int length = new PacketWriter(buffer).WritePacket(new ClosureConesPacket { Count = 12, Id = 3, Age = 30 });
        // CSP: 175 bytes at most for an online event of the original server; 9 bytes of header
        Assert.That(length, Is.LessThanOrEqualTo(175));
        Assert.That(length, Is.EqualTo(9 + 12 + 12 * 12 + 2 + 1 + 1));
    }

    [Test]
    public void StatusPacket_IsWrittenAsALuaMessage()
    {
        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(new HudStatusPacket { Money = -5, Points = 1284, License = 2, TicketsLimit = 20, Tier = "B" });
        // Extended protocol, client message, session 255, Lua message, packet type, 30 bytes of numbers, then the class: the
        // last field is not padded (CSP fills the rest of the struct with zeros, as for ApiKeyPacket)
        Assert.That(length, Is.EqualTo(1 + 1 + 1 + 2 + 4 + 30 + 1));
        Assert.That(BitConverter.ToUInt32(buffer, 5), Is.EqualTo(HudStatusPacket.PacketType));
        Assert.That(BitConverter.ToInt64(buffer, 9), Is.EqualTo(-5), "money first");
        Assert.That(BitConverter.ToInt32(buffer, 9 + 8 + 12), Is.EqualTo(1284), "points after money and the three floats");
        Assert.That(buffer[9 + 30 - 3], Is.EqualTo(2), "license");
        Assert.That(buffer[9 + 30 - 2], Is.EqualTo(20), "ticketsLimit");
        Assert.That(buffer[9 + 30], Is.EqualTo((byte)'B'), "the class last");
    }

    [Test]
    public void Encode_ClampsIntoTheFields()
    {
        Assert.That(HudEncode.U16(70_000), Is.EqualTo(ushort.MaxValue));
        Assert.That(HudEncode.U16(-3), Is.EqualTo(0));
        Assert.That(HudEncode.U16(double.NaN), Is.EqualTo(0));
        Assert.That(HudEncode.U16(202.6), Is.EqualTo(203));
        Assert.That(HudEncode.U8(300), Is.EqualTo(255));
        Assert.That(HudEncode.I32(long.MaxValue), Is.EqualTo(int.MaxValue));
        Assert.That(HudEncode.I32(-5_000_000_000), Is.EqualTo(int.MinValue));
        Assert.That(HudEncode.Tenths(45_000), Is.EqualTo(450));
        Assert.That(HudEncode.Tenths(-100), Is.EqualTo(0));
        Assert.That(HudEncode.Tenths(10_000_000), Is.EqualTo(ushort.MaxValue));
    }

    [Test]
    public void Status_FromTheRecord()
    {
        var r = new DriverRecord { Points = 1284, Money = 523_400, Km = 812.4, CleanKm = 6.4, PoliceDay = Now / DrivingRules.DayMs, PoliceDayTickets = 7 };
        var s = HudPackets.Status(r, LicenseColor.Gold, P, policeSlot: true, Now);
        Assert.That((s.Points, s.Money, s.License), Is.EqualTo((1284, 523_400L, (byte)LicenseColor.Gold)));
        Assert.That(s.Tier, Is.Empty, "no class");
        Assert.That(s.Km, Is.EqualTo(812.4f).Within(0.001f));
        Assert.That((s.CleanKm, s.BonusKm), Is.EqualTo((6.4f, 10f)));
        Assert.That(s.Flags, Is.EqualTo(HudStatusFlags.PoliceSlot));
        Assert.That((s.TicketsToday, s.TicketsLimit), Is.EqualTo(((byte)7, (byte)20)));
        Assert.That(s.Suspended, Is.EqualTo(0));

        r.PoliceDay--;
        r.PoliceSuspendedUntil = Now + 90_500;
        var english = new DrivingParams { Language = "en" };
        s = HudPackets.Status(r, LicenseColor.Blue, english, policeSlot: false, Now, TierRules.Name(english.Tiers, "b"));
        Assert.That(s.Tier, Is.EqualTo("B"), "the class's spelling in Driving.Tiers");
        Assert.That(s.TicketsToday, Is.EqualTo(0), "yesterday's tickets");
        Assert.That(s.Suspended, Is.EqualTo(91));
        Assert.That(s.Flags, Is.EqualTo(HudStatusFlags.English));

        r.PoliceSuspendedUntil = Now + 30L * 86_400_000;
        Assert.That(HudPackets.Status(r, LicenseColor.Blue, P, false, Now).Suspended, Is.EqualTo(ushort.MaxValue), "clamped, not wrapped");
    }

    [Test]
    public void Text_FitsTheFieldWithItsTerminator()
    {
        Assert.That(HudEncode.Text(null, 8), Is.Empty);
        Assert.That(HudEncode.Text("S", 8), Is.EqualTo("S"));
        Assert.That(HudEncode.Text("1234567", 8), Is.EqualTo("1234567"));
        Assert.That(HudEncode.Text("12345678", 8), Is.EqualTo("1234567"), "room for the terminator");
        Assert.That(HudEncode.Text("スーパー", 8), Is.EqualTo("スー"), "3 bytes a character, never cut inside one");
        Assert.That(HudEncode.Text("A😀😀", 8), Is.EqualTo("A😀"), "not between the halves of a surrogate pair");

        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        Assert.DoesNotThrow(() => writer.WritePacket(HudPackets.Status(new DriverRecord(), LicenseColor.Green, P, false, Now, "SuperGT500")),
            "a long class can't overflow the field");
    }

    [Test]
    public void StatusKey_TheClassCounts()
    {
        var status = new HudStatusPacket { Points = 100, Tier = "B" };
        var other = new HudStatusPacket { Points = 100, Tier = "A" };
        Assert.That(HudStatusKey.Of(status), Is.Not.EqualTo(HudStatusKey.Of(other)));
        Assert.That(HudStatusKey.Of(status), Is.EqualTo(HudStatusKey.Of(new HudStatusPacket { Points = 100, Tier = "B" })));
    }

    [Test]
    public void Toast_ClampsAndDefaults()
    {
        var t = HudPackets.Toast(HudToastKind.Ticket, 30, 25_000, value: 180, speedKph: 203.4f, license: LicenseColor.Blue, licenseBefore: LicenseColor.Gold);
        Assert.That((t.Kind, t.Points, t.Money, t.Value, t.Speed), Is.EqualTo((HudToastKind.Ticket, 30, 25_000, 180, (ushort)203)));
        Assert.That((t.License, t.LicenseBefore), Is.EqualTo(((byte)LicenseColor.Blue, (byte)LicenseColor.Gold)));
        Assert.That(t.Other, Is.EqualTo(255), "no other car");

        t = HudPackets.Toast(HudToastKind.Streak, 10, 10_000_000_000L);
        Assert.That(t.Money, Is.EqualTo(int.MaxValue));
        t = HudPackets.Toast(HudToastKind.License, license: LicenseColor.Gold);
        Assert.That(t.LicenseBefore, Is.EqualTo((byte)LicenseColor.Gold), "before defaults to now");
    }

    private static PursuitInput Standing(bool inPlace) => new(true, true, 0, inPlace, 30, false);

    [Test]
    public void Stop_CountsDownAndShowsTheStep()
    {
        var timeline = new PursuitTimeline(Now);
        var ticket = (Points: 30, Fine: 25_000L, Now: LicenseColor.Gold, After: LicenseColor.Blue);

        var s = HudPackets.Stop(timeline, Now + 7_000, Police, 203, 42, slowSideRight: false, policeAhead: false, inPlace: false, standing: false,
            policePlayer: false, ticket);
        Assert.That(s.Phase, Is.EqualTo(HudStopPhase.Requested));
        Assert.That((s.TimeLeft, s.TimeTotal), Is.EqualTo(((ushort)380, (ushort)450)), "45 s to comply, 7 s gone");
        Assert.That((s.Speed, s.Cap, s.Distance), Is.EqualTo(((ushort)203, (ushort)180, (ushort)42)));
        Assert.That((s.TicketPoints, s.Fine, s.License, s.LicenseAfter), Is.EqualTo(((ushort)30, 25_000, (byte)LicenseColor.Gold, (byte)LicenseColor.Blue)));
        Assert.That(s.Flags, Is.EqualTo(HudStopFlags.None));
        Assert.That(s.HoldTotal, Is.EqualTo(30));

        // Standing in the wrong place: asked to move over
        timeline.Update(Now + 8_000, Standing(false), Police);
        s = HudPackets.Stop(timeline, Now + 8_000, Police, 203, 42, true, true, false, true, true, ticket);
        Assert.That(s.Flags, Is.EqualTo(HudStopFlags.SlowSideRight | HudStopFlags.PoliceAhead | HudStopFlags.PolicePlayer | HudStopFlags.MoveOver));
        Assert.That(s.Hold, Is.EqualTo(0));

        // Standing in place: the hold counts towards StopConfirmSeconds
        timeline.Update(Now + 10_000, Standing(true), Police);
        timeline.Update(Now + 11_500, Standing(true), Police);
        s = HudPackets.Stop(timeline, Now + 11_500, Police, 203, 42, false, false, true, true, false, ticket);
        Assert.That(s.Flags, Is.EqualTo(HudStopFlags.InPlace));
        Assert.That(s.Hold, Is.EqualTo(15));

        // Stopped: waiting for the ticket, at the latest TicketMaxWaitSeconds
        Assert.That(timeline.Update(Now + 13_000, Standing(true), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
        s = HudPackets.Stop(timeline, Now + 18_000, Police, 203, 12, false, false, true, true, false, ticket);
        Assert.That(s.Phase, Is.EqualTo(HudStopPhase.Stopped));
        Assert.That((s.TimeLeft, s.TimeTotal), Is.EqualTo(((ushort)150, (ushort)200)));
        Assert.That(s.Hold, Is.EqualTo(s.HoldTotal), "the hold is done");
        Assert.That(s.Flags, Is.EqualTo(HudStopFlags.None), "no move over or hold flags once stopped");

        // Past the time: 0, not wrapped
        s = HudPackets.Stop(timeline, Now + 60_000, Police, 203, 12, false, false, true, true, false, ticket);
        Assert.That(s.TimeLeft, Is.EqualTo(0));
        Assert.That(HudPackets.StopEnded().Phase, Is.EqualTo(HudStopPhase.None));
    }

    private static PursuitInput StandingWithPolice(bool policeStopped, float policeBehind = 25) => new(true, true, 0, true, 25, policeStopped, policeBehind);

    [Test]
    public void Stop_AiPolice_CountsDownToTheArrivalThenToTheTicket()
    {
        var timeline = new PursuitTimeline(Now, aiPolice: true);
        var ticket = (Points: 30, Fine: 25_000L, Now: LicenseColor.Gold, After: LicenseColor.Blue);
        timeline.Update(Now + 1_000, StandingWithPolice(false), Police);
        Assert.That(timeline.Update(Now + 4_000, StandingWithPolice(false), Police), Is.EqualTo(PursuitEvent.StopConfirmed));

        // Waiting for the police car: until the stop is cancelled (ArriveTimeoutSeconds), not a ticket without it
        var s = HudPackets.Stop(timeline, Now + 14_000, Police, 212, 80, false, false, true, true, false, ticket);
        Assert.That(s.Phase, Is.EqualTo(HudStopPhase.Stopped));
        Assert.That((s.TimeLeft, s.TimeTotal), Is.EqualTo(((ushort)200, (ushort)300)), "30 s for the police car, 10 s gone");
        Assert.That((s.Speed, s.Cap), Is.EqualTo(((ushort)212, (ushort)180)), "the measured speed and the limit");

        // The police car stands behind: the ticket in TicketSeconds
        timeline.Update(Now + 15_000, StandingWithPolice(true), Police);
        s = HudPackets.Stop(timeline, Now + 17_000, Police, 212, 15, false, false, true, true, false, ticket);
        Assert.That((s.TimeLeft, s.TimeTotal), Is.EqualTo(((ushort)30, (ushort)50)));
    }

    [Test]
    public void Toast_StopCancelled()
    {
        var t = HudPackets.Toast(HudToastKind.StopCancelled);
        Assert.That((t.Kind, t.Points, t.Money), Is.EqualTo((HudToastKind.StopCancelled, 0, 0)), "no penalty");
        Assert.That((byte)HudToastKind.StopCancelled, Is.EqualTo(13), "the script's toast kind");
    }

    [Test]
    public void Timeline_HoldResetsWhenMoving()
    {
        var timeline = new PursuitTimeline(Now);
        Assert.That(timeline.HoldMilliseconds(Now), Is.EqualTo(0));
        timeline.Update(Now + 1_000, Standing(true), Police);
        Assert.That(timeline.HoldMilliseconds(Now + 2_200), Is.EqualTo(1_200));
        timeline.Update(Now + 2_500, new PursuitInput(true, true, 40, false, 30, false), Police);
        Assert.That(timeline.HoldMilliseconds(Now + 3_000), Is.EqualTo(0));
    }

    [Test]
    public void LicenseAfterViolation_PredictsTheTicket()
    {
        var gold = new DriverRecord { Km = 100, Points = 500 };
        Assert.That(DrivingRules.License(gold, Now, P), Is.EqualTo(LicenseColor.Gold));
        Assert.That(DrivingRules.LicenseAfterViolation(gold, 30, Now, P), Is.EqualTo(LicenseColor.Blue), "a violation blocks gold for GoldCleanDays");
        Assert.That(gold.Points, Is.EqualTo(500), "the record is not changed");
        Assert.That(gold.LastViolationAt, Is.EqualTo(0));

        var green = new DriverRecord { Km = 10, Points = 500 };
        Assert.That(DrivingRules.LicenseAfterViolation(green, 30, Now, P), Is.EqualTo(LicenseColor.Green));
    }

    [Test]
    public void StatusThrottle_OnChangeAtMostTwiceASecond()
    {
        var throttle = new HudStatusThrottle();
        var status = new HudStatusPacket { Points = 100, Km = 10.02f, CleanKm = 1.0f, BonusKm = 10 };
        var key = HudStatusKey.Of(status);
        Assert.That(throttle.ShouldSend(0, key), Is.True, "the first one");
        Assert.That(throttle.ShouldSend(1_000, key), Is.False, "nothing changed");

        status.Km = 10.08f;
        Assert.That(throttle.ShouldSend(2_000, HudStatusKey.Of(status)), Is.False, "less than 0.1 km");
        status.Km = 10.11f;
        Assert.That(throttle.ShouldSend(2_000, HudStatusKey.Of(status)), Is.True);

        status.Points = 90;
        Assert.That(throttle.ShouldSend(2_200, HudStatusKey.Of(status)), Is.False, "too soon");
        Assert.That(throttle.ShouldSend(2_450, HudStatusKey.Of(status)), Is.True, "the change goes out with the next update");

        throttle.Reset();
        Assert.That(throttle.ShouldSend(2_500, HudStatusKey.Of(status)), Is.False, "a forced one still waits for the interval");
        Assert.That(throttle.ShouldSend(2_900, HudStatusKey.Of(status)), Is.True, "forced: sent though unchanged");

        status.Suspended = 600;
        Assert.That(throttle.ShouldSend(4_000, HudStatusKey.Of(status)), Is.True);
        status.Suspended = 590;
        Assert.That(throttle.ShouldSend(5_000, HudStatusKey.Of(status)), Is.False, "the script counts the seconds down itself");
    }

    [Test]
    public void Route_HudClientsGetTheHudAndTheStopRequestInTheChatToo()
    {
        foreach (var notice in Enum.GetValues<DrivingNotice>())
        {
            Assert.That(DrivingHud.Route(notice, hudActive: false), Is.EqualTo(HudRoute.Chat), $"{notice} without the HUD");
            var expected = notice is DrivingNotice.StopRequest or DrivingNotice.StopCancelled ? HudRoute.Chat | HudRoute.Hud : HudRoute.Hud;
            Assert.That(DrivingHud.Route(notice, hudActive: true), Is.EqualTo(expected), $"{notice} with the HUD");
        }
    }

    [Test]
    public void ScriptConfiguration_PlainWords()
    {
        var config = DrivingHud.ScriptConfiguration(new DrivingParams { Language = "en" }, slowSideRight: true);
        Assert.That(config["language"], Is.EqualTo("en"));
        Assert.That(config["slowSide"], Is.EqualTo("right"));
        config = DrivingHud.ScriptConfiguration(P, slowSideRight: false);
        Assert.That((config["language"], config["slowSide"]), Is.EqualTo(("ja", "left")));
        foreach (var value in config.Values)
            Assert.That(value.ToString(), Does.Match("^[A-Za-z0-9]+$"), "nothing the INI section could read differently");
    }

    [Test]
    public void ScriptConfiguration_EndsUpInTheScriptSection()
    {
        var options = (CSPServerExtraOptions)RuntimeHelpers.GetUninitializedObject(typeof(CSPServerExtraOptions));
        options.ExtraOptions = "";
        var provider = new CSPServerScriptProvider(options);
        provider.AddScript("-- test", DrivingHud.ScriptName, DrivingHud.ScriptConfiguration(new DrivingParams { Language = "en" }, slowSideRight: true));
        Assert.That(options.ExtraOptions, Does.Contain("[SCRIPT_10-acg_driving.lua]"));
        Assert.That(options.ExtraOptions, Does.Contain("language = en"));
        Assert.That(options.ExtraOptions, Does.Contain("slowSide = right"));
    }

    [Test]
    public void Radio_SlotsAreEmptyByDefault()
    {
        var radio = new HudRadioPacket();
        for (int i = 0; i < HudRadioPacket.Slots; i++) Assert.That(radio.Get(i).Id, Is.EqualTo(HudRadioPacket.Empty));
        Assert.That((radio.Next, radio.StopId), Is.EqualTo((HudRadioPacket.Empty, HudRadioPacket.Empty)));
        radio.Set(2, 7, 203);
        Assert.That(radio.Get(2), Is.EqualTo(((byte)7, (ushort)203)));
        Assert.That(radio.Id2, Is.EqualTo(7));
    }
}
