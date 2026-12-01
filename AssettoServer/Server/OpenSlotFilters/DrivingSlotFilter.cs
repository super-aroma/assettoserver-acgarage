using System.Linq;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;

namespace AssettoServer.Server.OpenSlotFilters;

/// <summary>
/// ACGarage (Driving, official servers only): police slots (ACG_ROLE=police) only for a gold licence, car classes
/// (ACG_TIER) only when bought. A player asking for a car whose free slots are all closed to them gets the reason. Admins
/// can take any slot. The classes and money come from the central wallet first (OnlineWallet), and only once the rest
/// of the chain accepted the player: the Steam ID is the key to the wallet, so SteamSlotFilter must have verified it,
/// wherever it is in the chain. Elsewhere every slot is open.
/// </summary>
public class DrivingSlotFilter : OpenSlotFilterBase
{
    private readonly DrivingService _driving;
    private readonly OnlineWallet _wallet;
    private readonly EntryCarManager _entryCarManager;
    private readonly IAdminService _adminService;

    public DrivingSlotFilter(DrivingService driving, OnlineWallet wallet, EntryCarManager entryCarManager, IAdminService adminService)
    {
        _driving = driving;
        _wallet = wallet;
        _entryCarManager = entryCarManager;
        _adminService = adminService;
    }

    public override bool IsSlotOpen(EntryCar entryCar, ulong guid)
    {
        if (_driving.Enabled && !_driving.IsSlotOpenFor(entryCar, guid)) return false;
        return base.IsSlotOpen(entryCar, guid);
    }

    public override async Task<AuthFailedResponse?> ShouldAcceptConnectionAsync(ACTcpClient client, HandshakeRequest request)
    {
        // The rest of the chain first (Steam authentication among it): nothing is asked for a Steam ID not verified
        var refused = await base.ShouldAcceptConnectionAsync(client, request);
        if (refused != null || !_driving.Enabled) return refused;

        // At most a few seconds, and never throws (the last answer known, else the local record)
        await _wallet.RefreshAsync(request.Guid, request.Name);
        if (await _adminService.IsAdminAsync(request.Guid)) return null;

        // Traffic only slots are closed to players anyway (AiSlotFilter)
        var free = _entryCarManager.EntryCars.Where(c => c.Client == null && c.Model == request.RequestedCar && c.AiMode != AiMode.Fixed).ToList();
        if (free.Count > 0 && free.All(c => !_driving.IsSlotOpenFor(c, request.Guid)))
        {
            string? reason = _driving.RefusalReason(free[0], request.Guid);
            if (reason != null) return new AuthFailedResponse(reason);
        }

        return null;
    }
}
