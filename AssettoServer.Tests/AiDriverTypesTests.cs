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
        Assert.That(t.HighBeam(3000, p), Is.False);
        Assert.That(t.HasSignalled(3000, p), Is.False);
        // two short flashes: 0-0.25 s and 0.5-0.75 s after 2.5 s
        Assert.That(t.HighBeam(3600, p), Is.True);
        Assert.That(t.HighBeam(3850, p), Is.False);
        Assert.That(t.HighBeam(4100, p), Is.True);
        Assert.That(t.HighBeam(4400, p), Is.False);
        Assert.That(t.HasSignalled(3600, p), Is.True);
        // again FlashRepeatSeconds (4 s) later
        Assert.That(t.HighBeam(7600, p), Is.True);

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
    }
}
