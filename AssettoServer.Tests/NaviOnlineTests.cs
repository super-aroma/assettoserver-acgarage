using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using Microsoft.AspNetCore.Mvc;
using static AssettoServer.Tests.TestRoad;

namespace AssettoServer.Tests;

/// <summary>The in-game side of the navi on the server: the script, its online events and the teleport requests</summary>
public class NaviOnlineTests
{
    private const string Landmarks = """
        [TELEPORT_DESTINATIONS]
        POINT_0 = Position 1
        POINT_0_POS = 2500,0.4,30
        POINT_0_HEADING = 90
        POINT_0_GROUP = Shibaura PA
        POINT_0_TYPE = PA
        POINT_1 = Position 2
        POINT_1_POS = 2500,0.4,40
        POINT_1_HEADING = 270
        POINT_1_GROUP = Shibaura PA
        POINT_1_TYPE = PA
        POINT_2 = Gate
        POINT_2_POS = 1400,0.4,20
        POINT_2_TYPE = SP
        """;

    /// <summary>The rest of the server as a teleport request sees it</summary>
    private sealed class World : INaviWorld
    {
        public long Now { get; set; } = 1_000_000;
        public HashSet<EntryCar> Stopped { get; } = [];
        public List<Vector3> Cars { get; } = [];
        public bool StopInProgress(EntryCar car) => Stopped.Contains(car);
        public void OtherCars(EntryCar except, List<Vector3> into) => into.AddRange(Cars);
    }

