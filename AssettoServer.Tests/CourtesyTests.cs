using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Tests;

/// <summary>
/// Thank-you hazards (Driving.Courtesy) on the PoliceSimulation road with scripted players and the real AI: lane 0 (z = 0)
/// is the slow lane, lane i at z = i * 3 m. The players' hazards come with their position updates (status flags)
/// </summary>
public class CourtesyTests
{
    private const ulong Guid1 = 76561190000000001, Guid2 = 76561190000000002, Guid3 = 76561190000000003;

    private static PoliceSimulation Sim(Action<ACExtraConfiguration>? configure = null) => new(3, e =>
    {
        e.Driving.Closures.Enabled = false;
        configure?.Invoke(e);
    }) { RunCourtesy = true };

    private static PolicePlayer Player(PoliceSimulation sim, float z, float x, float kph, ulong guid)
    {
        var player = sim.AddPlayer(z, x, kph, guid);
        sim.ActivateHud(player);
        return player;
    }

    /// <summary>The player moves to <paramref name="z"/>; runs until it is near the middle of that lane (the lane change counts)</summary>
    private static void ChangeLane(PoliceSimulation sim, PolicePlayer player, float z)
    {
        player.TargetZ = z;
        sim.Run(5, () => MathF.Abs(player.Z - z) < 0.5f);
        Assert.That(player.Z, Is.EqualTo(z).Within(0.5f), "changed lanes");
    }

    /// <summary>Hazards on <paramref name="after"/> s from now for <paramref name="seconds"/> s, then 5 s more</summary>
    private static void Hazards(PoliceSimulation sim, PolicePlayer player, float after = 1, float seconds = 2)
    {
        sim.Run(after);
        player.Hazards = true;
        sim.Run(seconds);
        player.Hazards = false;
        sim.Run(5);
    }

    private static List<HudToastPacket> Toasts(PolicePlayer player, HudToastKind kind) =>
        player.Toasts.Where(t => t.Packet.Kind == kind).Select(t => t.Packet).ToList();

    private static bool HazardsOn(AiState ai) => (ai.Status.StatusFlag & CarStatusFlags.HazardsOn) != 0;

