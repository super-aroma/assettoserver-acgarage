using System.Numerics;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;

namespace AssettoServer.Tests;

public class DrivingTests
{
    private static readonly DrivingParams P = new();
    private static readonly PoliceParams Police = new();
    private const long Now = 1_800_000_000_000;

    [Test]
    public void License_GreenUntil50Km_GoldWithPointsAndNoRecentViolation()
    {
        var r = new DriverRecord { Km = 10, Points = 1000 };
        Assert.That(DrivingRules.License(r, Now, P), Is.EqualTo(LicenseColor.Green), "new drivers are green whatever their points");

        r.Km = 60;
        r.Points = 100;
        Assert.That(DrivingRules.License(r, Now, P), Is.EqualTo(LicenseColor.Blue));

        r.Points = 300;
        Assert.That(DrivingRules.License(r, Now, P), Is.EqualTo(LicenseColor.Gold));

        r.LastViolationAt = Now - 6 * DrivingRules.DayMs;
        Assert.That(DrivingRules.License(r, Now, P), Is.EqualTo(LicenseColor.Blue), "a violation within 7 days");
        r.LastViolationAt = Now - 7 * DrivingRules.DayMs;
        Assert.That(DrivingRules.License(r, Now, P), Is.EqualTo(LicenseColor.Gold));
    }

    [Test]
    public void ContactPenalty_ScalesWithSpeed()
    {
        Assert.That(DrivingRules.ContactPenalty(false, 15, P), Is.EqualTo(0), "below 20 km/h");
        Assert.That(DrivingRules.ContactPenalty(false, 30, P), Is.EqualTo(10));
        Assert.That(DrivingRules.ContactPenalty(false, 100, P), Is.EqualTo(20));
        Assert.That(DrivingRules.ContactPenalty(false, 400, P), Is.EqualTo(30), "at most 3 times");
        Assert.That(DrivingRules.ContactPenalty(true, 30, P), Is.EqualTo(20), "with a player");
    }

    private static Vector3 At(float x, float z) => new(x, 0, z);

    [Test]
    public void Fault_RearEnd_TheCarBehindHitTheOneAhead()
    {
        // both going +Z, the one behind faster
        var behind = (At(0, 0), At(0, 30));
        var ahead = (At(0.3f, 5), At(0, 25));
        Assert.That(DrivingRules.Fault(behind.Item1, behind.Item2, ahead.Item1, ahead.Item2), Is.EqualTo(ContactFault.Striker));
        Assert.That(DrivingRules.Fault(ahead.Item1, ahead.Item2, behind.Item1, behind.Item2), Is.EqualTo(ContactFault.Struck));
        // a brake check is still on the car behind
        Assert.That(DrivingRules.Fault(At(0, 0), At(0, 27), At(0, 5), At(0, 20)), Is.EqualTo(ContactFault.Striker));
        // the same speed: shared
        Assert.That(DrivingRules.Fault(At(0, 0), At(0, 27), At(0, 5), At(0, 27.2f)), Is.EqualTo(ContactFault.Shared));
    }

    [Test]
    public void Fault_SideBySide_TheCarMovingSidewaysHitTheOther()
    {
        // the road goes +Z; B half a car ahead on the right (+X), A moves right into it
        var road = new Vector2(0, 1);
        var a = (At(0, 0), At(1.5f, 27));
        var b = (At(2, 1), At(0, 27));
        Assert.That(DrivingRules.Fault(a.Item1, a.Item2, b.Item1, b.Item2, road), Is.EqualTo(ContactFault.Striker));
        Assert.That(DrivingRules.Fault(b.Item1, b.Item2, a.Item1, a.Item2, road), Is.EqualTo(ContactFault.Struck));
        // B moves left into A: B hit A, even though A is behind
        Assert.That(DrivingRules.Fault(At(0, 0), At(0, 27), At(2, 1), At(-1.5f, 27), road), Is.EqualTo(ContactFault.Struck));
        // both towards each other: shared
        Assert.That(DrivingRules.Fault(At(0, 0), At(1, 27), At(2, 0), At(-1, 27), road), Is.EqualTo(ContactFault.Shared));
        // the spline's direction may point the other way (it is turned to the cars' heading)
        Assert.That(DrivingRules.Fault(a.Item1, a.Item2, b.Item1, b.Item2, -road), Is.EqualTo(ContactFault.Striker));
        // without the road (no AI splines) a side contact can't be told: shared; a rear-end still can
        Assert.That(DrivingRules.Fault(At(0, 0), At(3, 27), At(2, 1), At(0, 27)), Is.EqualTo(ContactFault.Shared));
        // both standing
        Assert.That(DrivingRules.Fault(At(0, 0), At(0, 0), At(2, 0), At(0, 0), road), Is.EqualTo(ContactFault.Shared));
    }

