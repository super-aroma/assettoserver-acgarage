using System.Numerics;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Driving;

namespace AssettoServer.Tests;

/// <summary>The police with the real AI on a straight three-lane road (PoliceSimulation): lane 0 is the slow lane, the shoulder left of it</summary>
public class PoliceSimulationTests
{
    private const string Request = "止まってください";
    private const string TicketText = "反則金";
    private const string CancelText = "取り消します";

    private static bool Said(PolicePlayer player, string text) => player.Chat.Any(c => c.Text.Contains(text));
    private static bool OnDuty(PoliceSimulation sim, AiState police) => sim.PoliceService.TryGetAssignment(police, out _);

    /// <summary>
    /// The player passes the unmarked police car at 210 km/h and keeps going: nothing is shown while the police car closes
    /// in and follows it; then the stop request with the measured speed. The player brakes hard onto the shoulder; the
    /// police car stays behind it (it used to pass a braking player and drive on), stops behind it, and the ticket comes
    /// with the police car there
    /// </summary>
    [Test]
    public void PassedAtSpeed_MeasuredByFollowing_ThenStopsBehindThePlayer()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 700, AiDriverType.Police);
        var player = sim.AddPlayer(6, 400, 210);
        sim.ActivateHud(player);
        player.ReactionSeconds = 0.5f;
        player.BrakeMs2 = 9;

        bool measured = false;
        sim.Run(90, () =>
        {
            measured |= sim.PoliceService.TryGetAssignment(police, out var a) && a.Phase == PursuitPhase.Measuring;
            return player.RequestedAt >= 0;
        });
        Assert.That(measured, Is.True, "measured first");
        Assert.That(player.RequestedAt, Is.GreaterThan(0), "asked to stop");
        float gap = player.X - police.Status.Position.X;
        Assert.That(gap, Is.InRange(sim.Police.MeasureMinMeters, sim.Police.MeasureMaxMeters), "the police car follows behind when it asks");
        Assert.That(player.Chat, Has.Count.EqualTo(1), "nothing before the request");
        Assert.That(player.Chat[0].Text, Does.Contain("測定 210 km/h、上限 180 km/h"));
        Assert.That(player.Stops.All(s => s.Time >= player.RequestedAt), Is.True, "no banner while measuring");

        float minGap = float.MaxValue;
        sim.Run(60, () =>
        {
            minGap = MathF.Min(minGap, player.X - police.Status.Position.X);
            return player.Toasts.Any(t => t.Packet.Kind == HudToastKind.Ticket);
        });
        var ticket = player.Toasts.Single(t => t.Packet.Kind == HudToastKind.Ticket).Packet;
        Assert.That((ticket.Speed, ticket.Value), Is.EqualTo(((ushort)210, 180)), "the ticket card: measured speed and the limit");
        Assert.That(minGap, Is.GreaterThan(0), "the police car never passed the player");
        Assert.That(player.Speed, Is.EqualTo(0));
        Assert.That(police.CurrentSpeed, Is.LessThan(1), "the police car stands");
        float behind = player.X - police.Status.Position.X;
        Assert.That(behind, Is.InRange(0, PursuitTimeline.ReachMeters(sim.Police)), "behind the player when the ticket comes");
        Assert.That(Said(player, CancelText), Is.False);
        Assert.That(player.Stops.Where(s => s.Packet.Phase != HudStopPhase.None).All(s => s.Packet.Speed == 210 && s.Packet.Cap == 180), Is.True,
            "the banner shows the measured speed and the limit");
        Assert.That(OnDuty(sim, police), Is.False, "back to traffic");
    }

    /// <summary>
    /// The old timing, regression of "the police never comes": the stop was asked as soon as the radar saw the player,
    /// often still behind the police car; the player braked at once and never passed it, and the police car drove on
    /// and stopped far ahead while the ticket came anyway after 20 s. Now it holds back and stops within reach
    /// </summary>
    [Test]
    public void AskedWhileStillBehindThePoliceCar_ThePoliceCarDoesNotRunAway()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 700, AiDriverType.Police);
        var player = sim.AddPlayer(6, 620, 200);
        player.ReactionSeconds = 0.3f;
        player.BrakeMs2 = 9;
        Assert.That(sim.PoliceService.TryStart(player.Car, player.Car.Client!.Guid, "Player", 200, sim.Now, police, null), Is.True);

        float distanceAtTicket = float.NaN;
        sim.Run(60, () =>
        {
            if (!Said(player, TicketText)) return false;
            distanceAtTicket = Vector3.Distance(player.Car.Status.Position, police.Status.Position);
            return true;
        });
        Assert.That(Said(player, TicketText), Is.True, "the ticket");
        Assert.That(distanceAtTicket, Is.LessThan(PursuitTimeline.ReachMeters(sim.Police)), "with the police car there, not 200 m down the road");
        Assert.That(police.CurrentSpeed, Is.LessThan(1));
    }

    /// <summary>A police car that can't come (far ahead of the stopping player): the stop is cancelled with a notice, no ticket, no escape</summary>
    [Test]
    public void PoliceCarCannotCome_TheStopIsCancelledWithANotice()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 1000, AiDriverType.Police);
        var player = sim.AddPlayer(6, 700, 150);
        player.ReactionSeconds = 0.3f;
        Assert.That(sim.PoliceService.TryStart(player.Car, player.Car.Client!.Guid, "Player", 200, sim.Now, police, null), Is.True);

        sim.Run(60, () => Said(player, CancelText));
        Assert.That(Said(player, CancelText), Is.True, "told that the stop is cancelled");
        Assert.That(sim.Now - player.RequestedAt, Is.LessThan(20_000), "soon after the player stopped, not after a long wait");
        sim.Run(30);
        Assert.That(Said(player, TicketText) || player.Chat.Any(c => c.Text.Contains("従わなかった")), Is.False, "no ticket, no escape");
        Assert.That(OnDuty(sim, police), Is.False, "back to traffic");
    }

    /// <summary>Faster than the police car can go: the measurement is given up quietly</summary>
    [Test]
    public void TooFastToCatch_TheMeasurementIsGivenUpQuietly()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 700, AiDriverType.Police);
        var player = sim.AddPlayer(6, 400, 300);
        sim.ActivateHud(player);

        bool measured = false;
        sim.Run(15, () =>
        {
            measured |= OnDuty(sim, police);
            return false;
        });
        Assert.That(measured, Is.True);
        sim.Run(40, () => !OnDuty(sim, police));
        Assert.That(OnDuty(sim, police), Is.False, "given up");
        Assert.That(player.Chat, Is.Empty);
        Assert.That(player.Stops, Is.Empty);
        Assert.That(player.Toasts, Is.Empty);
    }

    /// <summary>Slowing down below the cap while followed: the measurement is given up quietly, and not started again at once</summary>
    [Test]
    public void SlowsDownBelowTheCap_TheMeasurementIsGivenUpQuietly()
    {
        using var sim = new PoliceSimulation(3, e => e.AiParams.MaxSpeedKph = 92);
        var police = sim.AddAi(1, 700, AiDriverType.Police);
        var player = sim.AddPlayer(6, 400, 210);

        sim.Run(15, () => OnDuty(sim, police));
        Assert.That(OnDuty(sim, police), Is.True, "measuring");
        player.DesiredSpeed = 150 / 3.6f;
        sim.Run(20, () => !OnDuty(sim, police));
        Assert.That(OnDuty(sim, police), Is.False, "given up");
        player.DesiredSpeed = 200 / 3.6f;
        sim.Run(20);
        Assert.That(player.Chat, Is.Empty);
    }
}