    private static EntryCar Car(byte sessionId, ulong guid = 76561190000000001, int? csp = null)
    {
        var car = (EntryCar)RuntimeHelpers.GetUninitializedObject(typeof(EntryCar));
        typeof(EntryCar).GetField($"<{nameof(EntryCar.SessionId)}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(car, sessionId);
        typeof(EntryCar).GetProperty(nameof(EntryCar.Status))!.SetValue(car, new CarStatus());
        var client = (ACTcpClient)RuntimeHelpers.GetUninitializedObject(typeof(ACTcpClient));
        client.Guid = guid;
        client.SessionId = sessionId;
        client.EntryCar = car;
        if (csp.HasValue) typeof(ACTcpClient).GetProperty(nameof(ACTcpClient.CSPVersion))!.SetValue(client, csp);
        car.Client = client;
        return car;
    }

    private static NaviService Navi(NaviParams p, bool official) =>
        new(p, "test_track", official, NaviRoads.Exit().Graph(), null, NaviLandmarks.Parse(Landmarks));

    private static (NaviTeleports Desk, World World) Desk(bool official = true, NaviTeleportMode mode = NaviTeleportMode.Landmarks, bool rules = true)
    {
        var world = new World();
        return (new NaviTeleports(Navi(new NaviParams { Enabled = true, Teleport = mode, TeleportRules = rules }, official), world), world);
    }

    private static NaviTeleportPacket To(ushort landmark, byte slot = NaviTeleports.AnySlot) => new() { Landmark = landmark, Slot = slot };

    private static (NaviTeleportResult Result, int Wait) Outcome(NaviTeleportResultPacket answer) => ((NaviTeleportResult)answer.Result, answer.Wait);

    private static string Structure(Type type)
    {
        var info = OnlineEventGenerator.ParseClientMessage(type);
        return OnlineEventGenerator.GenerateStructure(info.Key, info.Fields);
    }

    // The layouts CSP builds from the declarations in acg_navi.lua (computed with the SDK's ac_struct_item.lua in LuaJIT)
    [TestCase(typeof(NaviHelloPacket), "uint8_t state;uint8_t version;//ACG_NaviHello")]
    [TestCase(typeof(NaviKeyPacket), "char key[32];//ACG_NaviKey")]
    [TestCase(typeof(NaviTeleportPacket), "vec3 position;uint16_t landmark;uint8_t flags;uint8_t slot;//ACG_NaviTeleport")]
    [TestCase(typeof(NaviTeleportResultPacket), "vec3 direction;vec3 position;float heading;uint16_t landmark;uint16_t wait;uint8_t flags;uint8_t result;uint8_t slot;//ACG_NaviTeleportResult")]
    [TestCase(typeof(NaviGhostPacket), "uint8_t car;uint8_t seconds;//ACG_NaviGhost")]
    public void Packets_HaveTheLayoutsOfTheScript(Type type, string expected)
    {
        Assert.That(Structure(type), Is.EqualTo(expected));
    }

    private static readonly Dictionary<string, (string Type, int Size)> LuaTypes = new()
    {
        ["byte"] = ("uint8_t", 1),
        ["uint16"] = ("uint16_t", 2),
        ["float"] = ("float", 4),
        ["vec3"] = ("vec3", 12)
    };

    /// <summary>The script's declarations, laid out like CSP does (size, then name): the same as the C# packets</summary>
    [Test]
    public void Script_DeclaresTheSameFieldsAsThePackets()
    {
        string lua = Encoding.UTF8.GetString(NaviOnline.Script());
        var events = Regex.Matches(lua, @"ac\.OnlineEvent\(\{\s*ac\.StructItem\.key\('(?<key>[^']+)'\),(?<body>.*?)\}, function", RegexOptions.Singleline);
        var structures = new Dictionary<string, string>();
        foreach (Match e in events)
        {
            var fields = Regex.Matches(e.Groups["body"].Value, @"(?<name>\w+) = ac\.StructItem\.(?<type>\w+)\((?<arg>\d*)\)")
                .Select(f => (Name: f.Groups["name"].Value, Type: f.Groups["type"].Value, Arg: f.Groups["arg"].Value))
                .Select(f => f.Type == "string"
                    ? (f.Name, Field: $"char {f.Name}[{int.Parse(f.Arg)}];", Size: -int.Parse(f.Arg))
                    : (f.Name, Field: $"{LuaTypes[f.Type].Type} {f.Name};", LuaTypes[f.Type].Size))
                .OrderByDescending(f => f.Size).ThenBy(f => f.Name, StringComparer.Ordinal);
            structures[e.Groups["key"].Value] = string.Concat(fields.Select(f => f.Field)) + "//" + e.Groups["key"].Value;
        }

        Assert.That(structures, Has.Count.EqualTo(5));
        foreach (var type in new[] { typeof(NaviHelloPacket), typeof(NaviKeyPacket), typeof(NaviTeleportPacket), typeof(NaviTeleportResultPacket), typeof(NaviGhostPacket) })
        {
            string key = type.GetCustomAttribute<OnlineEventAttribute>()!.Key!;
            Assert.That(structures[key], Is.EqualTo(Structure(type)), key);
        }
    }

    [Test]
    public void TeleportAnswer_IsWrittenWithoutGaps()
    {
        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(new NaviTeleportResultPacket
        {
            Position = new Vector3(1, 2, 3), Direction = new Vector3(4, 5, 6), Heading = 270, Wait = 200, Landmark = 7, Result = 5, Slot = 2, Flags = NaviTeleportFlags.Heading
        });

        // Extended protocol, client message, session 255, Lua message, packet type, then the fields in the script's order
        Assert.Multiple(() =>
        {
            Assert.That(length, Is.EqualTo(1 + 1 + 1 + 2 + 4 + 12 + 12 + 4 + 2 + 2 + 3));
            Assert.That(BitConverter.ToUInt32(buffer, 5), Is.EqualTo(NaviTeleportResultPacket.PacketType));
            Assert.That(BitConverter.ToSingle(buffer, 9), Is.EqualTo(4), "direction first");
            Assert.That(BitConverter.ToSingle(buffer, 9 + 12), Is.EqualTo(1), "then position");
            Assert.That(BitConverter.ToSingle(buffer, 9 + 24), Is.EqualTo(270));
            Assert.That(BitConverter.ToUInt16(buffer, 9 + 28), Is.EqualTo(7), "landmark");
            Assert.That(BitConverter.ToUInt16(buffer, 9 + 30), Is.EqualTo(200), "wait");
            Assert.That(buffer[(9 + 32)..(9 + 35)], Is.EqualTo(new byte[] { 1, 5, 2 }), "flags, result, slot");
        });
    }

    [Test]
    public void Script_IsBuiltInAndGetsItsSettings()
    {
        string lua = Encoding.UTF8.GetString(NaviOnline.Script());
        var japanese = NaviOnline.ScriptConfiguration("ja");
        var english = NaviOnline.ScriptConfiguration("en");

        Assert.Multiple(() =>
        {
            Assert.That(lua, Does.StartWith("-- ACGarage Navi"));
            Assert.That(lua, Does.Contain("function script.drawUI()").And.Contain("function script.update(dt)"));
            Assert.That(lua, Does.Contain("/acg/navi/info?format=lua").And.Contain("/acg/navi/graph?v=").And.Contain("/acg/navi/route?format=lua").And.Contain("/acg/navi/say/"));
            Assert.That(lua, Does.Not.Contain("\r"), "one kind of line ends");
            Assert.That((japanese["language"], english["language"], NaviOnline.ScriptConfiguration(null)["language"]), Is.EqualTo(("ja", "en", "ja")));
            Assert.That(japanese["directionSign"], Is.EqualTo(-1), "physics.setCarPosition takes the opposite of the way to face, as upstream sends it");
            Assert.That(TeleportCarPacket.DirectionSign, Is.EqualTo(-1));
            foreach (var value in japanese.Values) Assert.That(value.ToString(), Does.Match("^-?[A-Za-z0-9]+$"), "nothing the INI section could read differently");
        });
    }

    private static (NaviOnline Online, CSPServerExtraOptions Options, CSPServerScriptProvider Scripts, CSPClientMessageTypeManager Types) Online(bool enabled, bool clientMessages)
    {
        var extra = new ACExtraConfiguration { EnableClientMessages = clientMessages, Navi = new NaviParams { Enabled = enabled, Teleport = NaviTeleportMode.Landmarks } };
        extra.Driving.Language = "en";
        var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, extra);
        var options = (CSPServerExtraOptions)RuntimeHelpers.GetUninitializedObject(typeof(CSPServerExtraOptions));
        options.ExtraOptions = "";
        var scripts = new CSPServerScriptProvider(options);
        var types = new CSPClientMessageTypeManager();
        var manager = (EntryCarManager)RuntimeHelpers.GetUninitializedObject(typeof(EntryCarManager));
        var session = (SessionManager)RuntimeHelpers.GetUninitializedObject(typeof(SessionManager));
        var online = new NaviOnline(configuration, Navi(extra.Navi, false), scripts, types, manager, session, null!);
        return (online, options, scripts, types);
    }

