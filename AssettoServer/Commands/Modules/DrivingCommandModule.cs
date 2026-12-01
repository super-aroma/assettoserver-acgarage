using AssettoServer.Server.Driving;
using JetBrains.Annotations;
using Qmmands;

namespace AssettoServer.Commands.Modules;

/// <summary>ACGarage (Driving): own points, car classes and their purchase, and /stop for player police</summary>
[UsedImplicitly(ImplicitUseKindFlags.Access, ImplicitUseTargetFlags.WithMembers)]
public class DrivingCommandModule : ACModuleBase
{
    private DrivingService? Driving => Context.Services?.GetService(typeof(DrivingService)) is DrivingService { Enabled: true } driving ? driving : null;
    private PoliceService? Police => Context.Services?.GetService(typeof(PoliceService)) as PoliceService;

    [Command("points")]
    public void Points()
    {
        if (Client != null && Driving is { } driving) Reply(driving.Stats(Client));
    }

    [Command("tiers", "classes")]
    public void Tiers()
    {
        if (Client != null && Driving is { } driving) Reply(driving.Tiers(Client));
    }

    [Command("buy")]
    public void Buy(string tier)
    {
        if (Client != null && Driving is { } driving) Reply(driving.Buy(Client, tier));
    }

    [Command("stop")]
    public void Stop()
    {
        if (Client == null || Driving == null || Police is not { } police) return;
        string reply = police.RequestStop(Client.EntryCar);
        if (reply.Length > 0) Reply(reply);
    }
}