    [Test]
    public void Fault_RearEndAfterHardBraking()
    {
        var behind = (At(0, 0), At(0, 27));
        var ahead = (At(0, 5), At(0, 15));
        // the car ahead braked hard (emergency or brake check, can't be told): shared
        Assert.That(DrivingRules.Fault(behind.Item1, behind.Item2, ahead.Item1, ahead.Item2, otherBraking: Braking.Hard), Is.EqualTo(ContactFault.Shared));
        Assert.That(DrivingRules.Fault(ahead.Item1, ahead.Item2, behind.Item1, behind.Item2, braking: Braking.Hard), Is.EqualTo(ContactFault.Shared));
        // a brake check on purpose (Jerk AI): on the car ahead
        Assert.That(DrivingRules.Fault(behind.Item1, behind.Item2, ahead.Item1, ahead.Item2, otherBraking: Braking.BrakeCheck), Is.EqualTo(ContactFault.Struck));
        Assert.That(DrivingRules.Fault(ahead.Item1, ahead.Item2, behind.Item1, behind.Item2, braking: Braking.BrakeCheck), Is.EqualTo(ContactFault.Striker));
        // the car behind braking hard doesn't help it
        Assert.That(DrivingRules.Fault(behind.Item1, behind.Item2, ahead.Item1, ahead.Item2, braking: Braking.Hard), Is.EqualTo(ContactFault.Striker));
    }

    [Test]
    public void ContactPoints_ByFault()
    {
        Assert.That(DrivingRules.ContactPoints(ContactFault.Striker, 20), Is.EqualTo(20));
        Assert.That(DrivingRules.ContactPoints(ContactFault.Shared, 15), Is.EqualTo(8));
        Assert.That(DrivingRules.ContactPoints(ContactFault.Struck, 20), Is.EqualTo(0));
        Assert.That(DrivingRules.Opposite(ContactFault.Striker), Is.EqualTo(ContactFault.Struck));
        Assert.That(DrivingRules.Opposite(ContactFault.Shared), Is.EqualTo(ContactFault.Shared));
    }

    [Test]
    public void SpeedingTicket_GrowsPer10KphAboveTheCap()
    {
        Assert.That(DrivingRules.SpeedingTicket(185, Police), Is.EqualTo((20, 15000L)));
        Assert.That(DrivingRules.SpeedingTicket(203, Police), Is.EqualTo((30, 25000L)));
        Assert.That(DrivingRules.SpeedingTicket(260, Police), Is.EqualTo((60, 55000L)));
    }

    [Test]
    public void AddDistance_PointsMoneyAndCleanStreak()
    {
        var r = new DriverRecord();
        var earned = DrivingRules.AddDistance(r, 2500, P);
        Assert.That(earned, Is.EqualTo((2, 250L, 0)));
        Assert.That(r.Km, Is.EqualTo(2.5).Within(1e-9));

        earned = DrivingRules.AddDistance(r, 8000, P);
        // 10.5 km in all: 8 more points and 800 yen, one clean streak (+10 pt, +1000 yen)
        Assert.That(earned, Is.EqualTo((18, 1800L, 1)));
        Assert.That(r.Points, Is.EqualTo(20));
        Assert.That(r.Money, Is.EqualTo(2050));
        Assert.That(r.CleanKm, Is.EqualTo(0.5).Within(1e-9));

        DrivingRules.Penalize(r, 10, 0, Now, false, P);
        Assert.That(r.CleanKm, Is.EqualTo(0), "a contact restarts the clean streak");
        Assert.That(r.LastViolationAt, Is.EqualTo(0), "a contact with AI is not a violation");
        Assert.That(r.Points, Is.EqualTo(10));

        DrivingRules.Penalize(r, 99999, 5000, Now, true, P);
        Assert.That(r.Points, Is.EqualTo(P.MinPoints));
        Assert.That(r.Money, Is.EqualTo(-2950), "fines can go below zero");
        Assert.That(r.LastViolationAt, Is.EqualTo(Now));
    }