    [Test]
    public void Script_IsServedOnlyWhenTheNaviIsOn()
    {
        var off = Online(enabled: false, clientMessages: true);
        var noMessages = Online(enabled: true, clientMessages: false);
        var on = Online(enabled: true, clientMessages: true);

        Assert.Multiple(() =>
        {
            Assert.That(new ACExtraConfiguration().Navi.Enabled, Is.False, "off unless the owner turns it on");
            Assert.That(AssettoServer.Server.Driving.OnlineLobby.Features(), Does.Contain("navi-window"),
                "AC Garage writes the settings of the window (TeleportGhostSeconds, TestStreams) only for builds that list the feature");
            Assert.That(off.Online.Available, Is.False);
            Assert.That(off.Scripts.Scripts, Is.Empty);
            Assert.That(off.Options.ExtraOptions, Is.Empty);
            Assert.That(off.Types.MessageTypes, Is.Empty, "no teleport requests are answered either");

            Assert.That(noMessages.Online.Available, Is.False, "the script's events need EnableClientMessages");
            Assert.That(noMessages.Scripts.Scripts, Is.Empty);

            Assert.That(on.Online.Available, Is.True);
            Assert.That(on.Scripts.Scripts, Has.Count.EqualTo(1));
            var served = (FileContentResult)on.Scripts.Scripts[0]();
            Assert.That(served.ContentType, Is.EqualTo("text/x-lua"));
            Assert.That(served.FileContents, Is.EqualTo(NaviOnline.Script()));
            Assert.That(on.Options.ExtraOptions, Does.Contain("[SCRIPT_10-acg_navi.lua]").And.Contain("language = en").And.Contain("directionSign = -1"));
            Assert.That(on.Types.MessageTypes.Keys, Is.EquivalentTo(new[] { NaviHelloPacket.PacketType, NaviTeleportPacket.PacketType }));
        });
    }

