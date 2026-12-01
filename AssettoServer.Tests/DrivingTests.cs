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

    private static PursuitInput Input(float kph, bool inPlace = true, float distance = 30, bool policeStopped = false, bool present = true, bool alive = true) =>
        new(present, alive, kph, inPlace, distance, policeStopped);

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
    public void Pursuit_TicketAfterTheLongestWait_WithoutThePoliceCar()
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
        Assert.That(new DrivingMessages("ja").StopRequest(203.4f), Is.EqualTo("【警察】速度超過（203 km/h）です。左に寄せて止まってください。"));
        Assert.That(new DrivingMessages("en", slowSideLeft: false).MoveOver(), Is.EqualTo("[Police] Stop in the rightmost lane or on the shoulder."));
        Assert.That(new DrivingMessages("ja").Ticket(203, 30, 25000, 270), Does.Contain("反則金 25,000 円"));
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
