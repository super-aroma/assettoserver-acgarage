using System.Text.Json;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Tests;

/// <summary>
/// Traffic scenarios on a straight road with the real AI code (AiSimulation), checked through the AI trace events.
/// Lane 0 is the slow lane (keep left), the highest lane the passing lane.
/// </summary>
public class AiTrafficScenarioTests
{
    private static float Kmh(float metersPerSecond) => metersPerSecond * 3.6f;

    private static string Type(JsonElement e) => e.GetProperty("e").GetString()!;
    private static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();
    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static long Time(JsonElement e) => e.GetProperty("t").GetInt64();

    private static string Events(AiSimulation sim, AiState state) =>
        string.Join("\n", sim.Events.Where(e => e.TryGetProperty("id", out var id) && id.GetInt32() == state.TraceId && Type(e) != "spawn"));

    /// <summary>
    /// A Sunday driver far below the speed of the passing lane, three cars queued behind it, a slow lane with traffic that
    /// is faster than the Sunday driver, and a player coming up from behind.
    /// </summary>
    private static (AiSimulation Sim, AiState Sunday, AiState[] Queue, SimPlayer Player) SundayQueue()
    {
        var sim = new AiSimulation(2, extra => extra.AiParams.DriverTypes.Sunday.SpeedOffsetKph = -25);
        var sunday = sim.AddAi(1, 700, AiDriverType.Sunday);
        AiState[] queue = [sim.AddAi(1, 670, AiDriverType.Normal), sim.AddAi(1, 645, AiDriverType.Normal), sim.AddAi(1, 620, AiDriverType.Normal)];
        for (float x = 450; x < 1500; x += 90) sim.AddAi(0, x, AiDriverType.Reserved);
        var player = sim.AddPlayer(1, 450, 120);
        return (sim, sunday, queue, player);
    }

    [Test]
    public void SundayQueue_TheCarsBehindItGetPastOrMakeWay_TheSundayDriverStaysSlow()
    {
        var (sim, sunday, queue, player) = SundayQueue();
        using var _ = sim;

        // Before, a car right behind the Sunday driver only moved over after about 40 s: no lane let it pass, and a gap
        // closing during the indicator time cancelled the lane change. Measured now: all out of the queue in 4 to 38 s
        var queuedUntil = queue.ToDictionary(q => q, _ => -1L);
        sim.Run(45, () =>
        {
            foreach (var car in queue)
            {
                bool queued = sim.LaneOf(car) == sim.LaneOf(sunday) && car.Status.Position.X < sunday.Status.Position.X;
                if (!queued && queuedUntil[car] < 0) queuedUntil[car] = sim.Now;
            }
        });

        foreach (var car in queue)
        {
            Assert.That(queuedUntil[car], Is.GreaterThan(0), $"ai{car.TraceId} still queued behind the Sunday driver after 45 s:\n{Events(sim, car)}");
            // no lane changes back and forth
            var changes = sim.EventsOf("lc_start", car).Select(Time).ToList();
            Assert.That(changes.Count, Is.LessThanOrEqualTo(3), Events(sim, car));
            for (int i = 1; i < changes.Count; i++)
                Assert.That(changes[i] - changes[i - 1], Is.GreaterThan(5000), Events(sim, car));
        }

        Assert.That(Kmh(sunday.MaxSpeed), Is.LessThan(75), "the Sunday driver only speeds up a little when pressed");
        Assert.That(sim.LaneOf(sunday), Is.EqualTo(1), "and moves over only after a horn or flash");
        Assert.That(sim.Contacts, Is.Empty);
        Assert.That(player.X, Is.GreaterThan(1100), "the player came up behind the queue");
    }

    [Test]
    public void SundayQueue_ACarPressedByThePlayer_SlipsInBehindAFasterCar()
    {
        // the slow lane is busy at the speed the cars in it want: the car right behind the Sunday driver finds a gap only
        // behind a car passing it, the player presses it from behind
        using var sim = new AiSimulation(2, extra =>
        {
            extra.AiParams.DriverTypes.Sunday.SpeedOffsetKph = -25;
            // the queued car doesn't pass on the slow side by itself: only yielding moves it over
            extra.AiParams.DriverTypes.PassOnSlowSide = false;
        });
        var sunday = sim.AddAi(1, 600, AiDriverType.Sunday);
        var queued = sim.AddAi(1, 575, AiDriverType.Normal);
        for (float x = 380; x < 1000; x += 32) sim.AddAi(0, x, AiDriverType.Reserved);
        // a player that wants to go much faster, right behind the queue
        var player = sim.AddPlayer(1, 540, 70);
        player.DesiredSpeed = 110 / 3.6f;

        sim.Run(30);

        var yieldStart = sim.EventsOf("yield_start", queued).FirstOrDefault();
        Assert.That(yieldStart.ValueKind, Is.EqualTo(JsonValueKind.Object), Events(sim, queued));
        var moved = sim.EventsOf("lc_start", queued).FirstOrDefault(e => Int(e, "dir") == -1);
        Assert.That(moved.ValueKind, Is.EqualTo(JsonValueKind.Object), $"never moved over:\n{Events(sim, queued)}");
        Assert.That((Time(moved) - Time(yieldStart)) / 1000.0, Is.LessThan(15), Events(sim, queued));
        Assert.That(sim.Contacts, Is.Empty);
        Assert.That(sim.LaneOf(sunday), Is.EqualTo(1));
        Assert.That(player.Speed, Is.GreaterThan(0));
    }