    [Test]
    public void OfficialServer_TeleportsToAFreePlaceOfALandmarkWhenTheRulesAllowIt()
    {
        var (desk, world) = Desk();
        var car = Car(3);
        desk.Joined(car);

        // Just joined (or just stopped): three seconds of standing first
        var moving = desk.Request(car, To(0));
        world.Now += 2000;
        var almost = desk.Request(car, To(0));
        world.Now += 1000;
        // Creeping in a queue is standing; driving is not
        desk.Moved(car, new Vector3(1, 0, 0));
        var ok = desk.Request(car, To(0));

        Assert.Multiple(() =>
        {
            Assert.That(Outcome(moving), Is.EqualTo((NaviTeleportResult.Moving, 3)));
            Assert.That(Outcome(almost), Is.EqualTo((NaviTeleportResult.Moving, 1)));
            Assert.That(Outcome(ok), Is.EqualTo((NaviTeleportResult.Ok, 0)));
            Assert.That(ok.Position, Is.EqualTo(new Vector3(2500, 0.4f, 30)), "the first place of the landmark");
            Assert.That(ok.Heading, Is.EqualTo(90));
            Assert.That((ok.Slot, ok.Landmark, ok.Flags), Is.EqualTo(((byte)0, (ushort)0, NaviTeleportFlags.Heading)));
            Assert.That(moving.Position, Is.EqualTo(Vector3.Zero), "a refusal names no place");
        });

        // Five minutes until the next one, for the player and not for the slot: leaving and joining again does not help
        world.Now += 10_000;
        var again = desk.Request(car, To(1));
        var rejoined = Car(5);
        desk.Joined(rejoined);
        world.Now += 4000;
        var afterRejoin = desk.Request(rejoined, To(1));
        var someoneElse = Car(6, guid: 76561190000000002);
        desk.Joined(someoneElse);
        world.Now += 3000;
        var other = desk.Request(someoneElse, To(1));
        world.Now += 300_000;
        var later = desk.Request(car, To(1));

        Assert.Multiple(() =>
        {
            Assert.That(Outcome(again), Is.EqualTo((NaviTeleportResult.Cooldown, 290)));
            Assert.That(Outcome(afterRejoin), Is.EqualTo((NaviTeleportResult.Cooldown, 286)));
            Assert.That(Outcome(other).Result, Is.EqualTo(NaviTeleportResult.Ok), "another player has his own wait");
            Assert.That(Outcome(later).Result, Is.EqualTo(NaviTeleportResult.Ok));
        });
    }

    [Test]
    public void OfficialServer_RefusesDuringAStopAfterAContactForPoliceAndWhenThePlaceIsTaken()
    {
        var (desk, world) = Desk();
        var car = Car(3);
        desk.Joined(car);
        world.Now += 5000;

        world.Stopped.Add(car);
        var stopped = desk.Request(car, To(0));
        world.Stopped.Clear();

        desk.Contact(car);
        world.Now += 15_000;
        var contact = desk.Request(car, To(0));
        world.Now += 45_000;

        car.IsPoliceSlot = true;
        var police = desk.Request(car, To(0));
        car.IsPoliceSlot = false;

        // A car on the first place: the second one; cars on both: no place
        world.Cars.Add(new Vector3(2501, 0.4f, 31));
        var second = desk.Request(car, To(0));
        world.Now += 400_000;
        world.Cars.Add(new Vector3(2499, 0.4f, 41));
        var full = desk.Request(car, To(0));
        world.Cars.Clear();
        var wanted = desk.Request(car, To(0, slot: 1));
        world.Now += 400_000;

        var free = desk.Request(car, new NaviTeleportPacket { Landmark = NaviTeleports.FreePoint, Position = new Vector3(2000, 0, 0) });
        var unknown = desk.Request(car, To(9));
        var old = desk.Request(Car(4, guid: 76561190000000009, csp: 2000), To(0));
        var newEnough = Car(7, guid: 76561190000000010, csp: 2651);
        desk.Joined(newEnough);

        Assert.Multiple(() =>
        {
            Assert.That(Outcome(stopped), Is.EqualTo((NaviTeleportResult.Police, 0)));
            Assert.That(Outcome(contact), Is.EqualTo((NaviTeleportResult.Contact, 45)));
            Assert.That(Outcome(police), Is.EqualTo((NaviTeleportResult.PoliceSlot, 0)));
            Assert.That(Outcome(second).Result, Is.EqualTo(NaviTeleportResult.Ok));
            Assert.That((second.Slot, second.Position, second.Heading), Is.EqualTo(((byte)1, new Vector3(2500, 0.4f, 40), 270f)), "the place nobody stands on");
            Assert.That(Outcome(full), Is.EqualTo((NaviTeleportResult.Occupied, 0)));
            Assert.That((Outcome(wanted).Result, wanted.Slot), Is.EqualTo((NaviTeleportResult.Ok, (byte)1)), "the place asked for when it is free");
            Assert.That(Outcome(free).Result, Is.EqualTo(NaviTeleportResult.NotLandmark), "landmarks only on an official server");
            Assert.That(Outcome(unknown).Result, Is.EqualTo(NaviTeleportResult.NoPlace));
            Assert.That(Outcome(old).Result, Is.EqualTo(NaviTeleportResult.OldCsp), "CSP before 0.2.0 can't move a car from a script");
            Assert.That(Outcome(desk.Request(newEnough, To(0))).Result, Is.EqualTo(NaviTeleportResult.Moving));
        });
    }

