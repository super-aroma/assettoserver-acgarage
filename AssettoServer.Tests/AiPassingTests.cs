using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Tests;

/// <summary>Overtaking a slow car (AiOvertaking) and the Jerk passing its target (AiJerkPass): the pure decision pieces</summary>
public class AiPassingTests
{
    private static readonly DriverTypeParams Params = new();
    private static float Ms(float kph) => kph / 3.6f;

    [Test]
    public void MarkedlySlowerLeader_IsOvertakenSooner()
    {
        // desired 90 km/h: 15 km/h slower or more is markedly slower
        Assert.That(AiOvertaking.IsMarkedlySlower(Ms(90), Ms(74), Params), Is.True);
        Assert.That(AiOvertaking.IsMarkedlySlower(Ms(90), Ms(80), Params), Is.False);

        Assert.That(AiOvertaking.OvertakeAfterSeconds(4, markedlySlower: false, Params), Is.EqualTo(4));
        Assert.That(AiOvertaking.OvertakeAfterSeconds(4, markedlySlower: true, Params), Is.EqualTo(1.5f));
        Assert.That(AiOvertaking.OvertakeAfterSeconds(1, markedlySlower: true, Params), Is.EqualTo(1), "a type that overtakes sooner anyway keeps its time");
    }

    [Test]
    public void PassingOnTheSlowSide_OnlyBehindAMarkedlySlowerCar_NotJerkOrPolice()
    {
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Normal, markedlySlower: true, Params), Is.True);
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Reserved, markedlySlower: true, Params), Is.True);
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Normal, markedlySlower: false, Params), Is.False, "a little slower: wait or pass on the passing side");
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Jerk, markedlySlower: true, Params), Is.False, "the jerk has its own sequence");
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Police, markedlySlower: true, Params), Is.False);

        var off = new DriverTypeParams { PassOnSlowSide = false };
        Assert.That(AiOvertaking.MayPassOnSlowSide(AiDriverType.Normal, markedlySlower: true, off), Is.False);
    }

    [Test]
    public void LaneLetsPass_NeedsRoomToGetAheadOfTheSlowCar()
    {
        // stuck behind a car at 65 km/h 10 m ahead (front 14.5 m ahead), wants 90 km/h; the slow lane runs at 75 km/h
        float holderFront = 14.5f, holder = Ms(65), desired = Ms(90);
        Assert.That(AiOvertaking.LaneLetsPass(false, 0, 0, holderFront, holder, desired, 2, Params), Is.True, "empty lane");
        Assert.That(AiOvertaking.LaneLetsPass(true, 10, Ms(75), holderFront, holder, desired, 2, Params), Is.True, "the cars there are faster than the slow car: in right behind one");
        Assert.That(AiOvertaking.LaneLetsPass(true, 10, Ms(65), holderFront, holder, desired, 2, Params), Is.False, "but not behind one as slow as the slow car");

        // the slow lane is as slow as the car holding it up: only with plenty of room
        Assert.That(AiOvertaking.LaneLetsPass(true, 30, Ms(65), holderFront, holder, desired, 2, Params), Is.False);
        Assert.That(AiOvertaking.LaneLetsPass(true, 40, Ms(65), holderFront, holder, desired, 2, Params), Is.True);

        // a jerk at 92 km/h behind a player, passing at 117 km/h, the slow lane at 75 km/h: about 77 m needed
        float jerkFront = 13.5f, player = Ms(92), pass = Ms(117);
        Assert.That(AiOvertaking.LaneLetsPass(true, 60, Ms(75), jerkFront, player, pass, 1.8f, Params), Is.False, "it would end up stuck behind the slow lane car");
        Assert.That(AiOvertaking.LaneLetsPass(true, 90, Ms(75), jerkFront, player, pass, 1.8f, Params), Is.True);
        // a longer start (two lane changes) needs more room
        Assert.That(AiOvertaking.LaneLetsPass(true, 80, Ms(75), jerkFront, player, pass, 1.8f, Params), Is.True);
        Assert.That(AiOvertaking.LaneLetsPass(true, 80, Ms(75), jerkFront, player, pass, 3.6f, Params), Is.False);
    }

    [Test]
    public void MinLaneChangeGap_AnOpeningGapCountsWhatItGains()
    {
        // 2 m standstill gap plus 0.5 s at 72 km/h (20 m/s)
        Assert.That(AiOvertaking.MinLaneChangeGap(2, 20, 20, 0.5f, 2), Is.EqualTo(12).Within(0.001), "same speed: the full gap");
        Assert.That(AiOvertaking.MinLaneChangeGap(2, 20, 30, 0.5f, 0), Is.EqualTo(12).Within(0.001), "without opening time: the full gap");
        Assert.That(AiOvertaking.MinLaneChangeGap(2, 20, 23, 0.5f, 2), Is.EqualTo(6).Within(0.001), "front car 3 m/s faster: 6 m less in 2 s");
        Assert.That(AiOvertaking.MinLaneChangeGap(2, 20, 30, 0.5f, 2), Is.EqualTo(2).Within(0.001), "never below the standstill gap");
        Assert.That(AiOvertaking.MinLaneChangeGap(2, 20, 15, 0.5f, 2), Is.EqualTo(12).Within(0.001), "a closing gap is not shortened");
    }

    [Test]
    public void KeepingToTheSlowLane_NotBehindACarItWouldSoonHaveToOvertakeAgain()
    {
        // wants 90 km/h, the car in the slow lane does 75: catches up 4.2 m/s
        Assert.That(AiOvertaking.WouldSoonBeHeldUp(40, Ms(75), Ms(90), 12, Params), Is.True, "reached in 10 s");
        Assert.That(AiOvertaking.WouldSoonBeHeldUp(60, Ms(75), Ms(90), 12, Params), Is.False, "14 s away");
        Assert.That(AiOvertaking.WouldSoonBeHeldUp(20, Ms(87), Ms(90), 12, Params), Is.False, "hardly slower: no reason to stay out");
        Assert.That(AiOvertaking.WouldSoonBeHeldUp(20, Ms(75), Ms(90), 0, Params), Is.False, "off");
        Assert.That(new LaneChangeParams().KeepSlowLaneMinSeconds, Is.EqualTo(12));
    }

    [Test]
    public void HeldUp_ShortGapsInFollowingKeepTheTimeline()
    {
        var leader = new object();
        var t = new AiTailgate();
        t.Update(1000, leader);
        // the following model lets go of the leader for a moment
        t.Update(2000, null);
        Assert.That(t.Leader, Is.SameAs(leader));
        t.Update(2100, leader);
        Assert.That(t.Seconds(7000), Is.EqualTo(6).Within(0.001), "still held up since 1000");

        // gone for longer than the grace time: over
        t.Update(2100 + AiTailgate.GraceMilliseconds, null);
        Assert.That(t.Leader, Is.SameAs(leader));
        t.Update(2100 + AiTailgate.GraceMilliseconds + 100, null);
        Assert.That(t.Leader, Is.Null);
        Assert.That(t.Seconds(9000), Is.EqualTo(0));
    }

    private static readonly TailgatingParams Tailgating = new();
    private static readonly AiJerkTarget Player = new(IsPlayer: true, IsPolice: false, Speed: Ms(90));
    private static readonly object Target = new();

    [Test]
    public void JerkPass_ShowByChanceAndShare()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player, Tailgating, chanceRoll: 0.5f, kindRoll: 0.1f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None), "35%: a roll of 0.5 is no show");
        Assert.That(pass.IsActive(1000), Is.True, "it still cuts back in");
        Assert.That(pass.Target, Is.SameAs(Target));

        pass.Begin(0, Target, Player, Tailgating, chanceRoll: 0.2f, kindRoll: 0.1f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.Squeeze));
        pass.Begin(0, Target, Player, Tailgating, chanceRoll: 0.2f, kindRoll: 0.9f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.BrakeCheck));
    }

    [Test]
    public void JerkPass_NoShowAgainstAiPoliceOrAStoppedCar()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player with { IsPlayer = false }, Tailgating, 0, 0);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None), "AI car");
        pass.Begin(0, Target, Player with { IsPolice = true }, Tailgating, 0, 0);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None), "police");
        pass.Begin(0, Target, Player with { Speed = Ms(20) }, Tailgating, 0, 0);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None), "stopped or in a jam");

        // the player slows down to a crawl before the brake check: none
        pass.Begin(0, Target, Player, Tailgating, 0, 0.9f);
        pass.OnCutIn(1000);
        Assert.That(pass.TryStartBrakeCheck(1500, true, 30, Player with { Speed = Ms(20) }, Tailgating), Is.False);
    }

    [Test]
    public void JerkPass_Squeeze_OnlyAlongside_ThenCoolsDown()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player, Tailgating, 0, 0);
        Assert.That(pass.TryStartSqueeze(500, alongside: false, Player, Tailgating), Is.False);
        Assert.That(pass.TryStartSqueeze(1000, alongside: true, Player, Tailgating), Is.True);
        Assert.That(pass.IsSqueezing(2000), Is.True);
        Assert.That(pass.IsSqueezing(2500), Is.False, "1.5 s");
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None), "once per pass");
        Assert.That(pass.TryStartSqueeze(3000, true, Player, Tailgating), Is.False);

        pass.OnCutIn(5000);
        Assert.That(pass.IsDone(5000), Is.True);
        pass.End();

        // the next pass within the cooldown (60 s): no squeeze, even when rolled
        pass.Begin(30_000, Target, Player, Tailgating, 0, 0);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None));
        // a brake check has its own cooldown
        pass.Begin(30_000, Target, Player, Tailgating, 0, 0.9f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.BrakeCheck));
        // after the cooldown a squeeze again
        pass.Begin(62_000, Target, Player, Tailgating, 0, 0);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.Squeeze));
    }

    [Test]
    public void JerkPass_SqueezeNeverAlongside_IsDroppedAtTheCutIn()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player, Tailgating, 0, 0);
        pass.OnCutIn(4000);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None));
        Assert.That(pass.TryStartSqueeze(4100, true, Player, Tailgating), Is.False);
        Assert.That(pass.IsDone(4100), Is.True);
    }

    [Test]
    public void JerkPass_BrakeCheck_AfterTheCutIn_WithAGap_WithinTheWindow()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player, Tailgating, 0, 0.9f);
        Assert.That(pass.TryStartBrakeCheck(1000, true, 30, Player, Tailgating), Is.False, "not cut in yet");

        pass.OnCutIn(5000);
        Assert.That(pass.IsDone(5000), Is.False, "the brake check is still to come");
        // 0.6 s at 90 km/h = 15 m
        Assert.That(pass.TryStartBrakeCheck(5100, true, 10, Player, Tailgating), Is.False, "too close behind");
        Assert.That(pass.TryStartBrakeCheck(5200, false, 30, Player, Tailgating), Is.False, "another car between them");
        Assert.That(pass.TryStartBrakeCheck(6000, true, 16, Player, Tailgating), Is.True);
        Assert.That(pass.TryStartBrakeCheck(6100, true, 16, Player, Tailgating), Is.False, "once");
        Assert.That(pass.IsDone(6100), Is.True);

        // within the cooldown (90 s) none is picked; the gap never opens: the window ends it
        pass.End();
        pass.Begin(50_000, Target, Player, Tailgating, 0, 0.9f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.None));
        pass.Begin(100_000, Target, Player, Tailgating, 0, 0.9f);
        Assert.That(pass.Show, Is.EqualTo(AiJerkShow.BrakeCheck));
        pass.OnCutIn(101_000);
        Assert.That(pass.TryStartBrakeCheck(106_100, true, 30, Player, Tailgating), Is.False, "5 s after the cut-in it is too late");
        Assert.That(pass.IsDone(106_100), Is.True);
    }

    [Test]
    public void JerkPass_ForgetsTheTargetAfterItsMemory()
    {
        var pass = new AiJerkPass();
        pass.Begin(0, Target, Player, Tailgating, 1, 0);
        Assert.That(pass.IsActive(19_000), Is.True);
        Assert.That(pass.IsDone(19_000), Is.False);
        Assert.That(pass.IsActive(20_000), Is.False);
        Assert.That(pass.IsDone(20_000), Is.True);
        pass.End();
        Assert.That(pass.Target, Is.Null);
        Assert.That(pass.IsDone(20_000), Is.False, "nothing to end");
    }

    [Test]
    public void JerkSqueeze_KeepsTheClearance()
    {
        // 3 m lanes, 1.8 m wide cars: 0.6 m towards the other car leaves 0.6 m
        Assert.That(AiJerkPass.SqueezeOffset(3.0f, 1.8f, Tailgating), Is.EqualTo(0.6f).Within(0.001));
        Assert.That(AiJerkPass.SqueezeOffset(-3.0f, 1.8f, Tailgating), Is.EqualTo(0.6f).Within(0.001), "either side");
        // the other car keeps to the far side of its lane: at most SqueezeMeters
        Assert.That(AiJerkPass.SqueezeOffset(4.0f, 1.8f, Tailgating), Is.EqualTo(0.7f).Within(0.001));
        // it moves closer: back towards the own lane centre
        Assert.That(AiJerkPass.SqueezeOffset(2.6f, 1.8f, Tailgating), Is.EqualTo(0.2f).Within(0.001));
        Assert.That(AiJerkPass.SqueezeOffset(2.2f, 1.8f, Tailgating), Is.EqualTo(0));

        // alongside: its speed, a little faster while it is ahead
        Assert.That(AiJerkPass.PaceSpeed(25, 0), Is.EqualTo(25));
        Assert.That(AiJerkPass.PaceSpeed(25, 4), Is.EqualTo(27));
        Assert.That(AiJerkPass.PaceSpeed(25, -4), Is.EqualTo(23));
    }

    [Test]
    public void Defaults_ForTheNewBehaviour()
    {
        var lc = new LaneChangeParams();
        Assert.That(lc.OpeningGapSeconds, Is.EqualTo(2));
        Assert.That(Params.SlowLeaderMarginKph, Is.EqualTo(15));
        Assert.That(Params.SlowLeaderOvertakeAfterSeconds, Is.EqualTo(1.5f));
        Assert.That(Params.PassOnSlowSide, Is.True);
        Assert.That(Tailgating.ShowChance, Is.EqualTo(0.35f));
        Assert.That(Tailgating.SqueezeMinClearanceMeters, Is.EqualTo(0.6f));
        Assert.That(Tailgating.CutInGapSeconds, Is.LessThan(lc.MinGapSeconds), "the jerk cuts in shorter than others");
        Assert.That(Tailgating.LaneChangeSeconds, Is.LessThan(lc.MinDurationSeconds), "and quicker");
        Assert.That(Tailgating.SqueezeCooldownSeconds, Is.GreaterThan(Tailgating.PassMemorySeconds));
        Assert.That(Tailgating.BrakeCheckCooldownSeconds, Is.GreaterThan(Tailgating.PassMemorySeconds));
    }
}
