using System;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server.Navi;

/// <summary>Answer to a teleport request, as the script shows it</summary>
public enum NaviTeleportResult : byte
{
    Ok,
    /// <summary>Teleport is off on this server</summary>
    Off,
    /// <summary>The car has not stood long enough</summary>
    Moving,
    /// <summary>A police stop is going on for this car</summary>
    Police,
    /// <summary>Too soon after a contact</summary>
    Contact,
    /// <summary>Too soon after the last teleport</summary>
    Cooldown,
    /// <summary>Every place of the landmark has a car on it</summary>
    Occupied,
    /// <summary>Only landmarks can be reached here</summary>
    NotLandmark,
    /// <summary>Police cars don't teleport</summary>
    PoliceSlot
}

/// <summary>What the server knows about the car that asks</summary>
/// <param name="ToLandmark">The destination is a place of the landmark list (not a free point of the map)</param>
/// <param name="SlotFree">A place of the landmark has no car near it</param>
/// <param name="StandingMilliseconds">How long the car has been slower than <see cref="NaviTeleportRules.StandKph"/></param>
/// <param name="StopInProgress">A stop request, a stop being confirmed or a ticket being written for this car</param>
/// <param name="SinceContactMilliseconds">Time since the last contact, null for none</param>
/// <param name="SinceTeleportMilliseconds">Time since the last teleport, null for none</param>
public readonly record struct NaviTeleportState(bool ToLandmark, bool SlotFree, long StandingMilliseconds, bool StopInProgress, long? SinceContactMilliseconds,
    bool PoliceSlot, long? SinceTeleportMilliseconds);

/// <summary>
/// ACGarage (Navi): may this car teleport now. The script only asks; the server decides (and then sends
/// AS_TeleportCar). Pure, so the rule can be read and tested in one place; nothing calls it for players yet.
/// </summary>
public static class NaviTeleportRules
{
    /// <summary>
    /// Whether the server acts on teleport requests. Not yet: the request and its answer (online events) come with
    /// the script. Until then /acg/navi/info says the owner's setting but offers no teleport.
    /// </summary>
    public static readonly bool Wired = false;

    public const float StandKph = 5;
    public const long StandMilliseconds = 3000;
    /// <summary>A place is free when no car is within this distance of it</summary>
    public const float SlotClearMeters = 8;

    /// <param name="official">An official server: landmarks only and the rules always apply, whatever the settings say</param>
    /// <returns>The answer, and for Moving, Contact and Cooldown the seconds until it could be Ok</returns>
    public static (NaviTeleportResult Result, int WaitSeconds) Check(NaviParams p, bool official, in NaviTeleportState s)
    {
        if (p.Teleport == NaviTeleportMode.Off) return (NaviTeleportResult.Off, 0);
        if (!s.ToLandmark && (official || p.Teleport != NaviTeleportMode.Free)) return (NaviTeleportResult.NotLandmark, 0);

        if (official || p.TeleportRules)
        {
            // What can't change by waiting first, then the shortest wait first
            if (s.PoliceSlot) return (NaviTeleportResult.PoliceSlot, 0);
            if (s.StopInProgress) return (NaviTeleportResult.Police, 0);
            if (s.StandingMilliseconds < StandMilliseconds) return (NaviTeleportResult.Moving, Seconds(StandMilliseconds - s.StandingMilliseconds));

            long contact = p.TeleportAfterContactSeconds * 1000L;
            if (s.SinceContactMilliseconds is { } sinceContact && sinceContact < contact) return (NaviTeleportResult.Contact, Seconds(contact - sinceContact));

            long cooldown = p.TeleportCooldownSeconds * 1000L;
            if (s.SinceTeleportMilliseconds is { } sinceTeleport && sinceTeleport < cooldown) return (NaviTeleportResult.Cooldown, Seconds(cooldown - sinceTeleport));
        }

        return s.ToLandmark && !s.SlotFree ? (NaviTeleportResult.Occupied, 0) : (NaviTeleportResult.Ok, 0);
    }

    private static int Seconds(long milliseconds) => (int)Math.Min(int.MaxValue, (milliseconds + 999) / 1000);

    /// <summary>
    /// The place of a landmark to put a car on: the wanted one if it is free, else the first free one, -1 if all
    /// have a car within <see cref="SlotClearMeters"/>.
    /// </summary>
    public static int PickSlot(IReadOnlyList<NaviLandmarkPoint> points, IReadOnlyList<Vector3> cars, int wanted = -1)
    {
        bool Free(int slot)
        {
            foreach (var car in cars)
            {
                if (Vector3.DistanceSquared(car, points[slot].Position) < SlotClearMeters * SlotClearMeters) return false;
            }

            return true;
        }

        if (wanted >= 0 && wanted < points.Count && Free(wanted)) return wanted;
        for (int slot = 0; slot < points.Count; slot++)
        {
            if (Free(slot)) return slot;
        }

        return -1;
    }
}