    /// <summary>
    /// The server sees a car at its new place only with its next position update: until then the place is kept for it,
    /// so that a second player asking in between is not put on the same spot.
    /// </summary>
    [Test]
    public void PlayersAskingOneAfterAnother_AreNotPutOnTheSamePlace()
    {
        var (desk, world) = Desk();
        var cars = Enumerable.Range(0, 6).Select(i => Car((byte)(10 + i), guid: 76561190000000100 + (ulong)i)).ToArray();
        foreach (var car in cars) desk.Joined(car);
        world.Now += 5000;

        // Nobody has moved yet as far as the server knows
        var first = desk.Request(cars[0], To(0));
        var second = desk.Request(cars[1], To(0));
        var third = desk.Request(cars[2], To(0));

        // The first car is seen at its place and drives off: its position speaks for it from then on
        cars[0].Status.Position = first.Position;
        world.Cars.Add(first.Position);
        var whileThere = desk.Request(cars[3], To(0));
        world.Cars.Clear();
        cars[0].Status.Position = new Vector3(2400, 0.4f, 3);
        var afterItLeft = desk.Request(cars[3], To(0));

        // The second car never arrives (its script could not move it): its place is free again after a while
        world.Now += NaviTeleports.ReserveMilliseconds - 1000;
        var stillKept = desk.Request(cars[4], To(0, slot: 1));
        world.Now += 2000;
        var released = desk.Request(cars[5], To(0, slot: 1));

        Assert.Multiple(() =>
        {
            Assert.That((Outcome(first).Result, first.Slot), Is.EqualTo((NaviTeleportResult.Ok, (byte)0)));
            Assert.That((Outcome(second).Result, second.Slot), Is.EqualTo((NaviTeleportResult.Ok, (byte)1)), "the place just given to the first car is taken");
            Assert.That(second.Position, Is.EqualTo(new Vector3(2500, 0.4f, 40)));
            Assert.That(Outcome(third).Result, Is.EqualTo(NaviTeleportResult.Occupied), "both places are on their way to someone");
            Assert.That(Outcome(whileThere).Result, Is.EqualTo(NaviTeleportResult.Occupied));
            Assert.That((Outcome(afterItLeft).Result, afterItLeft.Slot), Is.EqualTo((NaviTeleportResult.Ok, (byte)0)), "free as soon as the car that was seen there has left");
            Assert.That(Outcome(stillKept).Result, Is.EqualTo(NaviTeleportResult.Occupied), "both places are still kept for cars on their way");
            Assert.That((Outcome(released).Result, released.Slot), Is.EqualTo((NaviTeleportResult.Ok, (byte)1)));
        });
    }