    /// <summary>A Jerk coming up behind a player in the passing lane; Reserved cars in the slow lane every <paramref name="slowLaneSpacing"/> m</summary>
    private static (AiSimulation Sim, AiState Jerk, SimPlayer Player) JerkBehindPlayer(int lanes, float slowLaneSpacing, Action<TailgatingParams>? tailgating = null)
    {
        var sim = new AiSimulation(lanes, extra => tailgating?.Invoke(extra.AiParams.DriverTypes.Tailgating));
        for (float x = 300; x < 3000; x += slowLaneSpacing) sim.AddAi(0, x, AiDriverType.Reserved);
        var player = sim.AddPlayer(lanes - 1, 500, 92);
        player.WobbleAmplitude = 2 / 3.6f;
        var jerk = sim.AddAi(lanes - 1, 380, AiDriverType.Jerk);
        return (sim, jerk, player);
    }

    [Test]
    public void Jerk_ClosesInFast_Tailgates_PassesOnTheSlowSide_CutsBackIn_BrakeChecks()
    {
        var (sim, jerk, player) = JerkBehindPlayer(3, 90, t => (t.ShowChance, t.SqueezeShare) = (1, 0));
        using var _ = sim;

        bool lightBrakingFarBehind = false, brakeChecked = false;
        float firstFollowGap = float.NaN;
        sim.Run(50, () =>
        {
            float gap = player.X - jerk.Status.Position.X - 4.5f;
            bool behindInLane = sim.LaneOf(jerk) == sim.LaneOf(player.Car.Status.Position) && gap > 0;
            // closing in: no braking at all while still far behind
            if (behindInLane && gap > 30 && jerk.Acceleration < -0.05f) lightBrakingFarBehind = true;
            if (behindInLane && jerk.TraceReason == AiTraceReason.FollowPlayer && float.IsNaN(firstFollowGap)) firstFollowGap = gap;
            brakeChecked |= jerk.IsBrakeChecking;
        });

        string events = Events(sim, jerk);
        Assert.That(lightBrakingFarBehind, Is.False, "the jerk braked early, far behind the player");
        Assert.That(firstFollowGap, Is.LessThan(30), "it starts braking close behind");

        var signal = sim.EventsOf("jerk_signal", jerk).First(e => Int(e, "pl") == player.Car.SessionId);
        var pass = sim.EventsOf("jerk_pass", jerk).Single();
        Assert.That(Int(pass, "pl"), Is.EqualTo(player.Car.SessionId), events);
        Assert.That(Str(pass, "show"), Is.EqualTo("brake"));
        Assert.That(Time(pass), Is.GreaterThan(Time(signal)), "flashes first, passes after");

        var undertake = sim.EventsOf("lc_start", jerk).First(e => Time(e) == Time(pass));
        Assert.That(Int(undertake, "dir"), Is.EqualTo(-1), "on the slow side");
        Assert.That(Int(undertake, "force"), Is.EqualTo(1));

        var cutIn = sim.EventsOf("lc_start", jerk).Single(e => Int(e, "cut") == 1);
        Assert.That(Int(cutIn, "dir"), Is.EqualTo(1));
        Assert.That(Int(cutIn, "fpl"), Is.EqualTo(player.Car.SessionId), "right in front of the player");
        Assert.That(Int(cutIn, "force"), Is.EqualTo(1));
        Assert.That((Time(cutIn) - Time(pass)) / 1000.0, Is.LessThan(15), "back in right after passing");

        var show = sim.EventsOf("jerk_show", jerk).Single();
        Assert.That(Str(show, "kind"), Is.EqualTo("brake"));
        Assert.That(brakeChecked, Is.True);
        Assert.That(Str(sim.EventsOf("jerk_pass_end", jerk).Single(), "why"), Is.EqualTo("done"));

        Assert.That(sim.LaneOf(jerk), Is.EqualTo(sim.LaneOf(player.Car.Status.Position)));
        Assert.That(jerk.Status.Position.X, Is.GreaterThan(player.X), "ahead of the player");
        Assert.That(sim.Contacts, Is.Empty);
    }

