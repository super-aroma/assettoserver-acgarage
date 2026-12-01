using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Tests;

public class AiPlayerPressureTests
{
    private static readonly YieldParams Params = new();

    // 100 km/h
    private const float Speed = 27.8f;

    [Test]
    public void NoPlayerBehind_NeverActive()
    {
        var pressure = new AiPlayerPressure();
        for (long now = 0; now <= 10_000; now += 500)
        {
            Assert.That(pressure.Update(now, false, 0, 0, Speed, Params), Is.False);
            Assert.That(pressure.IsActive(now), Is.False);
        }
    }

    [Test]
    public void PlayerCloseBehind_ActiveAfterMinSeconds()
    {
        var pressure = new AiPlayerPressure();

        Assert.That(pressure.Update(0, true, 15, Speed, Speed, Params), Is.False);
        Assert.That(pressure.IsActive(0), Is.False);
        Assert.That(pressure.Update(500, true, 15, Speed, Speed, Params), Is.False);
        Assert.That(pressure.IsActive(500), Is.False);

        // MinSecondsBehind = 1 s
        Assert.That(pressure.Update(1000, true, 15, Speed, Speed, Params), Is.True);
        Assert.That(pressure.IsActive(1000), Is.True);

        // Only reported once
        Assert.That(pressure.Update(1500, true, 15, Speed, Speed, Params), Is.False);
        Assert.That(pressure.IsActive(1500), Is.True);
    }

    [Test]
    public void BriefApproach_DoesNotTrigger()
    {
        var pressure = new AiPlayerPressure();
        pressure.Update(0, true, 15, Speed, Speed, Params);
        pressure.Update(500, false, 0, 0, Speed, Params);
        // The timer starts again
        Assert.That(pressure.Update(1000, true, 15, Speed, Speed, Params), Is.False);
        Assert.That(pressure.Update(1500, true, 15, Speed, Speed, Params), Is.False);
        Assert.That(pressure.Update(2000, true, 15, Speed, Speed, Params), Is.True);
    }

    [Test]
    public void StaysActiveForHoldSeconds_ThenEnds()
    {
        var pressure = new AiPlayerPressure();
        pressure.Update(0, true, 15, Speed, Speed, Params);
        pressure.Update(1000, true, 15, Speed, Speed, Params);

        // Player gone, HoldSeconds = 4 s from the last pressed update
        pressure.Update(1500, false, 0, 0, Speed, Params);
        Assert.That(pressure.IsActive(1500), Is.True);
        Assert.That(pressure.IsActive(4999), Is.True);
        Assert.That(pressure.IsActive(5000), Is.False);

        pressure.Update(5500, false, 0, 0, Speed, Params);
        Assert.That(pressure.IsActive(5500), Is.False);
    }

    [Test]
    public void FarPlayer_NotPressing()
    {
        // 1.5 s at 100 km/h = 41.7 m
        Assert.That(AiPlayerPressure.IsPressing(true, 41, Speed, Speed, Params), Is.True);
        Assert.That(AiPlayerPressure.IsPressing(true, 43, Speed, Speed, Params), Is.False);
    }

    [Test]
    public void FastPlayer_GapLimitedByMaxGap()
    {
        // 1.5 s at 250 km/h = 104 m, limited to MaxGapMeters = 60 m
        const float fast = 69.4f;
        Assert.That(AiPlayerPressure.IsPressing(true, 59, fast, Speed, Params), Is.True);
        Assert.That(AiPlayerPressure.IsPressing(true, 61, fast, Speed, Params), Is.False);
    }

    [Test]
    public void SlowTraffic_UsesMinGap()
    {
        // 1.5 s at 10 km/h = 4.2 m, MinGapMeters = 8 m
        const float slow = 2.8f;
        Assert.That(AiPlayerPressure.IsPressing(true, 7, slow, slow, Params), Is.True);
        Assert.That(AiPlayerPressure.IsPressing(true, 9, slow, slow, Params), Is.False);
    }

    [Test]
    public void SlowerPlayer_NotPressing()
    {
        // MinPlayerSpeedRatio = 0.95
        Assert.That(AiPlayerPressure.IsPressing(true, 10, Speed * 0.96f, Speed, Params), Is.True);
        Assert.That(AiPlayerPressure.IsPressing(true, 10, Speed * 0.9f, Speed, Params), Is.False);
    }

    [Test]
    public void TwoLanes_PassingLaneYields_SlowLaneDoesNot()
    {
        // Passing lane: slow lane beside it, nothing on the fast side
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: true, fasterLaneExists: false, passingLaneOnly: true), Is.True);
        // Slow lane: nowhere to move over to
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: false, fasterLaneExists: true, passingLaneOnly: true), Is.False);
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: false, fasterLaneExists: true, passingLaneOnly: false), Is.False);
    }

    [Test]
    public void ThreeLanes_MiddleLaneYieldsOnlyWithoutPassingLaneOnly()
    {
        // Middle lane: lanes on both sides
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: true, fasterLaneExists: true, passingLaneOnly: true), Is.False);
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: true, fasterLaneExists: true, passingLaneOnly: false), Is.True);
    }

    [Test]
    public void SlowerLaneNotUsable_NoYielding()
    {
        // The slow side lane ends in a merge or is not allowed for this car
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: false, fasterLaneExists: false, passingLaneOnly: true), Is.False);
        Assert.That(AiPlayerPressure.CanYieldInLane(slowerLaneUsable: false, fasterLaneExists: false, passingLaneOnly: false), Is.False);
    }

    [Test]
    public void PassingLaneOnly_IsDefault()
    {
        Assert.That(new YieldParams().PassingLaneOnly, Is.True);
    }

    [Test]
    public void Reset_ClearsState()
    {
        var pressure = new AiPlayerPressure();
        pressure.Update(0, true, 15, Speed, Speed, Params);
        pressure.Update(1000, true, 15, Speed, Speed, Params);
        Assert.That(pressure.IsActive(1000), Is.True);

        pressure.Reset();
        Assert.That(pressure.IsActive(1000), Is.False);
        Assert.That(pressure.Update(1500, true, 15, Speed, Speed, Params), Is.False);
    }
}