    [Test]
    public void CommunityServer_TeleportsAsItsOwnerSetIt()
    {
        var car = Car(3);
        car.Status.Velocity = new Vector3(40, 0, 0);

        var (off, _) = Desk(official: false, mode: NaviTeleportMode.Off);
        var (plain, plainWorld) = Desk(official: false, mode: NaviTeleportMode.Free, rules: false);
        var (ruled, _) = Desk(official: false, mode: NaviTeleportMode.Free);
        var (official, officialWorld) = Desk(official: true, mode: NaviTeleportMode.Free, rules: false);

        plain.Joined(car);
        plain.Moved(car, car.Status.Velocity);
        plain.Contact(car);
        plainWorld.Stopped.Add(car);
        var landmark = plain.Request(car, To(1));
        var again = plain.Request(car, To(1));
        // A point of the map: onto the lane nearest to it, the way the lane runs
        var point = plain.Request(car, new NaviTeleportPacket { Landmark = NaviTeleports.FreePoint, Position = new Vector3(2000, 0, 5) });
        var nowhere = plain.Request(car, new NaviTeleportPacket { Landmark = NaviTeleports.FreePoint, Position = new Vector3(2000, 0, 900) });
        var high = plain.Request(car, new NaviTeleportPacket { Landmark = NaviTeleports.FreePoint, Position = new Vector3(2000, 30, 5), Flags = NaviTeleportFlags.Height });

        ruled.Joined(car);
        official.Joined(car);
        officialWorld.Now += 5000;

        Assert.Multiple(() =>
        {
            Assert.That(Outcome(off.Request(car, To(0))).Result, Is.EqualTo(NaviTeleportResult.Off));
            Assert.That(Outcome(landmark).Result, Is.EqualTo(NaviTeleportResult.Ok), "no rules: driving, right after a contact, in a stop");
            Assert.That(Outcome(again).Result, Is.EqualTo(NaviTeleportResult.Ok), "and no wait");
            Assert.That(landmark.Position, Is.EqualTo(new Vector3(1400, 0.4f, 20)));

            Assert.That(Outcome(point).Result, Is.EqualTo(NaviTeleportResult.Ok));
            Assert.That(point.Flags, Is.EqualTo(NaviTeleportFlags.Direction));
            Assert.That(point.Position.X, Is.EqualTo(2000).Within(1.5f));
            Assert.That(point.Position.Z, Is.EqualTo(3).Within(0.01f), "on the lane, not between two");
            Assert.That(point.Direction.X, Is.EqualTo(1).Within(0.01f), "the way the lane runs");
            Assert.That(Outcome(nowhere).Result, Is.EqualTo(NaviTeleportResult.NoPlace), "no road within 60 m");
            Assert.That(Outcome(high).Result, Is.EqualTo(NaviTeleportResult.NoPlace), "a road above or below is another road");

            Assert.That(Outcome(ruled.Request(car, To(0))).Result, Is.EqualTo(NaviTeleportResult.Moving), "the rules are on unless the owner switches them off");
            Assert.That(Outcome(official.Request(car, new NaviTeleportPacket { Landmark = NaviTeleports.FreePoint, Position = new Vector3(2000, 0, 5) })).Result,
                Is.EqualTo(NaviTeleportResult.NotLandmark), "an official server is never free, whatever its settings say");
            Assert.That(Outcome(official.Request(car, To(0))).Result, Is.EqualTo(NaviTeleportResult.Ok));
        });
    }