    [TestCase(3, 90)]
    [TestCase(2, 250)]
    public void Jerk_PassesOnTheSlowSide_FlatOut(int lanes, float slowLaneSpacing)
    {
        var (sim, jerk, player) = JerkBehindPlayer(lanes, slowLaneSpacing);
        using var _ = sim;
        var tailgating = sim.AiParams.DriverTypes.Tailgating;
        float carAcceleration = sim.AiParams.DefaultAcceleration;

        var samples = new List<(long Time, float Acceleration, float Advantage, byte Gas)>();
        sim.Run(50, () => samples.Add((sim.Now, jerk.Acceleration, jerk.CurrentSpeed - player.Speed, jerk.Status.Gas)));

        string events = Events(sim, jerk);
        long passAt = Time(sim.EventsOf("jerk_pass", jerk).Single());
        long cutInAt = Time(sim.EventsOf("lc_start", jerk).Single(e => Int(e, "cut") == 1));
        long endAt = Time(sim.EventsOf("jerk_pass_end", jerk).Single());
        var passing = samples.Where(s => s.Time >= passAt && s.Time < cutInAt).ToList();

        // Its own acceleration before and after, PassAccelerationMs2 from moving out until it has cut back in
        Assert.That(samples.Where(s => s.Time < passAt).Max(s => s.Acceleration), Is.LessThanOrEqualTo(carAcceleration + 0.001f), events);
        Assert.That(samples.Where(s => s.Time > endAt).Max(s => s.Acceleration), Is.LessThanOrEqualTo(carAcceleration + 0.001f));
        Assert.That(passing.Max(s => s.Acceleration), Is.InRange(tailgating.PassAccelerationMs2 - 0.05f, tailgating.PassAccelerationMs2 + 0.001f), events);
        Assert.That(passing.Count(s => s.Acceleration >= tailgating.PassAccelerationMs2 - 0.05f), Is.GreaterThanOrEqualTo(10), "flat out for a second or more");
        Assert.That(Kmh(passing.Max(s => s.Advantage)), Is.GreaterThan(tailgating.PassSpeedKph - 3), "up to PassSpeedKph faster than the player");
        Assert.That(passing.Max(s => s.Gas), Is.GreaterThanOrEqualTo(250), "full throttle");
        Assert.That(sim.Contacts, Is.Empty);
    }

    [Test]
    public void Jerk_Squeeze_KeepsItsDistanceToTheSide()
    {
        var (sim, jerk, player) = JerkBehindPlayer(3, 90, t => (t.ShowChance, t.SqueezeShare) = (1, 1));
        using var _ = sim;

        float minClearance = float.MaxValue, maxDrift = 0;
        sim.Run(50, () =>
        {
            var d = player.Car.Status.Position - jerk.Status.Position;
            // side by side: the space between the bodies (1.8 m wide)
            if (MathF.Abs(d.X) < 4.5f) minClearance = MathF.Min(minClearance, MathF.Abs(d.Z) - 1.8f);
            if (jerk.TraceLaneChange == 0) maxDrift = MathF.Max(maxDrift, MathF.Abs(jerk.Status.Position.Z - 3 * sim.LaneOf(jerk)));
        });

        string events = Events(sim, jerk);
        var show = sim.EventsOf("jerk_show", jerk).Single();
        Assert.That(Str(show, "kind"), Is.EqualTo("squeeze"), events);
        Assert.That(maxDrift, Is.GreaterThan(0.4f), "it really moved towards the player");
        Assert.That(minClearance, Is.GreaterThanOrEqualTo(0.6f - 0.05f), "at least SqueezeMinClearanceMeters to the side");
        Assert.That(sim.EventsOf("lc_start", jerk).Count(e => Int(e, "cut") == 1), Is.EqualTo(1), "and cuts back in after it");
        Assert.That(sim.Contacts, Is.Empty);
    }

