using System.Globalization;
using AiTraceReport;

namespace AssettoServer.Tests;

public class AiTraceReportTests
{
    private static string Header(float rightLaneOffsetKph = 10, string followingModel = "1", bool withYield = true) =>
        "{\"e\":\"header\",\"format\":1,\"serverTimeMs\":0,\"track\":\"srp\",\"layout\":\"main\",\"aiParams\":{"
        + $"\"RightLaneOffsetKph\":{rightLaneOffsetKph.ToString(CultureInfo.InvariantCulture)},\"FollowingModel\":{followingModel},\"LaneChanges\":{{\"Enabled\":true}}"
        + (withYield ? ",\"YieldToPlayers\":{\"Enabled\":true,\"SpeedBoostPercent\":0.08}" : "")
        + "}}";

    private static string Event(long t, string type, int id, string fields = "") =>
        $"{{\"t\":{t},\"e\":\"{type}\",\"id\":{id},\"s\":{id + 10},\"sc\":1{(fields.Length > 0 ? "," + fields : "")}}}";

    private static string Spawn(long t, int id, float normalSpeed = 25) =>
        Event(t, "spawn", id, $"\"pt\":100,\"v\":20,\"v0\":{normalSpeed.ToString(CultureInfo.InvariantCulture)},\"slow\":0,\"aggr\":0");

    private static string YieldStart(long t, int id) => Event(t, "yield_start", id, "\"pt\":120,\"v\":25,\"pl\":0,\"gap\":15.5,\"pv\":26");

    private static string LaneChangeStart(long t, int id, int direction, int followerPlayer = -1, float followerGap = 30, float followerAcceleration = 0) =>
        Event(t, "lc_start", id, $"\"dir\":{direction},\"pt\":130,\"to\":5130,\"fpl\":{followerPlayer},\"fgap\":{followerGap.ToString(CultureInfo.InvariantCulture)},\"fa\":{followerAcceleration.ToString(CultureInfo.InvariantCulture)},\"ga\":0");

    private static string LaneChangeEnd(long t, int id, bool aborted = false) => Event(t, "lc_end", id, $"\"pt\":5200,\"ms\":3000,\"aborted\":{(aborted ? 1 : 0)}");

    /// <summary>Snapshot with one row per AI car (27 columns as written by AiTrace) and one player</summary>
    private static string Snapshot(long t, params (int Id, float MaxSpeed)[] cars)
    {
        var rows = cars.Select(c => $"[{c.Id},{c.Id + 10},1,140,0,2,0,0,0,0,25,25,{c.MaxSpeed.ToString(CultureInfo.InvariantCulture)},0,0,-1,-1,-1,0,0,0,-1,0,0,3,3000,0.5]");
        return $"{{\"t\":{t},\"ai\":[{string.Join(",", rows)}],\"pl\":[[0,0,0,0,0,25,100,1,0,2,0,0,0,3,3000,0.5,0,0]]}}";
    }

    private static TraceAnalyzer Analyze(params string[] lines)
    {
        var trace = new TraceAnalyzer();
        foreach (var line in lines) trace.ProcessLine(line);
        trace.Finish();
        return trace;
    }

    private static string ReportText(TraceAnalyzer trace)
    {
        var writer = new StringWriter();
        Report.Write(trace, writer, "test.jsonl", 10);
        return writer.ToString();
    }

    [Test]
    public void MovedOver_BackToPassingLane_BoostOutsideYielding()
    {
        var trace = Analyze(
            Header(),
            Spawn(0, 1),
            Snapshot(500, (1, 25)),
            YieldStart(1000, 1),
            Snapshot(1200, (1, 27)),
            Event(1500, "lc_signal", 1, "\"dir\":-1"),
            LaneChangeStart(2500, 1, -1),
            LaneChangeEnd(5500, 1),
            Event(6000, "yield_end", 1),
            LaneChangeStart(10000, 1, 1),
            Snapshot(11000, (1, 27)),
            Snapshot(11200, (1, 27)));

        Assert.That(trace.Players, Is.EqualTo(1));
        Assert.That(trace.SpawnedCars, Is.EqualTo(1));
        Assert.That(trace.Episodes, Has.Count.EqualTo(1));
        var episode = trace.Episodes[0];
        Assert.That(episode.Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.MovedOver));
        Assert.That(episode.SecondsToMove, Is.EqualTo(1.5).Within(1e-9));
        Assert.That(episode.Seconds, Is.EqualTo(5.0).Within(1e-9));
        Assert.That(episode.EndReason, Is.EqualTo("yield_end"));
        Assert.That(episode.Player, Is.EqualTo(0));
        Assert.That(episode.Slot, Is.EqualTo(11));
        Assert.That(episode.BoostSeen, Is.True);