    [Test]
    public void PlausibleStep_RejectsTeleports()
    {
        Assert.That(DrivingRules.IsPlausibleStep(14, 27.8f, 0.5f), Is.True);
        Assert.That(DrivingRules.IsPlausibleStep(500, 27.8f, 0.5f), Is.False);
        Assert.That(DrivingRules.IsPlausibleStep(3, 0, 0.5f), Is.True, "a few metres of noise");
        Assert.That(DrivingRules.IsPlausibleStep(3, 10, 0), Is.False);
    }

    [Test]
    public void PullOverPlace_SlowLaneOrShoulder()
    {
        Assert.That(DrivingRules.IsPullOverPlace(true, -10, 3.5f), Is.True, "a road with one lane");
        Assert.That(DrivingRules.IsPullOverPlace(false, 0, 3.5f), Is.True, "centre of the slow lane");
        Assert.That(DrivingRules.IsPullOverPlace(false, 2.5f, 3.5f), Is.True, "shoulder");
        Assert.That(DrivingRules.IsPullOverPlace(false, -1.5f, 3.5f), Is.True, "still in the slow lane");
        Assert.That(DrivingRules.IsPullOverPlace(false, -3.5f, 3.5f), Is.False, "next lane");
    }

    [Test]
    public void FormatLap()
    {
        Assert.That(DrivingRules.FormatLap(83_456), Is.EqualTo("1:23.456"));
        Assert.That(DrivingRules.FormatLap(5_007), Is.EqualTo("0:05.007"));
    }

    [Test]
    public void SpeedWatch_NeedsDetectSecondsAboveTheCapInRange()
    {
        var w = new SpeedWatch();
        Assert.That(w.Update(0, 200, true, Police), Is.False);
        Assert.That(w.Update(1000, 210, true, Police), Is.False);
        Assert.That(w.Update(1500, 205, true, Police), Is.True);
        Assert.That(w.MaxKph, Is.EqualTo(210));

        Assert.That(w.Update(1600, 170, true, Police), Is.False, "below the cap resets");
        Assert.That(w.Update(1700, 200, false, Police), Is.False, "out of range");
        Assert.That(w.Update(2000, 200, true, Police), Is.False);
        Assert.That(w.Update(3500, 200, true, Police), Is.True);
    }

    private static PursuitInput Input(float kph, bool inPlace = true, float distance = 30, bool policeStopped = false, bool present = true, bool alive = true,
        float? policeBehind = null) =>
        new(present, alive, kph, inPlace, distance, policeStopped, policeBehind ?? distance);

