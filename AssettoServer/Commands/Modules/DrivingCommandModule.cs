using AssettoServer.Server.Driving;
using JetBrains.Annotations;
using Qmmands;

namespace AssettoServer.Commands.Modules;

/// <summary>
/// ACGarage (Driving): own points, car classes and their purchase, and /stop for player police. Official servers only:
/// where the operator turned Driving on without being one they answer so, elsewhere nothing (as before ACGarage Online)
/// </summary>
[UsedImplicitly(ImplicitUseKindFlags.Access, ImplicitUseTargetFlags.WithMembers)]
public class DrivingCommandModule : ACModuleBase
{
    private PoliceService? Police => Context.Services?.GetService(typeof(PoliceService)) as PoliceService;

    /// <summary>
    /// The driving service if driving runs here, else null: after the reply that it is for official servers only when
    /// Driving.Enabled is set here, silently on a server that never turned it on
    /// </summary>
    private DrivingService? Driving()
    {
        if (Context.Services?.GetService(typeof(DrivingService)) is not DrivingService driving) return null;
        if (driving.Enabled) return driving;
        if (driving.NotOfficialReply() is { } reply) Reply(reply);
        return null;
    }

    [Command("points")]
    public void Points()
    {
        if (Client != null && Driving() is { } driving) Reply(driving.Stats(Client));
    }

    [Command("tiers", "classes")]
    public void Tiers()
    {
        if (Client != null && Driving() is { } driving) Reply(driving.Tiers(Client));
    }

    [Command("buy")]
    public void Buy(string tier)
    {
        if (Client != null && Driving() is { } driving) Reply(driving.Buy(Client, tier));
    }

    [Command("stop")]
    public void Stop()
    {
        if (Client == null || Driving() == null || Police is not { } police) return;
        string reply = police.RequestStop(Client.EntryCar);
        if (reply.Length > 0) Reply(reply);
    }
}