        Assert.That(trace.BackToPassingLanes, Has.Count.EqualTo(1));
        Assert.That(trace.BackToPassingLanes[0].SecondsAfterMoveOver, Is.EqualTo(4.5).Within(1e-9));

        // Reported once per car, every snapshot counted
        Assert.That(trace.BoostsOutsideYielding, Has.Count.EqualTo(1));
        Assert.That(trace.BoostOutsideYieldingSnapshots, Is.EqualTo(2));

        string report = ReportText(trace);
        Assert.That(report, Does.Contain("moved over to the slow lane            1  (100%)"));
        Assert.That(report, Does.Contain("Back towards the passing lane within 20 s after moving over: 1 of 1"));
        Assert.That(report, Does.Contain("1 AI cars were above their normal speed outside yielding"));
    }

    [Test]
    public void IndicatedOnly_EndsByDespawn()
    {
        var trace = Analyze(
            Header(),
            Spawn(0, 2),
            YieldStart(1000, 2),
            Event(1500, "lc_signal", 2, "\"dir\":-1"),
            Event(2300, "lc_cancel", 2, "\"dir\":-1,\"pt\":125,\"why\":\"follower_gap\""),
            Event(4000, "despawn", 2, "\"why\":\"radius\",\"pt\":200,\"v\":25"));

        var episode = trace.Episodes.Single();
        Assert.That(episode.Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.SignalOnly));
        Assert.That(episode.EndReason, Is.EqualTo("despawn"));
        Assert.That(episode.Cancels, Is.EqualTo(new[] { "follower_gap" }));
        Assert.That(ReportText(trace), Does.Contain("lane changes cancelled after indicating: follower_gap 1"));
    }

    [Test]
    public void SignalAwayFromSlowLane_DoesNotCount()
    {
        var trace = Analyze(Header(), Spawn(0, 2), YieldStart(1000, 2), Event(1500, "lc_signal", 2, "\"dir\":1"), LaneChangeStart(2500, 2, 1));

        var episode = trace.Episodes.Single();
        Assert.That(episode.Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.NoLaneChange));
        Assert.That(episode.MovesAway, Is.EqualTo(1));
        Assert.That(episode.End, Is.Null);
        Assert.That(episode.EndReason, Is.EqualTo("open"));
    }

    [Test]
    public void SlowLaneOnTheRight_WhenRightLaneOffsetIsNegative()
    {
        var trace = Analyze(Header(rightLaneOffsetKph: -10), Spawn(0, 1), YieldStart(1000, 1), LaneChangeStart(2000, 1, 1), LaneChangeEnd(5000, 1));

        Assert.That(trace.SlowLaneDirection, Is.EqualTo(1));
        Assert.That(trace.Episodes.Single().Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.MovedOver));
    }

    [Test]
    public void LaneChangeFinishingAfterYieldEnd_CountsAsMovedOver()
    {
        var trace = Analyze(Header(), Spawn(0, 1), YieldStart(1000, 1), LaneChangeStart(2000, 1, -1), Event(3000, "yield_end", 1), LaneChangeEnd(5000, 1));

        Assert.That(trace.Episodes.Single().Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.MovedOver));
    }

    [Test]
    public void AbortedLaneChange_IsNotMovedOver_AndNotFollowedByBackCheck()
    {
        var trace = Analyze(Header(), Spawn(0, 1), YieldStart(1000, 1), LaneChangeStart(2000, 1, -1), LaneChangeEnd(4000, 1, aborted: true),
            Event(5000, "yield_end", 1), LaneChangeStart(8000, 1, 1));

        Assert.That(trace.Episodes.Single().Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.MoveNotFinished));
        Assert.That(trace.BackToPassingLanes, Is.Empty);
    }

    [Test]
    public void BackToPassingLane_OutsideWindow_IsNotListed()
    {
        var trace = Analyze(Header(), Spawn(0, 1), YieldStart(1000, 1), LaneChangeStart(2000, 1, -1), LaneChangeEnd(5000, 1),
            Event(6000, "yield_end", 1), LaneChangeStart(26000, 1, 1));

        Assert.That(trace.BackToPassingLanes, Is.Empty);
    }

    [Test]
    public void Respawn_ResetsTheCar()
    {
        var trace = Analyze(Header(), Spawn(0, 1), YieldStart(1000, 1), LaneChangeStart(2000, 1, -1), LaneChangeEnd(5000, 1),
            Spawn(6000, 1, normalSpeed: 30), LaneChangeStart(7000, 1, 1), Snapshot(7500, (1, 30)));

        Assert.That(trace.Episodes.Single().EndReason, Is.EqualTo("respawn"));
        Assert.That(trace.BackToPassingLanes, Is.Empty);
        Assert.That(trace.BoostsOutsideYielding, Is.Empty);
    }

    [Test]
    public void LaneChangeInFrontOfPlayer_HardBrakingIsListed()
    {
        var trace = Analyze(Header(), Spawn(0, 3),
            LaneChangeStart(1000, 3, 1, followerPlayer: 0, followerGap: 5, followerAcceleration: -2.5f),
            LaneChangeStart(9000, 3, -1, followerPlayer: 0, followerGap: 40, followerAcceleration: -0.2f),
            LaneChangeStart(19000, 3, 1));

        Assert.That(trace.LaneChanges, Has.Count.EqualTo(3));
        Assert.That(trace.LaneChanges.Count(l => l.FollowerPlayer >= 0), Is.EqualTo(2));
        string report = ReportText(trace);
        Assert.That(report, Does.Contain("with a player as the new car behind: 2, while yielding 0"));
        Assert.That(report, Does.Contain("brake harder than 1.5 m/s^2: 1, while yielding 0"));
        Assert.That(report, Does.Contain("braking 2.5 m/s^2"));
    }

    [Test]
    public void VanillaModel_SkipsBoostCheck()
    {
        var trace = Analyze(Header(followingModel: "0"), Spawn(0, 1), Snapshot(500, (1, 40)));

        Assert.That(trace.AccModel, Is.False);
        Assert.That(trace.BoostsOutsideYielding, Is.Empty);
        Assert.That(ReportText(trace), Does.Contain("not checked (FollowingModel is not Acc)"));
    }

    [Test]
    public void FollowingModelAsString_IsRead()
    {
        Assert.That(Analyze(Header(followingModel: "\"Acc\"")).AccModel, Is.True);
        Assert.That(Analyze(Header(followingModel: "\"Vanilla\"")).AccModel, Is.False);
    }

    [Test]
    public void TraceWithoutYielding_IsReported()
    {
        var trace = Analyze(Header(withYield: false));

        Assert.That(trace.YieldFeaturePresent, Is.False);
        Assert.That(ReportText(trace), Does.Contain("server without yielding to players"));
    }

    [Test]
    public void DriverTypes_AreCountedPerType()
    {
        const string header = "{\"e\":\"header\",\"format\":1,\"serverTimeMs\":0,\"track\":\"srp\",\"layout\":\"main\",\"aiParams\":{"
                              + "\"RightLaneOffsetKph\":10,\"FollowingModel\":1,\"LaneChanges\":{\"Enabled\":true},"
                              + "\"YieldToPlayers\":{\"Enabled\":true,\"SpeedBoostPercent\":0.08,\"BoostKph\":40,\"BoostKphPerSecond\":2,\"MaxSpeedKph\":140},"
                              + "\"DriverTypes\":{\"Enabled\":true}}}";
        string Spawn(long t, int id, string type) => Event(t, "spawn", id, $"\"pt\":100,\"v\":20,\"v0\":25,\"dt\":\"{type}\"");
        string Change(long t, int id, int direction, string type, float held, int cut = 0) =>
            Event(t, "lc_start", id, $"\"dir\":{direction},\"pt\":130,\"to\":5130,\"fpl\":-1,\"fgap\":30,\"fa\":0,\"ga\":0,\"dt\":\"{type}\",\"held\":{held.ToString(CultureInfo.InvariantCulture)},\"cut\":{cut}");

        var trace = Analyze(
            header,
            Spawn(0, 1, "reserved"),
            Spawn(0, 2, "sunday"),
            Spawn(0, 3, "jerk"),
            Spawn(0, 4, "normal"),
            // the reserved driver overtakes a slow car and goes back
            Change(1000, 1, 1, "reserved", 5.2f),
            LaneChangeEnd(4000, 1),
            Change(6000, 1, -1, "reserved", 0),
            LaneChangeEnd(9000, 1),
            // the jerk presses the sunday driver, flashes, the sunday driver moves over
            Event(10000, "yield_start", 2, "\"pt\":120,\"v\":25,\"pl\":-1,\"ai\":3,\"gap\":8,\"pv\":30,\"dt\":\"sunday\""),
            Event(12500, "jerk_signal", 3, "\"pt\":125,\"ai\":2,\"pl\":-1,\"held\":2.5"),
            Event(12600, "yield_signal", 2, "\"pt\":126,\"pl\":-1,\"ai\":3"),
            Change(13000, 2, -1, "sunday", 0),
            LaneChangeEnd(16000, 2),
            Event(16500, "yield_end", 2),
            Event(17000, "harass_plan", 3, "\"pt\":140,\"kind\":\"cutin\",\"ai\":2,\"pl\":-1"),
            Change(20000, 3, -1, "jerk", 0, cut: 1),
            LaneChangeEnd(23000, 3),
            Event(23000, "harass", 3, "\"pt\":160,\"kind\":\"brake\",\"ai\":2,\"pl\":-1,\"gap\":20"));

        Assert.That(trace.BoostKph, Is.EqualTo(40));
        Assert.That(trace.DriverTypesPresent && trace.DriverTypesEnabled, Is.True);
        Assert.That(trace.SpawnsByType, Is.EqualTo(new Dictionary<string, int> { ["reserved"] = 1, ["sunday"] = 1, ["jerk"] = 1, ["normal"] = 1 }));
        var episode = trace.Episodes.Single();
        Assert.That(episode.DriverType, Is.EqualTo("sunday"));
        Assert.That(episode.Ai, Is.EqualTo(3));
        Assert.That(episode.Signalled, Is.True);
        Assert.That(episode.Outcome, Is.EqualTo(TraceAnalyzer.EpisodeOutcome.MovedOver));
        Assert.That(trace.LaneChanges.Count(l => l.HeldSeconds > 0), Is.EqualTo(1));
        Assert.That(trace.JerkSignals, Is.EqualTo(1));
        Assert.That(trace.HarassPlans["cutin"], Is.EqualTo(1));
        Assert.That(trace.Harassments["brake"], Is.EqualTo(1));

        string report = ReportText(trace);
        Assert.That(report, Does.Contain("speed boost +40 km/h at most (2.0 km/h per s, up to 140 km/h)"));
        Assert.That(report, Does.Contain("5. Driver types"));
        Assert.That(report, Does.Contain("reserved     1 (25%)        0     0         1 (1)            1 (0)"));
        Assert.That(report, Does.Contain("pressed by an AI car (fast or jerk) instead of a player: 1"));
        Assert.That(report, Does.Contain("sunday: horn or flash from behind in 1 of 1 pressed, moved over after one 1"));
        Assert.That(report, Does.Contain("jerk: flashed or honked 1 times, passed on the slow lane side 0, cut in 1"));
        Assert.That(report, Does.Contain("harassment planned: cutin 1; done: brake 1"));
    }

    [Test]
    public void JerkPasses_AndShows_AreCounted()
    {
        var trace = Analyze(
            Header(),
            Event(0, "spawn", 3, "\"pt\":100,\"v\":20,\"v0\":30,\"dt\":\"jerk\""),
            Event(1000, "jerk_signal", 3, "\"pt\":105,\"ai\":-1,\"pl\":0,\"held\":2"),
            Event(5000, "jerk_pass", 3, "\"pt\":120,\"show\":\"brake\",\"ai\":-1,\"pl\":0,\"tv\":25,\"held\":6"),
            Event(12000, "jerk_show", 3, "\"pt\":160,\"kind\":\"brake\",\"ai\":-1,\"pl\":0,\"gap\":16,\"tv\":25"),
            Event(12100, "jerk_pass_end", 3, "\"pt\":161,\"why\":\"done\",\"cut\":1"),
            Event(40000, "jerk_pass", 3, "\"pt\":300,\"show\":\"none\",\"ai\":-1,\"pl\":0,\"tv\":25,\"held\":6"),
            Event(52000, "jerk_pass_end", 3, "\"pt\":380,\"why\":\"back\",\"cut\":0"));

        Assert.That(trace.JerkPasses, Is.EqualTo(new Dictionary<string, int> { ["brake"] = 1, ["none"] = 1 }));
        Assert.That(trace.JerkShows["brake"], Is.EqualTo(1));
        Assert.That(trace.JerkPassEnds, Is.EqualTo(new Dictionary<string, int> { ["done"] = 1, ["back"] = 1 }));

        string report = ReportText(trace);
        Assert.That(report, Does.Contain("passes 2, show picked: brake 1, none 1"));
        Assert.That(report, Does.Contain("shows done: brake 1"));
        Assert.That(report, Does.Not.Contain("harassment planned"), "only for traces of older servers");
    }

    [Test]
    public void TraceWithoutDriverTypes_SaysSo()
    {
        Assert.That(ReportText(Analyze(Header(), Spawn(0, 1))), Does.Contain("5. Driver types: none in this trace"));
    }

    [Test]
    public void BrokenAndEmptyInput_DoesNotThrow()
    {
        var trace = Analyze("{\"t\":100,\"e\":\"spawn\",\"id\":1", "", "[]", "not json");

        Assert.That(trace.BadLines, Is.EqualTo(3));
        Assert.That(trace.HeaderSeen, Is.False);
        string report = ReportText(trace);
        Assert.That(report, Does.Contain("No header line"));
        Assert.That(report, Does.Contain("Yielding (yield_start .. yield_end): 0 times"));
    }
}