    /// <summary>The police's own state: a player who was asked to stop can't teleport away until the stop is over</summary>
    [Test]
    public void PoliceStop_BlocksTheTeleportUntilItIsOver()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 700, AiDriverType.Police);
        var player = sim.AddPlayer(6, 620, 200);
        player.ReactionSeconds = 0.3f;
        player.BrakeMs2 = 9;

        var world = new PoliceWorld(sim);
        var navi = new NaviService(new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Landmarks }, "test_track", true, null, null, NaviLandmarks.Parse(Landmarks));
        var desk = new NaviTeleports(navi, world);
        desk.Joined(player.Car);

        Assert.That(sim.PoliceService.IsStopInProgress(player.Car), Is.False);
        Assert.That(sim.PoliceService.TryStart(player.Car, player.Car.Client!.Guid, "Player", 200, sim.Now, police, null), Is.True);
        Assert.That(sim.PoliceService.IsStopInProgress(player.Car), Is.True, "asked to stop");

        // The player pulls over and stands: still no teleport while the ticket is being written
        var results = new List<NaviTeleportResult>();
        sim.Run(60, () =>
        {
            desk.Moved(player.Car, player.Car.Status.Velocity);
            if (player.Car.Status.Velocity.Length() < 1 && sim.PoliceService.IsStopInProgress(player.Car))
                results.Add((NaviTeleportResult)desk.Request(player.Car, To(0)).Result);
            return !sim.PoliceService.IsStopInProgress(player.Car);
        });

        Assert.Multiple(() =>
        {
            Assert.That(sim.PoliceService.IsStopInProgress(player.Car), Is.False, "the stop is over");
            Assert.That(results, Is.Not.Empty);
            Assert.That(results.Where(r => r != NaviTeleportResult.Moving), Is.All.EqualTo(NaviTeleportResult.Police));
            Assert.That(results, Does.Contain(NaviTeleportResult.Police));
        });

        desk.Moved(player.Car, Vector3.Zero);
        sim.Run(4);
        Assert.That((NaviTeleportResult)desk.Request(player.Car, To(0)).Result, Is.EqualTo(NaviTeleportResult.Ok), "and then the teleport is granted");
    }

    private sealed class PoliceWorld(PoliceSimulation sim) : INaviWorld
    {
        public long Now => sim.Now;
        public bool StopInProgress(EntryCar car) => sim.PoliceService.IsStopInProgress(car);

        public void OtherCars(EntryCar except, List<Vector3> into)
        {
        }
    }

    [Test]
    public void Info_OffersTheTeleportAndNamesItsSettings()
    {
        JsonElement Info(NaviParams p, bool official) => JsonDocument.Parse(Navi(p, official).Info()).RootElement.Clone();

        var official = Info(new NaviParams { Enabled = true, Teleport = NaviTeleportMode.Free, ShowPlayers = true, TeleportGhostSeconds = 8 }, true);
        var community = Info(new NaviParams
        {
            Enabled = true, Teleport = NaviTeleportMode.Free, TeleportRules = false, ShowPlayers = true,
            TestStreams = [new NaviRadioStation { Name = "AAC", Url = "https://example.test/live.aac" }, new NaviRadioStation { Name = "empty" }]
        }, false);
        var off = Info(new NaviParams { Enabled = true }, false);

        Assert.Multiple(() =>
        {
            Assert.That(official.GetProperty("features").GetProperty("teleport").GetBoolean(), Is.True);
            Assert.That(official.GetProperty("teleport").GetProperty("mode").GetString(), Is.EqualTo("landmarks"));
            Assert.That(official.GetProperty("teleport").GetProperty("ghostSeconds").GetInt32(), Is.EqualTo(8));
            Assert.That(official.GetProperty("teleport").GetProperty("directionSign").GetInt32(), Is.EqualTo(-1));
            Assert.That(official.GetProperty("features").GetProperty("players").GetBoolean(), Is.False, "the map of an official server is no police radar");

            Assert.That(community.GetProperty("teleport").GetProperty("mode").GetString(), Is.EqualTo("free"));
            Assert.That(community.GetProperty("features").GetProperty("players").GetBoolean(), Is.True);
            var streams = community.GetProperty("testStreams").EnumerateArray().ToArray();
            Assert.That(streams, Has.Length.EqualTo(1));
            Assert.That((streams[0].GetProperty("name").GetString(), streams[0].GetProperty("url").GetString()), Is.EqualTo(("AAC", "https://example.test/live.aac")));

            Assert.That(off.GetProperty("features").GetProperty("teleport").GetBoolean(), Is.False);
            Assert.That(off.GetProperty("teleport").GetProperty("ghostSeconds").GetInt32(), Is.EqualTo(5));
            Assert.That(off.GetProperty("testStreams").GetArrayLength(), Is.EqualTo(0));
        });
    }

    [Test]
    public void Settings_OfTheWindowAreCheckedAndWritten()
    {
        static List<string> Errors(NaviParams navi)
        {
            var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
            typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, new ACExtraConfiguration { Navi = navi });
            return new ACServerConfigurationValidator().Validate(configuration).Errors.Where(e => e.PropertyName.Contains("Navi")).Select(e => e.ErrorMessage).ToList();
        }

        string path = Path.Join(Path.GetTempPath(), $"acg_navi_cfg_{Guid.NewGuid():N}.yml");
        try
        {
            new ACExtraConfiguration().ToFile(path);
            string written = File.ReadAllText(path);

            Assert.Multiple(() =>
            {
                Assert.That(written, Does.Contain("TeleportGhostSeconds: 5").And.Contain("TestStreams: []").And.Contain("VoicePack: ''").And.Contain("VoiceBaseUrl: ''"));
                Assert.That(Errors(new NaviParams { VoicePack = "nemo-f1-v1", VoiceBaseUrl = "https://cdn.example.test/voice", TeleportGhostSeconds = 0 }), Is.Empty);
                Assert.That(Errors(new NaviParams { VoicePack = "../secret" }), Has.Count.EqualTo(1), "the name of a folder of navi/voice");
                Assert.That(Errors(new NaviParams { VoiceBaseUrl = "cdn.example.test" }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { TeleportGhostSeconds = 31 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { TeleportGhostSeconds = -1 }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { TestStreams = [new NaviRadioStation { Name = "HLS", Url = "file:///c:/a.m3u8" }] }), Has.Count.EqualTo(1));
                Assert.That(Errors(new NaviParams { TestStreams = [new NaviRadioStation { Name = "HLS", Url = "https://example.test/a.m3u8" }] }), Is.Empty);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
