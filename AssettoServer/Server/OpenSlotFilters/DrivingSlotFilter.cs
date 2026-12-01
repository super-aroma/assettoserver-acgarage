using System.Linq;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Driving;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;

namespace AssettoServer.Server.OpenSlotFilters;

/// <summary>
/// ACGarage (Driving): police slots (ACG_ROLE=police) only for a gold licence, car classes (ACG_TIER) only when bought.
/// A player asking for a car whose free slots are all closed to them gets the reason. Admins can take any slot.
/// On an official server the classes and money come from the central wallet first (OnlineWallet).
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
        // Official servers: at most a few seconds, and never throws (the last answer known, else the local record)
        if (_driving.Enabled) await _wallet.RefreshAsync(request.Guid, request.Name);

        if (_driving.Enabled && !await _adminService.IsAdminAsync(request.Guid))
        {
            // Traffic only slots are closed to players anyway (AiSlotFilter)
            var free = _entryCarManager.EntryCars.Where(c => c.Client == null && c.Model == request.RequestedCar && c.AiMode != AiMode.Fixed).ToList();
            if (free.Count > 0 && free.All(c => !_driving.IsSlotOpenFor(c, request.Guid)))
            {
                string? reason = _driving.RefusalReason(free[0], request.Guid);
                if (reason != null) return new AuthFailedResponse(reason);
            }
        }

        return await base.ShouldAcceptConnectionAsync(client, request);
    }
}
