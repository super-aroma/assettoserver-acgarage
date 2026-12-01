using System.Collections.Generic;
using System.Linq;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Driving;

public readonly record struct TierRow(string Id, long Price);
/// <param name="Tier">Class of Driving.Tiers (its spelling), null when the slots have none or one not in the list (open to all)</param>
public readonly record struct CarRow(string Model, string? Tier, bool Police, int Slots);
public sealed record OnlineServer(bool Official, string ServerId);
/// <summary>GET /acg/cars: what the AC Garage app's car screens and server browser need. <paramref name="Online"/> null on a server that is not official</summary>
public sealed record CarsInfo(string Kind, IReadOnlyList<TierRow> Tiers, IReadOnlyList<CarRow> Cars, OnlineServer? Online);

/// <summary>One slot of the entry list a player can take (AI only traffic slots are left out before)</summary>
public readonly record struct CarSlot(string Model, string? Tier, bool Police);

public static class CarSlots
{
    /// <summary>
    /// GET /acg/cars of any server. Classes and police slots are for official servers only (DrivingParams.IsActive):
    /// elsewhere every slot is an ordinary open one, so no classes, no car with a class or police, and no online
    /// </summary>
    public static CarsInfo Info(DrivingParams p, IEnumerable<CarSlot> slots)
    {
        if (!p.IsActive) return new CarsInfo(p.Online.Kind, [], Group(slots.Select(s => new CarSlot(s.Model, null, false)), []), null);
        return new CarsInfo(p.Online.Kind, p.Tiers.Select(t => new TierRow(t.Id, t.Price)).ToList(), Group(slots, p.Tiers), new OnlineServer(true, p.Ranking.ServerId));
    }

    /// <summary>The slots by car, class and police, in the order of the entry list, with how many there are</summary>
    public static IReadOnlyList<CarRow> Group(IEnumerable<CarSlot> slots, IReadOnlyList<TierParams> tiers)
    {
        var rows = new List<CarRow>();
        var index = new Dictionary<(string Model, string? Tier, bool Police), int>();
        foreach (var slot in slots)
        {
            int tier = TierRules.Index(tiers, slot.Tier);
            (string Model, string? Tier, bool Police) key = (slot.Model, tier >= 0 ? tiers[tier].Id : null, slot.Police);
            if (index.TryGetValue(key, out int at))
            {
                rows[at] = rows[at] with { Slots = rows[at].Slots + 1 };
                continue;
            }

            index[key] = rows.Count;
            rows.Add(new CarRow(key.Model, key.Tier, key.Police, 1));
        }

        return rows;
    }
}
