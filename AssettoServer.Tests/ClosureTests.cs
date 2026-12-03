using System.Numerics;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Tests;

/// <summary>
/// Lane closures (Driving.Closures) with the real AI on the PoliceSimulation road: lane 0 (z = 0) is the leftmost lane and
/// the slow lane, lane i at z = i * 3 m. The closures are started by hand (no random ones during the tests)
/// </summary>
public class ClosureTests
{
    private const float Site = 3000;

    private static void Quiet(ACExtraConfiguration e)
    {
        e.Driving.Closures.IntervalMinMinutes = e.Driving.Closures.IntervalMaxMinutes = 10_000;
    }

    private static Action<ACExtraConfiguration> Quiet(Action<ACExtraConfiguration> more) => e =>
    {
        Quiet(e);
        more(e);
    };

    private static bool Hazards(AiState ai) => (ai.Status.StatusFlag & CarStatusFlags.HazardsOn) != 0;

    private static float Kph(AiState ai) => ai.CurrentSpeed * 3.6f;

    /// <summary>A breakdown in lane 0 at the site, run until its car stands there</summary>
    private static (Closure Closure, AiState Car) PlaceBreakdown(PoliceSimulation sim, int lane = 0)
    {
        var car = sim.AddIdleAi(AiDriverType.Normal);
        var closure = sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(lane, Site), sim.Now, out var why);
        Assert.That(why, Is.Null);
        Assert.That(closure, Is.Not.Null);
        sim.RunClosures = true;
        sim.Run(120, () => closure!.Phase == ClosurePhase.Placed);
        Assert.That(closure!.Phase, Is.EqualTo(ClosurePhase.Placed), "the car stands in its place");
        return (closure, car);
    }

    // Places --------------------------------------------------------------------------------------------------------------

    [TestCase(0, Site, null)]
    [TestCase(2, Site, null)]
    [TestCase(1, Site, "edge")]
    [TestCase(0, 200f, "end")]
    public void Site_AnEdgeLaneWithRoomBeforeAndAfter(int lane, float x, string? expected)
    {
        using var sim = new PoliceSimulation(3, Quiet);
        Assert.That(ClosureSites.Reject(sim.Spline, null, sim.PointAt(lane, x), 8, 350, sim.Configuration.Extra.Driving.Closures), Is.EqualTo(expected));
    }

    [Test]
    public void Site_NotNearTheEndOfTheRoad()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        Assert.That(ClosureSites.Reject(sim.Spline, null, sim.PointAt(0, 5900), 8, 350, sim.Configuration.Extra.Driving.Closures), Is.Not.Null);
    }

    [Test]
    public void Site_NotOnARoadWithOneLane()
    {
        using var sim = new PoliceSimulation(1, Quiet);
        Assert.That(ClosureSites.Reject(sim.Spline, null, sim.PointAt(0, Site), 8, 350, sim.Configuration.Extra.Driving.Closures), Is.EqualTo("lanes"));
    }

    /// <summary>Nearly straight where the cars stand and the traffic passes: a 500 m radius just after the site is too tight, 3 km is fine</summary>
    [TestCase(500f, "curve")]
    [TestCase(3000f, null)]
    public void Site_NearlyStraight(float radius, string? expected)
    {
        using var sim = new PoliceSimulation(3, Quiet, curveFromMeters: Site + 20, curveRadius: radius);
        Assert.That(ClosureSites.Reject(sim.Spline, null, sim.PointAt(0, Site), 8, 350, sim.Configuration.Extra.Driving.Closures), Is.EqualTo(expected));
    }

    /// <summary>A lane added (or ending) within AwayFromJunctionsMeters after the closure: the cross-section changes there</summary>
    [TestCase(Site + 200, "lane_count")]
    [TestCase(Site + 450, null)]
    public void Site_AwayFromWhereTheLanesChange(float laneFrom, string? expected)
    {
        using var sim = new PoliceSimulation(3, Quiet, lastLaneFromMeters: laneFrom);
        Assert.That(ClosureSites.Reject(sim.Spline, null, sim.PointAt(0, Site), 8, 350, sim.Configuration.Extra.Driving.Closures), Is.EqualTo(expected));
    }

    [Test]
    public void Target_OneClosurePerKmPerClosure()
    {
        var p = new ClosureParams();
        Assert.That(ClosureSites.Target(2, p), Is.EqualTo(1));
        Assert.That(ClosureSites.Target(15, p), Is.EqualTo(2));
        Assert.That(ClosureSites.Target(80, p), Is.EqualTo(3), "MaxClosures");
    }

    [Test]
    public void Start_NeedsAFreeCar_SpacingAndNoPlayerNear()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site), sim.Now, out var why), Is.Null);
        Assert.That(why, Is.EqualTo("no_car"));
        Assert.That(sim.Closures.TryStart(ClosureKind.Roadworks, sim.PointAt(0, Site), sim.Now, out why), Is.Null, "no work vehicle slot");
        Assert.That(why, Is.EqualTo("no_car"));

        sim.AddIdleAi(AiDriverType.Normal);
        sim.AddIdleAi(AiDriverType.Normal);
        var oncoming = sim.AddPlayer(3, Site - 300, -100);
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site), sim.Now, out why), Is.Not.Null, "a player driving the other way doesn't count");
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(2, Site + 1000), sim.Now, out why), Is.Null);
        Assert.That(why, Is.EqualTo("spacing"));

        oncoming.Place(3, 0);
        var player = sim.AddPlayer(3, Site + 2500 - 500, 100);
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site + 2500), sim.Now, out why), Is.Null);
        Assert.That(why, Is.EqualTo("player"), "a player within StartAwayMeters");
        player.Place(3, Site + 2500 - 700);
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site + 2500), sim.Now, out why), Is.Null);
        Assert.That(why, Is.EqualTo("player"), "near where the car starts from");
        player.Place(3, Site + 2500 - 1000);
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site + 2500), sim.Now, out why), Is.Not.Null);
        Assert.That(sim.Closures.Closures, Has.Count.EqualTo(2));
    }

    // A broken-down car ------------------------------------------------------------------------------------------------

    /// <summary>
    /// An ordinary traffic car comes driving, switches on its hazards 150 m before its place while still fast, stops in its
    /// lane and pulls over towards the edge of the road (away from the open lane); it is kept (on duty)
    /// </summary>
    [Test]
    public void Breakdown_ComesDriving_HazardsOn_StopsAndPullsOver()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        var car = sim.AddIdleAi(AiDriverType.Normal);
        var closure = sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, Site), sim.Now, out _)!;
        Assert.That(car.Initialized, Is.True);
        Assert.That(car.Status.Position.X, Is.EqualTo(Site + 4 - ClosureService.BreakdownApproachMeters).Within(2), "starts before its place");
        Assert.That(car.IsOnDuty, Is.True);
        Assert.That(car.CanThank, Is.False);

        bool hazardsEarly = false, hazardsFast = false;
        sim.RunClosures = true;
        sim.Run(120, () =>
        {
            float x = car.Status.Position.X;
            if (Kph(car) > 25 && Hazards(car))
            {
                if (x < Site - 160) hazardsEarly = true;
                else hazardsFast = true;
            }
            return closure.Phase == ClosurePhase.Placed;
        });
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Placed));
        Assert.That(hazardsEarly, Is.False, "an ordinary car until near its place");
        Assert.That(hazardsFast, Is.True, "hazards on while still driving");
        Assert.That(car.Status.Position.X, Is.EqualTo(Site + 4).Within(3.5), "stands in its place");

        sim.Run(10);
        Assert.That(car.CurrentSpeed, Is.LessThan(0.3f));
        Assert.That(Hazards(car), Is.True);
        Assert.That(car.Status.Position.Z, Is.EqualTo(-sim.Configuration.Extra.Driving.Closures.ShoulderMeters).Within(0.25), "towards the shoulder");
        Assert.That(car.IsClosureStopped, Is.True);
        Assert.That(car.DriverType, Is.EqualTo(AiDriverType.Normal));
        Assert.That(sim.Closures.IsClosedLane(sim.PointAt(0, Site - 200)), Is.True);
        Assert.That(sim.Closures.IsClosedLane(sim.PointAt(1, Site - 200)), Is.False);
        Assert.That(sim.Closures.IsClosedLane(sim.PointAt(0, Site - 400)), Is.False, "before MergeBeforeMeters");
    }

    /// <summary>
    /// Traffic leaves the closed lane before the closure, nobody changes into it there, and the cars slow down to pass at
    /// 60 to 80 km/h, faster again after it
    /// </summary>
    [Test]
    public void Traffic_LeavesTheClosedLane_AndPassesSlowly()
    {
        using var sim = new PoliceSimulation(3, Quiet(e => e.AiParams.MaxSpeedKph = 110));
        var (closure, breakdown) = PlaceBreakdown(sim);

        var traffic = new List<AiState>
        {
            sim.AddAi(0, Site - 900, AiDriverType.Normal),
            sim.AddAi(0, Site - 820, AiDriverType.Normal),
            sim.AddAi(1, Site - 1000, AiDriverType.Normal),
            sim.AddAi(2, Site - 950, AiDriverType.Normal),
            sim.AddAi(0, Site - 700, AiDriverType.Normal)
        };
        var passKph = traffic.ToDictionary(t => t, _ => 0f);
        var beforeKph = traffic.ToDictionary(t => t, _ => 0f);
        var inClosedLane = new List<string>();
        sim.Run(150, () =>
        {
            foreach (var t in traffic)
            {
                var p = t.Status.Position;
                if (p.X > Site - 600 && p.X < Site - 450) beforeKph[t] = MathF.Max(beforeKph[t], Kph(t));
                if (p.X > Site - 2 && p.X < Site + closure.LengthMeters + 5)
                {
                    passKph[t] = MathF.Max(passKph[t], Kph(t));
                    if (p.Z < 1.5f) inClosedLane.Add($"{traffic.IndexOf(t)} at x {p.X:0} z {p.Z:0.0}");
                }
            }
            return traffic.All(t => t.Status.Position.X > Site + 300);
        });

        Assert.That(traffic.All(t => t.Status.Position.X > Site + 300), Is.True, "everyone passed");
        Assert.That(inClosedLane, Is.Empty, "nobody in the closed lane beside the closure");
        foreach (var t in traffic)
        {
            Assert.That(beforeKph[t], Is.GreaterThan(88), "fast before the closure");
            Assert.That(passKph[t], Is.InRange(20, 80.5f), "passes at its pass speed or slower (behind a slower one, after waiting for a gap)");
        }
        Assert.That(traffic.Count(t => passKph[t] >= 55), Is.GreaterThanOrEqualTo(3), "most at their pass speed of 60 to 80 km/h");
        Assert.That(breakdown.CurrentSpeed, Is.LessThan(0.3f), "the broken-down car still stands");
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Placed));
    }

    /// <summary>No AI car spawns in the closed lane before the closure</summary>
    [Test]
    public void Traffic_DoesNotSpawnInTheClosedLane()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        PlaceBreakdown(sim);
        var spawned = sim.AddIdleAi(AiDriverType.Normal);
        Assert.That(spawned.CanSpawn(sim.PointAt(0, Site - 150), null, null), Is.False);
        Assert.That(spawned.CanSpawn(sim.PointAt(1, Site - 150), null, null), Is.True);
    }

    // Players -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The notice 500 m before the closure (yellow toast: which lane, what, how far), then +3 pt for passing at 80 km/h or
    /// less without a contact; none faster or after a contact, and never a penalty
    /// </summary>
    [TestCase(75f, false, true)]
    [TestCase(100f, false, false)]
    [TestCase(75f, true, false)]
    public void Player_NoticeAndBonusForPassingSlowly(float kph, bool contact, bool bonus)
    {
        using var sim = new PoliceSimulation(3, Quiet);
        var (closure, _) = PlaceBreakdown(sim);
        var player = sim.AddPlayer(3, Site - 700, kph);
        sim.ActivateHud(player);
        bool touched = false;
        sim.Run(60, () =>
        {
            if (contact && !touched && player.X > Site)
            {
                touched = true;
                sim.Closures.Contact(player.Car, sim.Now);
            }
            return player.X > Site + 200;
        });

        var notices = player.Toasts.Where(t => t.Packet.Kind == HudToastKind.ClosureAhead).Select(t => t.Packet).ToList();
        Assert.That(notices, Has.Count.EqualTo(1));
        Assert.That(notices[0].Value, Is.InRange(490, 500), "about 500 m before");
        Assert.That(notices[0].Rank, Is.EqualTo((int)ClosureKind.Breakdown));
        Assert.That(notices[0].Flags & HudToastFlags.Right, Is.EqualTo(HudToastFlags.None), "the left lane is closed");

        var passed = player.Toasts.Where(t => t.Packet.Kind == HudToastKind.ClosurePassed).Select(t => t.Packet).ToList();
        Assert.That(passed, Has.Count.EqualTo(bonus ? 1 : 0));
        if (bonus) Assert.That((passed[0].Points, passed[0].Speed), Is.EqualTo((3, (ushort)80)), "the points and the speed it may be");
        Assert.That(player.Toasts.Count, Is.EqualTo(bonus ? 2 : 1), "nothing else, no penalty");
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Placed));
    }

    [Test]
    public void Player_NoticeNamesTheRightLane()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        var (closure, car) = PlaceBreakdown(sim, lane: 2);
        Assert.That(closure.Right, Is.True);
        sim.Run(10);
        Assert.That(car.Status.Position.Z, Is.EqualTo(6 + sim.Configuration.Extra.Driving.Closures.ShoulderMeters).Within(0.25), "towards the right edge");

        var player = sim.AddPlayer(0, Site - 700, 80);
        sim.ActivateHud(player);
        sim.Run(20, () => player.Toasts.Count > 0);
        var notice = player.Toasts.Single().Packet;
        Assert.That(notice.Kind, Is.EqualTo(HudToastKind.ClosureAhead));
        Assert.That(notice.Flags & HudToastFlags.Right, Is.EqualTo(HudToastFlags.Right));
        Assert.That(sim.Driving.Messages.ClosureAhead(true, ClosureKind.Breakdown, 500), Does.Contain("右車線"));
    }

    // The end ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Time is up, but a player stands within EndAwayMeters: the closure waits. Once the player is away the car switches its
    /// hazards off, indicates towards the open lane, drives off and is traffic again; the closure is gone
    /// </summary>
    [Test]
    public void End_WaitsUntilNoPlayerIsNear_ThenDrivesOff()
    {
        using var sim = new PoliceSimulation(3, Quiet(e => e.Driving.Closures.BreakdownMinMinutes = e.Driving.Closures.BreakdownMaxMinutes = 0.5f));
        var (closure, car) = PlaceBreakdown(sim);
        var player = sim.AddPlayer(6, Site + 100, 0);
        sim.Run(60);
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Placed), "a player within 200 m: not under the eyes of a player");
        Assert.That(car.CurrentSpeed, Is.LessThan(0.3f));

        player.Place(6, Site + 400);
        sim.Run(2, () => closure.Phase == ClosurePhase.Leaving);
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Leaving));
        sim.Run(1);
        Assert.That(Hazards(car), Is.False, "hazards off");
        Assert.That(car.Status.StatusFlag & CarStatusFlags.IndicateRight, Is.EqualTo(CarStatusFlags.IndicateRight), "indicating towards the open lane");
        Assert.That(car.CurrentSpeed, Is.LessThan(0.3f), "indicates before it moves");
        Assert.That(sim.Closures.IsClosedLane(sim.PointAt(0, Site - 200)), Is.False, "the lane is open again");

        sim.Run(40, () => sim.Closures.Closures.Count == 0);
        Assert.That(sim.Closures.Closures, Is.Empty, "the closure is over");
        Assert.That(car.Closure, Is.Null);
        Assert.That(car.IsOnDuty, Is.False, "traffic again");
        Assert.That(car.CurrentSpeed, Is.GreaterThan(30 / 3.6f));
    }

    [Test]
    public void End_WaitsAtMostEndMaxWait()
    {
        using var sim = new PoliceSimulation(3, Quiet(e =>
        {
            e.Driving.Closures.BreakdownMinMinutes = e.Driving.Closures.BreakdownMaxMinutes = 0.5f;
            e.Driving.Closures.EndMaxWaitMinutes = 1;
        }));
        var (closure, _) = PlaceBreakdown(sim);
        long placedAt = closure.PlacedAt;
        sim.AddPlayer(6, Site + 50, 0);
        sim.Run(180, () => closure.Phase != ClosurePhase.Placed);
        Assert.That(closure.Phase, Is.Not.EqualTo(ClosurePhase.Placed));
        Assert.That(closure.EndedAt - placedAt, Is.InRange(90_000, 91_000), "30 s and at most 60 s more");
    }

    /// <summary>A car of a closure taken by something else (despawned): the closure is given up, its lane open</summary>
    [Test]
    public void End_WhenTheCarIsGone()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        var (closure, car) = PlaceBreakdown(sim);
        car.Despawn();
        sim.Run(1);
        Assert.That(sim.Closures.Closures, Is.Empty);
        Assert.That(sim.Closures.IsClosedLane(sim.PointAt(0, Site - 200)), Is.False);
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Done));
    }

    // Roadworks --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Work vehicles (slots tagged work) come and stop in the lane with their hazards on; the cones go from the outer edge of
    /// the lane to its lane line before them and along the line past them, the arrow board in the middle of the lane in
    /// front of them; the cone packet carries them once the vehicles stand
    /// </summary>
    [Test]
    public void Roadworks_WorkVehicles_ConesAndArrowBoard()
    {
        using var sim = new PoliceSimulation(3, Quiet);
        var first = sim.AddIdleAi(AiDriverType.Work);
        var second = sim.AddIdleAi(AiDriverType.Work);
        sim.AddIdleAi(AiDriverType.Normal);
        var closure = sim.Closures.TryStart(ClosureKind.Roadworks, sim.PointAt(0, Site), sim.Now, out var why)!;
        Assert.That(why, Is.Null);
        var vehicles = closure.Cars.Select(c => c.State!).ToList();
        Assert.That(vehicles, Has.Count.InRange(1, 2));
        Assert.That(vehicles.All(v => v == first || v == second), Is.True, "work slots only");
        Assert.That(closure.LengthMeters, Is.EqualTo(8 + (vehicles.Count - 1) * 16));
        Assert.That(ClosureHud.Packet(closure, sim.Now, true).Count, Is.EqualTo(0), "no cones before the vehicles stand");

        sim.RunClosures = true;
        sim.Run(120, () => closure.Phase == ClosurePhase.Placed);
        Assert.That(closure.Phase, Is.EqualTo(ClosurePhase.Placed));
        sim.Run(5);
        foreach (var v in vehicles)
        {
            Assert.That(v.CurrentSpeed, Is.LessThan(0.3f));
            Assert.That(Hazards(v), Is.True);
            Assert.That(v.Status.Position.Z, Is.EqualTo(0).Within(0.2), "in the middle of the lane");
            Assert.That(v.IsOnDuty, Is.True);
        }
        Assert.That(vehicles[0].Status.Position.X, Is.EqualTo(Site + 4).Within(3.5));

        var cones = closure.Cones;
        Assert.That(cones, Has.Length.EqualTo(ClosureConesPacket.MaxCones));
        for (int i = 1; i < cones.Length; i++) Assert.That(cones[i].X, Is.GreaterThan(cones[i - 1].X), "upstream first");
        Assert.That(cones[0].X, Is.EqualTo(Site - 55).Within(1));
        Assert.That(cones[0].Z, Is.EqualTo(-1.2f).Within(0.05), "the outer edge of the lane");
        Assert.That(cones[4].Z, Is.EqualTo(1.2f).Within(0.05), "the lane line");
        Assert.That(cones[^1].Z, Is.EqualTo(1.2f).Within(0.05));
        Assert.That(cones[^1].X, Is.EqualTo(Site + closure.LengthMeters + 5).Within(1), "past the vehicles");
        Assert.That(Vector3.Distance(closure.Arrow, new Vector3(Site - 10, 0, 0)), Is.LessThan(0.5f), "the arrow board in the middle of the lane");

        var packet = ClosureHud.Packet(closure, sim.Now, true);
        Assert.That(packet.Count, Is.EqualTo(12));
        Assert.That(packet.Id, Is.EqualTo((byte)closure.Id));
        Assert.That(packet.Cones, Is.EqualTo(cones));
        Assert.That(packet.Age, Is.InRange(50, 51), "tenths of a second since the vehicles stand");
        Assert.That(ClosureHud.Packet(closure, sim.Now, false).Count, Is.EqualTo(0), "removes the cones");
    }

    /// <summary>Two states of one slot driving close together: the slot would remove one, so a closure takes one car per slot</summary>
    [Test]
    public void Roadworks_OneVehiclePerSlot()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            using var sim = new PoliceSimulation(3, Quiet);
            sim.AddIdleAi(AiDriverType.Work, states: 2);
            var closure = sim.Closures.TryStart(ClosureKind.Roadworks, sim.PointAt(0, Site), sim.Now, out var why);
            Assert.That(why, Is.Null);
            Assert.That(closure!.Cars, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void Settings_TurnTheClosuresOff()
    {
        using var off = new PoliceSimulation(3, Quiet(e => e.Driving.Closures.Enabled = false));
        Assert.That(off.Closures.Enabled, Is.False);
        using var twoWay = new PoliceSimulation(3, Quiet(e => e.AiParams.TwoWayTraffic = true));
        Assert.That(twoWay.Closures.Enabled, Is.False, "not with two-way traffic");
        using var on = new PoliceSimulation(3, Quiet);
        Assert.That(on.Closures.Enabled, Is.True);
    }
}
