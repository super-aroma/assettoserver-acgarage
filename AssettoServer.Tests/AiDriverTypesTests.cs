using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

public class AiDriverTypesTests
{
    private static readonly DriverTypeParams Params = new();

    [Test]
    public void Parse_ReadsNamesInAnyCase_SkipsUnknownAndDuplicates()
    {
        Assert.That(AiDriverTypes.Parse("reserved,normal,fast,sunday,jerk"),
            Is.EqualTo(new[] { AiDriverType.Reserved, AiDriverType.Normal, AiDriverType.Fast, AiDriverType.Sunday, AiDriverType.Jerk }));
        Assert.That(AiDriverTypes.Parse(" Fast , JERK,fast,ambulance "), Is.EqualTo(new[] { AiDriverType.Fast, AiDriverType.Jerk }));
        Assert.That(AiDriverTypes.Parse(""), Is.Empty);
        Assert.That(AiDriverTypes.Parse(null), Is.Empty);
        Assert.That(AiDriverTypes.Name(AiDriverType.Sunday), Is.EqualTo("sunday"));
    }

    [Test]
    public void Pick_NoTags_IsNormal()
    {
        Assert.That(AiDriverTypes.Pick([], Params, 0.99f), Is.EqualTo(AiDriverType.Normal));
    }

    [Test]
    public void Pick_SingleTag_IsThatType()
    {
        for (float r = 0; r < 1; r += 0.1f)
            Assert.That(AiDriverTypes.Pick([AiDriverType.Reserved], Params, r), Is.EqualTo(AiDriverType.Reserved));
    }

    [Test]
    public void Police_OnlyWhereItStopsPlayers_ElsewhereNormalTraffic()
    {
        Assert.That(AiDriverTypes.Effective(AiDriverTypes.Pick([AiDriverType.Police], Params, 0.5f), policeEnabled: true), Is.EqualTo(AiDriverType.Police));
        Assert.That(AiDriverTypes.Effective(AiDriverTypes.Pick([AiDriverType.Police], Params, 0.5f), policeEnabled: false), Is.EqualTo(AiDriverType.Normal),
            "not an official server: a police slot is ordinary traffic");
        foreach (var type in new[] { AiDriverType.Normal, AiDriverType.Reserved, AiDriverType.Fast, AiDriverType.Sunday, AiDriverType.Jerk })
            Assert.That(AiDriverTypes.Effective(type, policeEnabled: false), Is.EqualTo(type), "the other types work everywhere");
    }

    [Test]
    public void Work_ATagForRoadworks_OrdinaryTrafficOtherwise()
    {
        Assert.That(AiDriverTypes.Parse("work"), Is.EqualTo(new[] { AiDriverType.Work }));
        Assert.That(AiDriverTypes.Name(AiDriverType.Work), Is.EqualTo("work"));
        Assert.That(AiDriverTypes.Effective(AiDriverType.Work, policeEnabled: true), Is.EqualTo(AiDriverType.Normal));
        Assert.That(AiDriverTypes.Effective(AiDriverType.Work, policeEnabled: false), Is.EqualTo(AiDriverType.Normal));
    }

    [Test]
    public void Pick_FollowsSharesAmongTheAllowedTypes()
    {
        AiDriverType[] all = [AiDriverType.Reserved, AiDriverType.Normal, AiDriverType.Fast, AiDriverType.Sunday, AiDriverType.Jerk];
        var counts = new Dictionary<AiDriverType, int>();
        const int n = 10000;
        for (int i = 0; i < n; i++)
        {
            var type = AiDriverTypes.Pick(all, Params, (i + 0.5f) / n);
            counts[type] = counts.GetValueOrDefault(type) + 1;
        }

        // default shares: 35 / 40 / 12 / 10 / 3 %
        Assert.That(counts[AiDriverType.Reserved], Is.EqualTo(3500).Within(2));
        Assert.That(counts[AiDriverType.Normal], Is.EqualTo(4000).Within(2));
        Assert.That(counts[AiDriverType.Fast], Is.EqualTo(1200).Within(2));
        Assert.That(counts[AiDriverType.Sunday], Is.EqualTo(1000).Within(2));
        Assert.That(counts[AiDriverType.Jerk], Is.EqualTo(300).Within(2));

        // only fast and jerk allowed: 12 : 3
        int fast = 0;
        for (int i = 0; i < n; i++)
            if (AiDriverTypes.Pick([AiDriverType.Fast, AiDriverType.Jerk], Params, (i + 0.5f) / n) == AiDriverType.Fast) fast++;
        Assert.That(fast, Is.EqualTo(8000).Within(2));
    }