    [Test]
    public void Jerk_NoShowAgainstAPolicePlayer()
    {
        var (sim, jerk, player) = JerkBehindPlayer(3, 90, t => (t.ShowChance, t.SqueezeShare) = (1, 0));
        using var _ = sim;
        player.Car.IsPoliceSlot = true;

        sim.Run(50);

        var pass = sim.EventsOf("jerk_pass", jerk).Single();
        Assert.That(Str(pass, "show"), Is.EqualTo("none"), Events(sim, jerk));
        Assert.That(sim.EventsOf("jerk_show", jerk), Is.Empty);
        Assert.That(sim.EventsOf("lc_start", jerk).Count(e => Int(e, "cut") == 1), Is.EqualTo(1), "it still cuts back in");
        Assert.That(sim.Contacts, Is.Empty);
    }

    [Test]
    public void Jerk_NoShowAgainstAnAiCar()
    {
        using var sim = new AiSimulation(3, extra =>
        {
            var types = extra.AiParams.DriverTypes;
            (types.Tailgating.ShowChance, types.Tailgating.SqueezeShare) = (1, 0);
            // a slow car that keeps to the passing lane and never moves over
            (types.Normal.SpeedOffsetKph, types.Normal.LaneBiasMs2, types.Normal.Yields) = (-8, -3, false);
        });
        var slow = sim.AddAi(2, 520, AiDriverType.Normal);
        var jerk = sim.AddAi(2, 380, AiDriverType.Jerk);
        sim.AddPlayer(0, 450, 80);

        sim.Run(50);

        // it passes the AI car any way it likes (also simply on the slow side), but never with a show
        Assert.That(jerk.Status.Position.X, Is.GreaterThan(slow.Status.Position.X), Events(sim, jerk));
        Assert.That(sim.EventsOf("jerk_pass", jerk).Select(e => Str(e, "show")), Has.All.EqualTo("none"));
        Assert.That(sim.EventsOf("jerk_show", jerk), Is.Empty);
        Assert.That(sim.Contacts, Is.Empty);
    }

    [Test]
    public void Jerk_WeakBrakes_ClosesInWithoutRunningIntoTheLeader()
    {
        // Brakes much weaker than CloseInDecelerationMs2 and a big speed difference: it must start braking early enough for its own brakes (it rear-ended the leader before)
        using var sim = new AiSimulation(1, extra =>
        {
            extra.AiParams.DefaultDeceleration = 1.5f;
            var types = extra.AiParams.DriverTypes;
            (types.Normal.SpeedOffsetKph, types.Normal.Yields) = (-60, false);
        });
        var slow = sim.AddAi(0, 900, AiDriverType.Normal);
        var jerk = sim.AddAi(0, 300, AiDriverType.Jerk);

        float minGap = float.MaxValue;
        for (int i = 0; i < 60; i++)
        {
            sim.Run(0.5f);
            minGap = MathF.Min(minGap, slow.Status.Position.X - jerk.Status.Position.X);
        }

        Assert.That(sim.Contacts, Is.Empty, Events(sim, jerk));
        Assert.That(minGap, Is.GreaterThan(5), "it keeps a gap to the slow car");
    }

    [Test]
    public void Jerk_TwoLanes_PassesOnlyWithRoomInTheSlowLane()
    {
        // slow lane traffic every 90 m: no room to get past the player, the jerk keeps tailgating instead of getting stuck
        var (dense, denseJerk, densePlayer) = JerkBehindPlayer(2, 90);
        using (dense)
        {
            dense.Run(50);
            Assert.That(dense.EventsOf("jerk_pass", denseJerk), Is.Empty, Events(dense, denseJerk));
            Assert.That(dense.EventsOf("lc_start", denseJerk).Where(e => Int(e, "dir") == -1), Is.Empty, "no lane change into the slow lane at all");
            Assert.That(dense.EventsOf("jerk_signal", denseJerk).Count(), Is.GreaterThan(3), "flashing and honking");
            Assert.That(dense.LaneOf(denseJerk), Is.EqualTo(1));
            Assert.That(densePlayer.X - denseJerk.Status.Position.X - 4.5f, Is.LessThan(15), "right behind the player");
            Assert.That(dense.Contacts, Is.Empty);
        }

        // every 250 m: it passes and cuts back in
        var (sparse, jerk, player) = JerkBehindPlayer(2, 250);
        using (sparse)
        {
            sparse.Run(50);
            Assert.That(sparse.EventsOf("jerk_pass", jerk).Count(), Is.EqualTo(1), Events(sparse, jerk));
            Assert.That(sparse.EventsOf("lc_start", jerk).Count(e => Int(e, "cut") == 1), Is.EqualTo(1), Events(sparse, jerk));
            Assert.That(jerk.Status.Position.X, Is.GreaterThan(player.X));
            Assert.That(sparse.Contacts, Is.Empty);
        }
    }
}