    [Test]
    public void Pursuit_StopsOnTheSide_ThenTicket()
    {
        var t = new PursuitTimeline(0);
        Assert.That(t.Update(1000, Input(150), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(10_000, Input(3), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(12_000, Input(0), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(13_000, Input(0), Police), Is.EqualTo(PursuitEvent.StopConfirmed), "3 s stopped");
        Assert.That(t.Phase, Is.EqualTo(PursuitPhase.Stopped));

        // the police car stands behind from 15 s: ticket 5 s later
        Assert.That(t.Update(15_000, Input(0, policeStopped: true), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(19_000, Input(0, policeStopped: true), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(20_000, Input(0, policeStopped: true), Police), Is.EqualTo(PursuitEvent.Ticket));
        Assert.That(t.Phase, Is.EqualTo(PursuitPhase.Done));
        Assert.That(t.Update(21_000, Input(0), Police), Is.EqualTo(PursuitEvent.None));
    }

    [Test]
    public void Pursuit_PolicePlayer_TicketAfterTheLongestWait_WithoutThePoliceCar()
    {
        var t = new PursuitTimeline(0);
        t.Update(1000, Input(0), Police);
        Assert.That(t.Update(4000, Input(0), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
        Assert.That(t.Update(23_000, Input(0), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(24_000, Input(0), Police), Is.EqualTo(PursuitEvent.Ticket), "20 s after the stop");
    }

    [Test]
    public void Pursuit_StoppedInTheWrongLane_IsAskedToMoveOver()
    {
        var t = new PursuitTimeline(0);
        Assert.That(t.Update(1000, Input(0, inPlace: false), Police), Is.EqualTo(PursuitEvent.AskMoveOver));
        Assert.That(t.Update(5000, Input(0, inPlace: false), Police), Is.EqualTo(PursuitEvent.None), "not again within 10 s");
        Assert.That(t.Update(11_000, Input(0, inPlace: false), Police), Is.EqualTo(PursuitEvent.AskMoveOver));
        Assert.That(t.Update(12_000, Input(0), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(15_000, Input(0), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
    }

    [Test]
    public void Pursuit_Escapes()
    {
        var timeout = new PursuitTimeline(0);
        Assert.That(timeout.Update(44_000, Input(120), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(timeout.Update(45_000, Input(120), Police), Is.EqualTo(PursuitEvent.Escaped), "not stopped within 45 s");

        var far = new PursuitTimeline(0);
        Assert.That(far.Update(1000, Input(250, distance: 700), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(far.Update(6000, Input(250, distance: 500), Police), Is.EqualTo(PursuitEvent.None), "came closer: restarts");
        Assert.That(far.Update(7000, Input(250, distance: 700), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(far.Update(17_000, Input(250, distance: 700), Police), Is.EqualTo(PursuitEvent.Escaped));

        var driveOff = new PursuitTimeline(0);
        driveOff.Update(1000, Input(0), Police);
        driveOff.Update(4000, Input(0), Police);
        Assert.That(driveOff.Phase, Is.EqualTo(PursuitPhase.Stopped));
        Assert.That(driveOff.Update(6000, Input(40), Police), Is.EqualTo(PursuitEvent.Escaped), "drove off before the ticket");
    }

    [Test]
    public void Pursuit_LostWhenThePlayerLeavesOrThePoliceCarIsGone()
    {
        Assert.That(new PursuitTimeline(0).Update(1000, Input(150, present: false), Police), Is.EqualTo(PursuitEvent.Lost));
        Assert.That(new PursuitTimeline(0).Update(1000, Input(150, alive: false), Police), Is.EqualTo(PursuitEvent.Lost));
    }

    [Test]
    public void Pursuit_AiPolice_TicketOnlyOnceThePoliceCarStandsBehind()
    {
        var t = new PursuitTimeline(0, aiPolice: true);
        t.Update(1000, Input(0, distance: 300), Police);
        Assert.That(t.Update(4000, Input(0, distance: 300), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
        // Police players would get the ticket 20 s after the stop; the AI police is still on its way
        Assert.That(t.Update(24_000, Input(0, distance: 120), Police), Is.EqualTo(PursuitEvent.None), "no ticket without the police car");
        Assert.That(t.Update(26_000, Input(0, distance: 18, policeStopped: true), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(31_000, Input(0, distance: 18, policeStopped: true), Police), Is.EqualTo(PursuitEvent.Ticket), "5 s after it stood behind");
    }

    [Test]
    public void Pursuit_AiPolice_CancelledWhenThePoliceCarDoesNotArrive()
    {
        var t = new PursuitTimeline(0, aiPolice: true);
        t.Update(1000, Input(0, distance: 500), Police);
        Assert.That(t.Update(4000, Input(0, distance: 500), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
        Assert.That(t.Update(33_000, Input(0, distance: 300), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(34_000, Input(0, distance: 300), Police), Is.EqualTo(PursuitEvent.Cancelled), "30 s after the stop");
        Assert.That(t.Phase, Is.EqualTo(PursuitPhase.Done));

        // Standing behind when the time is up: the ticket still comes
        var late = new PursuitTimeline(0, aiPolice: true);
        late.Update(1000, Input(0), Police);
        late.Update(4000, Input(0), Police);
        Assert.That(late.Update(32_000, Input(0, distance: 15, policeStopped: true), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(late.Update(37_000, Input(0, distance: 15, policeStopped: true), Police), Is.EqualTo(PursuitEvent.Ticket));
    }

    /// <summary>
    /// The bug of "the police never comes": the AI police had passed the player who obeyed and braked (it was asked to stop
    /// while still behind the police car), drove on and stopped far ahead, and the ticket came anyway after the longest
    /// wait. Now a police car that passed the slow player beyond reach cancels the stop: no ticket, no escape
    /// </summary>
    [Test]
    public void Pursuit_AiPolice_CancelledWhenItPassedTheStoppingPlayer()
    {
        var t = new PursuitTimeline(0, aiPolice: true);
        Assert.That(t.Update(1000, Input(120, inPlace: false, policeBehind: -60), Police), Is.EqualTo(PursuitEvent.None), "still fast: the player can pass it");
        Assert.That(t.Update(2000, Input(15, inPlace: false, policeBehind: -80), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(3000, Input(3, policeBehind: -110), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(t.Update(4000, Input(0, policeBehind: -140), Police), Is.EqualTo(PursuitEvent.Cancelled), "2 s ahead beyond reach of a slow player");

        // A little past the player (within reach): it stops where it is, the stop goes on
        var near = new PursuitTimeline(0, aiPolice: true);
        near.Update(1000, Input(0, distance: 25, policeBehind: -25), Police);
        Assert.That(near.Update(4000, Input(0, distance: 25, policeBehind: -25), Police), Is.EqualTo(PursuitEvent.StopConfirmed));
        Assert.That(near.Update(5000, Input(0, distance: 25, policeStopped: true, policeBehind: -25), Police), Is.EqualTo(PursuitEvent.None));
        Assert.That(near.Update(10_000, Input(0, distance: 25, policeStopped: true, policeBehind: -25), Police), Is.EqualTo(PursuitEvent.Ticket));

        // Police players are never cancelled this way (they can turn)
        var player = new PursuitTimeline(0);
        Assert.That(player.Update(1000, Input(0, inPlace: false, policeBehind: -200), Police), Is.EqualTo(PursuitEvent.AskMoveOver));
        Assert.That(player.Update(5000, Input(0, inPlace: false, policeBehind: -200), Police), Is.EqualTo(PursuitEvent.None));
    }

    private static MeasureInput Measure(float kph, float gap, bool present = true, bool alive = true) => new(present, alive, kph, gap);

    [Test]
    public void Measurement_StartsOnlyAboveTheCap()
    {
        // The radar starts it (SpeedWatch: above the cap within range for DetectSeconds), and it needs the speed all the time
        var w = new SpeedWatch();
        Assert.That(w.Update(0, 180, true, Police), Is.False);
        Assert.That(w.Update(5000, 180, true, Police), Is.False, "at the cap is not above it");
        var m = new SpeedMeasurement(0);
        Assert.That(m.Update(100, Measure(175, -40), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(m.End, Is.EqualTo(MeasureEnd.SlowedDown));
        Assert.That(m.MeasuredKph, Is.EqualTo(0));
    }

    [Test]
    public void Measurement_CompletesAfterFollowingAtASteadyDistance_WithTheLowestSpeed()
    {
        var m = new SpeedMeasurement(0);
        // The player passes the police car at 260 km/h: right behind it for a moment, the distance growing fast
        Assert.That(m.Update(0, Measure(260, -30), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(500, Measure(260, 5), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(1000, Measure(260, 25), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(1500, Measure(260, 45), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Following, Is.True);
        Assert.That(m.FollowMilliseconds(1500), Is.EqualTo(0), "not steady: starts over");
        Assert.That(m.Update(2000, Measure(250, 65), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(3000, Measure(240, 120), Police), Is.EqualTo(MeasureEvent.None), "out of the follow distance: catching up");
        Assert.That(m.Following, Is.False);

        // Caught up, the distance steady (55..65 m): the speed of that time only, its lowest
        Assert.That(m.Update(20_000, Measure(230, 65), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(21_000, Measure(214, 62), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(22_000, Measure(208, 58), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(23_000, Measure(221, 55), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.FollowMilliseconds(23_000), Is.EqualTo(3000));
        Assert.That(m.MeasuredKph, Is.EqualTo(208));
        Assert.That(m.Update(24_000, Measure(226, 57), Police), Is.EqualTo(MeasureEvent.Completed), "4 s");
        Assert.That(m.End, Is.EqualTo(MeasureEnd.Completed));
        Assert.That(m.MeasuredKph, Is.EqualTo(208), "the lowest speed of the follow, not the 260 km/h when it passed");
        Assert.That(m.Update(25_000, Measure(150, 57), Police), Is.EqualTo(MeasureEvent.None), "done");
    }

    [Test]
    public void Measurement_StartsOverWhenTheDistanceChanges()
    {
        var m = new SpeedMeasurement(0);
        m.Update(0, Measure(200, 40), Police);
        m.Update(2000, Measure(200, 48), Police);
        Assert.That(m.FollowMilliseconds(2000), Is.EqualTo(2000));
        // Falling back 16 m: not steady any more
        m.Update(3000, Measure(195, 56), Police);
        Assert.That(m.FollowMilliseconds(3000), Is.EqualTo(0));
        Assert.That(m.Update(6900, Measure(200, 60), Police), Is.EqualTo(MeasureEvent.None));
        Assert.That(m.Update(7000, Measure(200, 60), Police), Is.EqualTo(MeasureEvent.Completed));
        Assert.That(m.MeasuredKph, Is.EqualTo(195), "the lowest since the follow started over");

        // Too close is not following either (beside the player)
        var close = new SpeedMeasurement(0);
        close.Update(0, Measure(200, 5), Police);
        Assert.That(close.Following, Is.False);
    }

    [Test]
    public void Measurement_GivenUpQuietly()
    {
        // The player slows down below the cap while it is followed
        var slowed = new SpeedMeasurement(0);
        slowed.Update(0, Measure(200, 40), Police);
        Assert.That(slowed.Update(2000, Measure(178, 40), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(slowed.End, Is.EqualTo(MeasureEnd.SlowedDown));

        // Too fast to catch: the police car doesn't gain on the player for MeasureCatchSeconds
        var tooFast = new SpeedMeasurement(0);
        for (int s = 0; s < 20; s++)
            Assert.That(tooFast.Update(s * 1000, Measure(290, 100 + s * 10), Police), Is.EqualTo(MeasureEvent.None), $"{s} s");
        Assert.That(tooFast.Update(20_000, Measure(290, 300), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(tooFast.End, Is.EqualTo(MeasureEnd.TooFast));

        // Farther ahead than EscapeMeters
        var far = new SpeedMeasurement(0);
        Assert.That(far.Update(1000, Measure(250, 601), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(far.End, Is.EqualTo(MeasureEnd.TooFast));

        // The player left, or the police car is gone
        var lost = new SpeedMeasurement(0);
        Assert.That(lost.Update(1000, Measure(250, 50, present: false), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(lost.End, Is.EqualTo(MeasureEnd.Lost));
        Assert.That(new SpeedMeasurement(0).Update(1000, Measure(250, 50, alive: false), Police), Is.EqualTo(MeasureEvent.Abandoned));
    }

    [Test]
    public void CloseStates_PoliceOnDutyStaysOnlyAgainstOrdinaryTraffic()
    {
        Assert.That(AssettoServer.Server.EntryCar.RemovesCloseState(thisOnDuty: false, otherOnDuty: false), Is.True, "two ordinary states: the usual rule");
        Assert.That(AssettoServer.Server.EntryCar.RemovesCloseState(thisOnDuty: true, otherOnDuty: false), Is.False, "the police car on duty stays");
        Assert.That(AssettoServer.Server.EntryCar.RemovesCloseState(thisOnDuty: false, otherOnDuty: true), Is.True, "the traffic state next to it goes");
        Assert.That(AssettoServer.Server.EntryCar.RemovesCloseState(thisOnDuty: true, otherOnDuty: true), Is.True, "two on duty: one of them still goes");
    }

    [Test]
    public void Measurement_PlayerFallingBehindThePoliceCarIsNoProgress()
    {
        // The police car cruises faster than the speeding player behind it: the gap grows more negative, never a gain
        var behind = new SpeedMeasurement(0);
        for (int s = 0; s < 20; s++)
            Assert.That(behind.Update(s * 1000, Measure(200, -20 - s * 10), Police), Is.EqualTo(MeasureEvent.None), $"{s} s");
        Assert.That(behind.Update(20_000, Measure(200, -220), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(behind.End, Is.EqualTo(MeasureEnd.TooFast), "no gain for MeasureCatchSeconds");

        // Farther behind the police car than EscapeMeters
        var far = new SpeedMeasurement(0);
        Assert.That(far.Update(1000, Measure(200, -601), Police), Is.EqualTo(MeasureEvent.Abandoned));
        Assert.That(far.End, Is.EqualTo(MeasureEnd.Lost));

        // Behind the police car but coming closer (the police car lets it come): progress
        var closing = new SpeedMeasurement(0);
        float gap = -100;
        for (int s = 0; s <= 30; s++) Assert.That(closing.Update(s * 1000, Measure(200, gap += 4), Police), Is.EqualTo(MeasureEvent.None), $"closing {s} s");
    }

    [Test]
    public void Measurement_KeepsCatchingUpWhileItGains()
    {
        // The police car falls back while it accelerates, then gains slowly: never 20 s without getting 5 m closer
        var m = new SpeedMeasurement(0);
        float gap = 0;
        for (int s = 0; s <= 15; s++) Assert.That(m.Update(s * 1000, Measure(250, gap = 20 + s * 16), Police), Is.EqualTo(MeasureEvent.None), $"falling back {s} s");
        for (int s = 16; s <= 70; s++) Assert.That(m.Update(s * 1000, Measure(250, gap -= 3.5f), Police), Is.EqualTo(MeasureEvent.None), $"gaining {s} s");
        Assert.That(gap, Is.LessThan(Police.MeasureMaxMeters));
        Assert.That(m.Following, Is.True);
    }

    [Test]
    public void Store_RoundTrip_AndABrokenFileIsKeptAside()
    {
        string dir = Path.Join(Path.GetTempPath(), "acg-driving-" + Guid.NewGuid().ToString("N"));
        string path = Path.Join(dir, "driving.json");
        try
        {
            Assert.That(DrivingStore.Load(path).Drivers, Is.Empty, "no file yet");

            var data = new DrivingData();
            data.Drivers["76561198000000001"] = new DriverRecord { Name = "Taro", Points = 42, Money = 1234, Km = 12.5, Tiers = { "B" } };
            data.Laps[DrivingStore.LapKey("shutoko", "main", "ks_toyota_gt86")] = new() { ["76561198000000001"] = new LapRecord { Name = "Taro", Ms = 83_456 } };
            data.PendingDrivers.Add("76561198000000001");
            data.PendingLaps.Add("shutoko|main|ks_toyota_gt86\t76561198000000001");
            data.RankingServerId = "shutoko-1";
            DrivingStore.Save(path, data);
            Assert.That(File.Exists(path + ".tmp"), Is.False);

            var read = DrivingStore.Load(path);
            var r = read.Drivers["76561198000000001"];
            Assert.That((r.Name, r.Points, r.Money, r.Km, r.Tiers.Single()), Is.EqualTo(("Taro", 42, 1234L, 12.5, "B")));
            Assert.That(read.Laps["shutoko|main|ks_toyota_gt86"]["76561198000000001"].Ms, Is.EqualTo(83_456));
            Assert.That(read.PendingDrivers, Is.EqualTo(new[] { "76561198000000001" }), "unreported changes survive a restart");
            Assert.That(read.PendingLaps, Is.EqualTo(new[] { "shutoko|main|ks_toyota_gt86\t76561198000000001" }));
            Assert.That(read.RankingServerId, Is.EqualTo("shutoko-1"));

            File.WriteAllText(path, "{ broken");
            Assert.That(DrivingStore.Load(path).Drivers, Is.Empty);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(Directory.GetFiles(dir, "driving.json.bad-*"), Has.Length.EqualTo(1));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public void Messages_FollowTheLanguageAndTheTrafficSide()
    {
        Assert.That(new DrivingMessages("ja").StopRequest(203.4f, 180), Is.EqualTo("【警察】速度超過です（測定 203 km/h、上限 180 km/h）。左に寄せて止まってください。"));
        Assert.That(new DrivingMessages("en", slowSideLeft: false).StopRequest(212, 180),
            Is.EqualTo("[Police] Speeding: measured 212 km/h (limit 180 km/h). Pull over to the right and stop."));
        Assert.That(new DrivingMessages("en", slowSideLeft: false).MoveOver(), Is.EqualTo("[Police] Stop in the rightmost lane or on the shoulder."));
        Assert.That(new DrivingMessages("ja").Ticket(203, 180, 30, 25000, 270), Does.Contain("測定 203 km/h、上限 180 km/h").And.Contain("反則金 25,000 円"));
        Assert.That(new DrivingMessages("ja").StopCancelled(), Does.Contain("取り消します").And.Contain("反則はありません"));
    }

    [Test]
    public void Tiers_BoughtClassOpensItAndTheOnesBelow()
    {
        var tiers = P.Tiers;
        var r = new DriverRecord { Money = 60_000 };
        Assert.That(TierRules.HasAccess(r, tiers, null), Is.True, "slot without a class");
        Assert.That(TierRules.HasAccess(r, tiers, "x"), Is.True, "unknown class: open");
        Assert.That(TierRules.HasAccess(r, tiers, "c"), Is.True, "free class, any case");
        Assert.That(TierRules.HasAccess(r, tiers, "B"), Is.False);
        Assert.That(TierRules.HasAccess(null, tiers, "B"), Is.False, "first visit");
        Assert.That((TierRules.Name(tiers, " a "), TierRules.Name(tiers, "x"), TierRules.Name(tiers, null)), Is.EqualTo(("A", (string?)null, (string?)null)),
            "the HUD's class box: the list's spelling, none for a class not in the list");

        Assert.That(TierRules.Buy(r, tiers, "a", out _), Is.EqualTo(BuyResult.NotEnoughMoney));
        Assert.That(TierRules.Buy(r, tiers, "z", out _), Is.EqualTo(BuyResult.UnknownTier));
        Assert.That(TierRules.Buy(r, tiers, "b", out var bought), Is.EqualTo(BuyResult.Bought));
        Assert.That((bought!.Id, r.Money, r.Tiers.Single()), Is.EqualTo(("B", 10_000L, "B")));
        Assert.That(TierRules.Buy(r, tiers, "B", out _), Is.EqualTo(BuyResult.AlreadyOwned));
        Assert.That(TierRules.Buy(r, tiers, "C", out _), Is.EqualTo(BuyResult.AlreadyOwned), "free");

        r.Tiers = ["S"];
        Assert.That(TierRules.HasAccess(r, tiers, "A"), Is.True, "S opens A and B");
        Assert.That(TierRules.HasAccess(r, tiers, "B"), Is.True);
    }

    [Test]
    public void PoliceReward_DailyCapAndSameDriver()
    {
        var p = new PoliceParams { PlayerTicketsPerDay = 2 };
        var police = new DriverRecord();
        Assert.That(DrivingRules.RewardPolice(police, Now, false, p), Is.EqualTo((10, 5000L)));
        Assert.That(DrivingRules.RewardPolice(police, Now, true, p), Is.EqualTo((0, 0L)), "same driver again");
        Assert.That(DrivingRules.RewardPolice(police, Now, false, p), Is.EqualTo((10, 5000L)));
        Assert.That(DrivingRules.RewardPolice(police, Now, false, p), Is.EqualTo((0, 0L)), "2 a day");
        Assert.That(DrivingRules.RewardPolice(police, Now + DrivingRules.DayMs, false, p), Is.EqualTo((10, 5000L)), "next day");
        Assert.That(police.PoliceTickets, Is.EqualTo(5), "every ticket counts");
        Assert.That(police.Points, Is.EqualTo(30));
    }

    [Test]
    public void PoliceContact_SuspendsLongerWhenAlreadySuspended()
    {
        var police = new DriverRecord { Points = 500, Km = 100 };
        Assert.That(DrivingRules.PoliceContact(police, Now, P), Is.EqualTo(15), "first contact: 15 min");
        Assert.That(police.PoliceSuspendedUntil, Is.EqualTo(Now + 15 * 60_000));
        Assert.That(police.Points, Is.EqualTo(450));
        Assert.That(DrivingRules.License(police, Now, P), Is.EqualTo(LicenseColor.Blue), "no longer gold");
        Assert.That(DrivingRules.PoliceContact(police, Now + 60_000, P), Is.EqualTo(30), "again while suspended: twice as long, no kick");
        Assert.That(police.PoliceSuspendedUntil, Is.EqualTo(Now + 60_000 + 30 * 60_000));
        Assert.That(DrivingRules.PoliceContact(police, Now + 40 * 60_000, P), Is.EqualTo(15), "after the suspension");
    }

    [Test]
    public void RankingProtocol_HashesSteamIdsAndSignsReports()
    {
        // Same vectors as the ranking server's tests (Python hmac)
        Assert.That(RankingProtocol.DriverId("official-salt-0123456789", 76561198000000001), Is.EqualTo("e8ffe19b452148d111e8da4e7b666e6b"));
        string body = RankingProtocol.Serialize(new RankingReport());
        Assert.That(body, Is.EqualTo("{\"drivers\":[],\"laps\":[]}"));
        Assert.That(RankingProtocol.Sign("server-key-0123456789abcdef", "shutoko-1", 1_800_000_000_000, body),
            Is.EqualTo("3600a76beda2c36e0a0701abdf3237a7e99bd3a83a2d96a26b6f26aa93c50cef"));

        string withData = RankingProtocol.Serialize(new RankingReport
        {
            Drivers = { new RankingDriver { Id = "ab", Name = "Taro", Points = 5, Km = 1.5, License = "blue" } },
            Laps = { new RankingLap { Id = "ab", Name = "Taro", Track = "t", Layout = "l", Car = "c", Ms = 1000, At = 2 } }
        });
        Assert.That(withData, Does.Contain("\"lastSeenAt\":0").And.Contain("\"ms\":1000").And.Contain("\"license\":\"blue\""));
    }

    [Test]
    public void DriverType_Police_IsOnlyPickedWhenItIsTheOnlyTag()
    {
        Assert.That(AiDriverTypes.Parse("police"), Is.EqualTo(new[] { AiDriverType.Police }));
        Assert.That(AiDriverTypes.Name(AiDriverType.Police), Is.EqualTo("police"));
        var p = new DriverTypeParams();
        Assert.That(AiDriverTypes.Pick([AiDriverType.Police], p, 0.5f), Is.EqualTo(AiDriverType.Police));
        for (float r = 0; r < 1; r += 0.05f)
            Assert.That(AiDriverTypes.Pick([AiDriverType.Normal, AiDriverType.Police], p, r), Is.EqualTo(AiDriverType.Normal), "share 0");
    }
}