    [Test]
    public void Pick_ZeroShares_GivesEqualChances()
    {
        var p = new DriverTypeParams();
        p.Fast.Share = 0;
        p.Jerk.Share = 0;
        Assert.That(AiDriverTypes.Pick([AiDriverType.Fast, AiDriverType.Jerk], p, 0.2f), Is.EqualTo(AiDriverType.Fast));
        Assert.That(AiDriverTypes.Pick([AiDriverType.Fast, AiDriverType.Jerk], p, 0.7f), Is.EqualTo(AiDriverType.Jerk));
    }

    [Test]
    public void PressedDesiredSpeed_RisesGraduallyUpToTheCap()
    {
        const float kmh100 = 100 / 3.6f;
        // 2 km/h per second, at most +40 km/h, cap 140 km/h
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 0, 40, 2, 140) * 3.6f, Is.EqualTo(100).Within(0.01));
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 5, 40, 2, 140) * 3.6f, Is.EqualTo(110).Within(0.01));
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 20, 40, 2, 140) * 3.6f, Is.EqualTo(140).Within(0.01));
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 60, 40, 2, 140) * 3.6f, Is.EqualTo(140).Within(0.01));
        // a smaller boost (Sunday driver)
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 60, 8, 2, 140) * 3.6f, Is.EqualTo(108).Within(0.01));
        // the cap stops a faster start
        Assert.That(AiDriverTypes.PressedDesiredSpeed(130 / 3.6f, 60, 40, 2, 140) * 3.6f, Is.EqualTo(140).Within(0.01));
        // already above the cap: unchanged, never slowed down
        Assert.That(AiDriverTypes.PressedDesiredSpeed(150 / 3.6f, 60, 40, 2, 140) * 3.6f, Is.EqualTo(150).Within(0.01));
        // no boost
        Assert.That(AiDriverTypes.PressedDesiredSpeed(kmh100, 60, 0, 2, 140) * 3.6f, Is.EqualTo(100).Within(0.01));
    }

    [Test]
    public void SignalDetector_CountsHornAndFlashEdges()
    {
        const CarStatusFlags lowBeam = CarStatusFlags.LightsOn | CarStatusFlags.HighBeamsOff;
        const CarStatusFlags highBeam = CarStatusFlags.LightsOn;

        var d = new AiSignalDetector();
        d.Sample(100, lowBeam);
        Assert.That(d.LastSignal, Is.EqualTo(0), "the first sample is only the starting state");
        d.Sample(200, lowBeam);
        Assert.That(d.LastSignal, Is.EqualTo(0));
        d.Sample(300, highBeam);
        Assert.That(d.LastSignal, Is.EqualTo(300), "high beam on");
        d.Sample(400, lowBeam);
        Assert.That(d.LastSignal, Is.EqualTo(400), "high beam off again");
        d.Sample(500, lowBeam);
        Assert.That(d.LastSignal, Is.EqualTo(400));
        d.Sample(600, lowBeam | CarStatusFlags.Horn);
        Assert.That(d.LastSignal, Is.EqualTo(600), "horn");
        Assert.That(d.SignalledSince(550), Is.True);
        Assert.That(d.SignalledSince(700), Is.False);

        // lights off, flash from off
        var off = new AiSignalDetector();
        off.Sample(0, 0);
        off.Sample(100, 0);
        Assert.That(off.LastSignal, Is.EqualTo(0));
        off.Sample(200, highBeam);
        Assert.That(off.LastSignal, Is.EqualTo(200));

        // driving with the high beam on is not a stream of signals
        var on = new AiSignalDetector();
        on.Sample(0, highBeam);
        on.Sample(100, highBeam);
        on.Sample(200, highBeam);
        Assert.That(on.LastSignal, Is.EqualTo(0));
    }

    [Test]
    public void Tailgate_FlashesThenHonksThenPasses()
    {
        var p = new TailgatingParams { FlashAfterSeconds = 2.5f, HornAfterSeconds = 6, UndertakeAfterSeconds = 8 };
        var leader = new object();
        var t = new AiTailgate();
        t.Update(1000, leader);
        Assert.That(t.Leader, Is.SameAs(leader));

        // nothing before FlashAfterSeconds (2.5 s)
        Assert.That(t.HighBeam(3499, p), Is.False);
        Assert.That(t.HasSignalled(3499, p), Is.False);
        // then rapid flashing (Tailgate_FlashesInRapidBursts), again FlashRepeatSeconds later
        Assert.That(t.HighBeam(3500, p), Is.True);
        Assert.That(t.HasSignalled(3500, p), Is.True);
        Assert.That(t.HighBeam(3500 + (long)(p.FlashRepeatSeconds * 1000), p), Is.True);

        // horn from 6 s for half a second
        Assert.That(t.Horn(6900, p), Is.False);
        Assert.That(t.Horn(7200, p), Is.True);
        Assert.That(t.Horn(7600, p), Is.False);

        // passing on the slow lane side from 8 s
        Assert.That(t.WantsUndertake(8900, p), Is.False);
        Assert.That(t.WantsUndertake(9000, p), Is.True);

        // the same car keeps the timeline, another car or none restarts it
        t.Update(9500, leader);
        Assert.That(t.Seconds(9500), Is.EqualTo(8.5f).Within(0.001));
        t.Update(9600, new object());
        Assert.That(t.Seconds(9600), Is.EqualTo(0));
        t.Update(9600 + AiTailgate.GraceMilliseconds + 1, null);
        Assert.That(t.Leader, Is.Null);
        Assert.That(t.HighBeam(20000, p), Is.False);
        Assert.That(t.WantsUndertake(20000, p), Is.False);
    }

    /// <summary>On and off times (ms) of the high beam from <paramref name="from"/> to <paramref name="to"/>, sampled every millisecond</summary>
    private static List<(long On, long Off)> Flashes(AiTailgate t, TailgatingParams p, long from, long to)
    {
        var flashes = new List<(long On, long Off)>();
        long on = -1;
        for (long now = from; now < to; now++)
        {
            bool highBeam = t.HighBeam(now, p);
            if (highBeam && on < 0) on = now;
            else if (!highBeam && on >= 0)
            {
                flashes.Add((on, now));
                on = -1;
            }
        }

        if (on >= 0) flashes.Add((on, to));
        return flashes;
    }

    [Test]
    public void Tailgate_FlashesInRapidBursts()
    {
        // 鬼パッシング: パッパッパッパッ…パッパッパッパッ, dark until the next round
        var p = new TailgatingParams
        {
            FlashAfterSeconds = 2, FlashRepeatSeconds = 3, FlashBurstCount = 4, FlashBurstsPerRound = 2,
            FlashOnSeconds = 0.12f, FlashOffSeconds = 0.12f, FlashBurstGapSeconds = 0.45f
        };
        var t = new AiTailgate();
        t.Update(1000, new object());

        // Rounds from 2 s after being held up (3000), every 3 s. A burst: 4 x 120 ms on with 120 ms off between them, 840 ms
        // from the first flash to the end of the last; the second burst 450 ms after the end of the first
        var expected = new List<(long On, long Off)>();
        foreach (long round in new long[] { 3000, 6000 })
        foreach (long burst in new long[] { 0, 840 + 450 })
        for (int flash = 0; flash < 4; flash++)
        {
            long on = round + burst + flash * 240;
            expected.Add((on, on + 120));
        }

        Assert.That(Flashes(t, p, 1000, 9000), Is.EqualTo(expected));
        Assert.That(t.HighBeam(8999, p), Is.False, "dark until the third round");
        Assert.That(t.HighBeam(9000, p), Is.True);

        // The round as a whole for the car ahead: from its first flash to the end of its last, the pause included
        Assert.That(t.Flashing(2999, p), Is.False);
        Assert.That(t.Flashing(3000, p), Is.True);
        Assert.That(t.Flashing(3000 + 840 + 200, p), Is.True, "between the bursts");
        Assert.That(t.Flashing(3000 + 2129, p), Is.True);
        Assert.That(t.Flashing(3000 + 2130, p), Is.False);
        Assert.That(t.Flashing(6000, p), Is.True);

        // Without a leader no flashing
        t.Update(6000 + AiTailgate.GraceMilliseconds + 1, null);
        Assert.That(t.HighBeam(9000, p), Is.False);
        Assert.That(t.Flashing(9000, p), Is.False);
    }

    /// <summary>
    /// The clients see an AI car only at the server's update rate: AiUpdater moves it and sets its status flags (high beam)
    /// in the main loop at CLIENT_SEND_INTERVAL_HZ, and the same loop sends it to every client within NetworkBubbleDistance
    /// at once (ACServer.MainLoop, ticks every 1000 / Hz ms: 55 ms at the 18 Hz of AC Garage, 50 ms at the 20 Hz default of
    /// AssettoServer; outside the bubble 4 Hz, too far away to matter). A flash of 80 ms gets one or two updates there: uneven,
    /// and gone with one lost packet. The defaults (120 ms) get at least two updates for every flash and every pause between
    /// two flashes, whatever the phase of the ticks, also with the timer jitter of Windows (about 15 ms) mostly.
    /// </summary>
    [TestCase(18)]
    [TestCase(20)]
    public void Tailgate_FlashesSurviveTheClientUpdateRate(int hz)
    {
        var p = new TailgatingParams();
        int interval = 1000 / hz;
        int flashes = p.FlashBurstCount * p.FlashBurstsPerRound;
        long round = (long)(p.FlashRepeatSeconds * 1000);
        long start = (long)(p.FlashAfterSeconds * 1000);

        for (int phase = 0; phase < interval; phase++)
        {
            var t = new AiTailgate();
            t.Update(0, new object());

            // Runs of equal high beam states in the updates of one round
            var runs = new List<(bool On, int Updates)>();
            for (long now = start + phase; now < start + round; now += interval)
            {
                bool on = t.HighBeam(now, p);
                if (runs.Count > 0 && runs[^1].On == on) runs[^1] = (on, runs[^1].Updates + 1);
                else runs.Add((on, 1));
            }

            Assert.That(runs.Count(r => r.On), Is.EqualTo(flashes), $"{hz} Hz, phase {phase} ms: every flash shows");
            Assert.That(runs.Min(r => r.Updates), Is.GreaterThanOrEqualTo(2), $"{hz} Hz, phase {phase} ms: two updates per flash and pause");
        }
    }

    [Test]
    public void Defaults_MatchTheIntendedTypes()
    {
        Assert.That(Params.Enabled, Is.True);
        Assert.That(Params.Normal.Yields, Is.True);
        Assert.That(Params.Sunday.YieldOnlyWhenSignalled, Is.True);
        Assert.That(Params.Jerk.Yields, Is.False);
        Assert.That(Params.Jerk.SpeedOffsetKph, Is.EqualTo(20));
        Assert.That(Params.Reserved.LaneBiasMs2, Is.GreaterThan(0), "keeps to the slow lane");
        Assert.That(Params.Fast.LaneBiasMs2, Is.LessThan(0), "keeps to the passing lane");
        Assert.That(Params.Sunday.LaneBiasMs2, Is.LessThan(0), "stays in the passing lane");
        Assert.That(new YieldParams().MaxSpeedKph, Is.EqualTo(140));
        // the jerk: flashes, honks and then passes on the slow side within a few seconds
        var tailgating = new TailgatingParams();
        Assert.That(tailgating.FlashAfterSeconds, Is.LessThan(tailgating.HornAfterSeconds));
        Assert.That(tailgating.HornAfterSeconds, Is.LessThan(tailgating.UndertakeAfterSeconds));
        Assert.That(tailgating.UndertakeAfterSeconds, Is.EqualTo(6));
        // rapid flashing in bursts, and flat out past the car it tailgated
        Assert.That(tailgating.FlashBurstCount * tailgating.FlashBurstsPerRound, Is.EqualTo(8));
        Assert.That(tailgating.PassAccelerationMs2, Is.GreaterThan(new AiParams().DefaultAcceleration));
    }
}
