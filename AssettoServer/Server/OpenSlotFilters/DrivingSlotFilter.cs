using System.Collections.Generic;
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
/// wherever it is in the chain. Before a class is refused on an answer from an earlier join, the central wallet is asked
/// again: a class bought in the app counts at once. Elsewhere every slot is open.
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

        // Admins take any slot (their classes and money are read all the same). Traffic only slots are closed to players anyway (AiSlotFilter)
        IReadOnlyList<EntryCar> free = await _adminService.IsAdminAsync(request.Guid)
            ? []
            : _entryCarManager.EntryCars.Where(c => c.Client == null && c.Model == request.RequestedCar && c.AiMode != AiMode.Fixed).ToList();
        string? reason = await JoinRefusalAsync(_driving, _wallet, request.Guid, request.Name, free);
        return reason != null ? new AuthFailedResponse(reason) : null;
    }

    /// <summary>
    /// The player's classes and money from the central wallet (at most a few seconds, never throws: the last answer
    /// known, else the local record), then why none of <paramref name="free"/> (the free slots of the car asked for) is
    /// open to them, null when one is or there are none. An answer of the last minute, not asked again, may be from
    /// before a class was bought in the app: before such a class is refused the central wallet is asked again, and its
    /// new answer counts (also for the money of the refusal); without one the last answer known does
    /// </summary>
    internal static async Task<string?> JoinRefusalAsync(DrivingService driving, OnlineWallet wallet, ulong guid, string name, IReadOnlyList<EntryCar> free)
    {
        bool asked = await wallet.RefreshAsync(guid, name);
        if (free.Count == 0 || free.Any(c => driving.IsSlotOpenFor(c, guid))) return null;

        if (!asked && free.Any(c => driving.IsClassLocked(c, guid)))
        {
            await wallet.RefreshAsync(guid, name, force: true);
            if (free.Any(c => driving.IsSlotOpenFor(c, guid))) return null;
        }

        return driving.RefusalReason(free[0], guid);
    }
}