    // Let in --------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A player moves into the lane of another player 25 m ahead of it and thanks with the hazards: +1 pt for the thanker
    /// (blue toast naming the other), +2 pt and 200 Cr for the one that let it in (toast naming the thanker)
    /// </summary>
    [Test]
    public void LetIn_ByAPlayer_BothRewarded()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);

        var thanks = Toasts(mover, HudToastKind.Courtesy);
        Assert.That(thanks, Has.Count.EqualTo(1));
        Assert.That((thanks[0].Points, thanks[0].Other, thanks[0].Flags), Is.EqualTo((1, follower.Car.SessionId, HudToastFlags.Player)));
        var thanked = Toasts(follower, HudToastKind.CourtesyThanked);
        Assert.That(thanked, Has.Count.EqualTo(1));
        Assert.That((thanked[0].Points, thanked[0].Money, thanked[0].Other, thanked[0].Flags), Is.EqualTo((2, 200, mover.Car.SessionId, HudToastFlags.Player)));
        Assert.That(follower.Toasts, Has.Count.EqualTo(1));
        Assert.That(mover.Toasts, Has.Count.EqualTo(1));
    }

    /// <summary>A player let in by an AI car thanks it: +1 pt, the toast without a name</summary>
    [Test]
    public void LetIn_ByAnAiCar_TheThankerGetsAPoint()
    {
        using var sim = Sim(e => e.AiParams.LaneChanges.Enabled = false);
        var ai = sim.AddAi(1, 1000, AiDriverType.Normal);
        sim.Run(1);
        var mover = Player(sim, 0, ai.Status.Position.X + 30, ai.CurrentSpeed * 3.6f, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);

        var thanks = Toasts(mover, HudToastKind.Courtesy);
        Assert.That(thanks, Has.Count.EqualTo(1));
        Assert.That((thanks[0].Points, thanks[0].Other, thanks[0].Flags), Is.EqualTo((1, (byte)255, HudToastFlags.None)));
    }

    /// <summary>The car behind had to brake hard: a cut-in, no thanks counted</summary>
    [Test]
    public void LetIn_NotACutIn()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        ChangeLane(sim, mover, 3);
        follower.DesiredSpeed = 40 / 3.6f;
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    /// <summary>More than 40 m behind: nobody let the player in</summary>
    [Test]
    public void LetIn_OnlyWithACarClosingBehind()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1060, 80, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    /// <summary>
    /// The car behind was catching up (105 km/h behind 80 km/h): the player moved over in front of it, nobody let it in,
    /// even though the car behind slows down only gently
    /// </summary>
    [Test]
    public void LetIn_NotWhenTheCarBehindIsCatchingUp()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 105, Guid2);
        var mover = Player(sim, 0, 1035, 80, Guid1);
        follower.BrakeMs2 = 3;
        ChangeLane(sim, mover, 3);
        Assert.That(mover.X - follower.X, Is.InRange(5, 40), "moved over in front of it");
        follower.DesiredSpeed = 80 / 3.6f;
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    /// <summary>
    /// The car behind drifted toward the player's lane without leaving its own (1.4 m from the middle of the player's
    /// lane, the middle of the other 1.6 m away): when the player moves to the other lane, it made way, it wasn't let in
    /// </summary>
    [Test]
    public void LetIn_NotTheCarBehindInTheLaneItLeaves()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 6, 1025, 80, Guid1);
        sim.Run(1);
        follower.TargetZ = 4.6f;
        sim.Run(2);
        Assert.That(follower.Z, Is.EqualTo(4.6f).Within(0.05f));
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    // Made way --------------------------------------------------------------------------------------------------------

    /// <summary>The slower car ahead leaves the player's lane, the player passes it and thanks it</summary>
    [Test]
    public void MadeWay_ThePlayerPassesAndThanks()
    {
        using var sim = Sim();
        var faster = Player(sim, 3, 1000, 100, Guid1);
        var slower = Player(sim, 3, 1045, 70, Guid2);
        ChangeLane(sim, slower, 0);
        Assert.That(faster.X, Is.LessThan(slower.X), "not passed yet");
        sim.Run(15, () => faster.X > slower.X + 5);
        Hazards(sim, faster);

        var thanks = Toasts(faster, HudToastKind.Courtesy);
        Assert.That(thanks, Has.Count.EqualTo(1));
        Assert.That(thanks[0].Other, Is.EqualTo(slower.Car.SessionId));
        Assert.That(Toasts(slower, HudToastKind.CourtesyThanked), Has.Count.EqualTo(1));
    }

    /// <summary>The hazards before the pass don't thank for the way made</summary>
    [Test]
    public void MadeWay_HazardsBeforeThePassDoNotCount()
    {
        using var sim = Sim();
        var faster = Player(sim, 3, 1000, 100, Guid1);
        var slower = Player(sim, 3, 1045, 70, Guid2);
        ChangeLane(sim, slower, 0);
        faster.Hazards = true;
        sim.Run(1.5f);
        faster.Hazards = false;
        Assert.That(faster.X, Is.LessThan(slower.X), "the hazards ended before the pass");
        sim.Run(15);
        Assert.That(faster.X, Is.GreaterThan(slower.X + 20));
        Assert.That(faster.Toasts, Is.Empty);
    }

    // Limits ---------------------------------------------------------------------------------------------------------------

    [TestCase(1f, 2f, true)]
    [TestCase(1f, 0.5f, false)]
    [TestCase(1f, 5f, false)]
    [TestCase(7f, 2f, false)]
    public void Hazards_OneToFourSecondsWithinSixSeconds(float after, float seconds, bool counted)
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover, after, seconds);
        Assert.That(Toasts(mover, HudToastKind.Courtesy), Has.Count.EqualTo(counted ? 1 : 0));
        Assert.That(Toasts(follower, HudToastKind.CourtesyThanked), Has.Count.EqualTo(counted ? 1 : 0));
    }

    [Test]
    public void Limits_NotBelow30Kph()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 25, Guid2);
        var mover = Player(sim, 0, 1012, 25, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    [Test]
    public void Limits_NotAfterAContactBetweenThem()
    {
        using var sim = Sim();
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        sim.Courtesy.Contact(mover.Car, follower.Car, sim.Now);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        Assert.That(mover.Toasts, Is.Empty);
        Assert.That(follower.Toasts, Is.Empty);
    }

    /// <summary>The same two cars once in 3 minutes (0: every time)</summary>
    [TestCase(3f, 1)]
    [TestCase(0f, 2)]
    public void Limits_TheSamePairOnceIn3Minutes(float minutes, int expected)
    {
        using var sim = Sim(e => e.Driving.Courtesy.SamePairMinutes = minutes);
        var follower = Player(sim, 3, 1000, 80, Guid2);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        ChangeLane(sim, mover, 0);
        sim.Run(2);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        Assert.That(Toasts(mover, HudToastKind.Courtesy), Has.Count.EqualTo(expected));
        Assert.That(Toasts(follower, HudToastKind.CourtesyThanked), Has.Count.EqualTo(expected));
    }

    /// <summary>At most MaxPerHour thanks given by a player in an hour</summary>
    [TestCase(1, 1)]
    [TestCase(10, 2)]
    public void Limits_MaxPerHour(int perHour, int expected)
    {
        using var sim = Sim(e => e.Driving.Courtesy.MaxPerHour = perHour);
        Player(sim, 3, 1000, 80, Guid2);
        Player(sim, 6, 1000, 80, Guid3);
        var mover = Player(sim, 0, 1025, 80, Guid1);
        ChangeLane(sim, mover, 3);
        Hazards(sim, mover);
        ChangeLane(sim, mover, 6);
        Hazards(sim, mover);
        Assert.That(Toasts(mover, HudToastKind.Courtesy), Has.Count.EqualTo(expected));
    }

    [Test]
    public void Settings_Off()
    {
        using var sim = Sim(e => e.Driving.Courtesy.Enabled = false);
        Assert.That(sim.Courtesy.Enabled, Is.False);
        using var on = Sim();
        Assert.That(on.Courtesy.Enabled, Is.True);
    }

    // AI cars that thank -------------------------------------------------------------------------------------------------

    /// <summary>
    /// An AI car held up by a slow car in the slow lane moves out in front of a player who keeps 25 m behind it (lets it
    /// in): it flashes its hazards (while driving, not the slow-speed hazards) and the player gets +1 pt with a toast
    /// without a name
    /// </summary>
    [Test]
    public void AiCar_LetInByAPlayer_FlashesItsHazards()
    {
        using var sim = Sim();
        var ai = sim.AddAi(0, 1000, AiDriverType.Normal);
        Player(sim, 0, 1070, 55, Guid3);
        sim.Run(0.5f);
        var player = Player(sim, 3, ai.Status.Position.X - 25, ai.CurrentSpeed * 3.6f, Guid2);
        // Never brakes hard (it lets the car in)
        player.BrakeMs2 = 3;
        float startZ = ai.Status.Position.Z;
        bool flashed = false;
        long flashedAt = -1;
        sim.Run(60, () =>
        {
            player.DesiredSpeed = MathF.Max(0, ai.CurrentSpeed + (ai.Status.Position.X - 25 - player.X) * 0.3f);
            if (HazardsOn(ai) && ai.CurrentSpeed > 25 / 3.6f && flashedAt < 0)
            {
                flashed = true;
                flashedAt = sim.Now;
            }
            return flashed && sim.Now > flashedAt + 3000;
        });
        Assert.That(flashed, Is.True, "hazards while driving");
        Assert.That(startZ, Is.EqualTo(0).Within(0.3f));
        Assert.That(ai.Status.Position.Z, Is.EqualTo(3).Within(0.3f), "moved out in front of the player");
        Assert.That(HazardsOn(ai), Is.False, "two flashes only");
        var thanked = Toasts(player, HudToastKind.CourtesyThanked);
        Assert.That(thanked, Has.Count.EqualTo(1));
        Assert.That((thanked[0].Points, thanked[0].Money, thanked[0].Other, thanked[0].Flags), Is.EqualTo((1, 0, (byte)255, HudToastFlags.None)));
    }

    [Test]
    public void AiCar_JerksAndClosureCarsNeverThank()
    {
        using var sim = new PoliceSimulation(3, e => e.Driving.Closures.IntervalMinMinutes = e.Driving.Closures.IntervalMaxMinutes = 10_000);
        Assert.That(sim.AddAi(1, 1000, AiDriverType.Normal).CanThank, Is.True);
        Assert.That(sim.AddAi(1, 1200, AiDriverType.Jerk).CanThank, Is.False);
        var breakdown = sim.AddIdleAi(AiDriverType.Normal);
        Assert.That(breakdown.CanThank, Is.False, "not on the road");
        Assert.That(sim.Closures.TryStart(ClosureKind.Breakdown, sim.PointAt(0, 3000), sim.Now, out _), Is.Not.Null);
        Assert.That(breakdown.CanThank, Is.False);
    }
}
