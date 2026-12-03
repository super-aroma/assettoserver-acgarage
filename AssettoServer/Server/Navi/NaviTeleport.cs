using System;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Server.Configuration;
using AssettoServer.Utils;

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
    PoliceSlot,
    /// <summary>The player's CSP can't move a car from a script (older than 0.2.0)</summary>
    OldCsp,
    /// <summary>No such landmark, or no road near the point</summary>
    NoPlace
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
/// ACGarage (Navi): may this car teleport now. The script only asks; the server decides and answers with the place
/// (<see cref="NaviTeleports"/>). Pure, so the rule can be read and tested in one place.
/// </summary>
public static class NaviTeleportRules
{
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

/// <summary>What a teleport request needs to know of the rest of the server (the police, the other cars): faked in tests</summary>
public interface INaviWorld
{
    /// <summary>The server's clock (ms)</summary>
    long Now { get; }
    /// <summary>A stop request, a stop being confirmed or a ticket being written for this car</summary>
    bool StopInProgress(EntryCar car);
    /// <summary>Where the other cars are: players and traffic</summary>
    void OtherCars(EntryCar except, List<Vector3> into);
}

/// <summary>
/// ACGarage (Navi): the teleport requests of the players. Keeps what the rule needs per car (since when it stands,
/// the last contact, the last teleport), asks the rule and answers with the place: a free slot of the landmark with
/// its heading, or (community servers with Teleport: Free) the lane nearest to a point of the map with its direction.
/// The script then moves the car; the server never moves one that was refused.
/// </summary>
public sealed class NaviTeleports
{
    /// <summary>physics.setCarPosition from an online script (CSP 0.2.0); switching collisions off online (CSP 0.2.8)</summary>
    public const int MinCspTeleport = CSPVersion.V0_2_0;
    public const int MinCspGhost = 3424;
    /// <summary>A free point must be this near a lane</summary>
    public const float FreePointMeters = 60;
    public const ushort FreePoint = ushort.MaxValue;
    public const byte AnySlot = byte.MaxValue;
    /// <summary>
    /// A place given to a car is taken for the others until the car is seen there, at most this long: the server
    /// learns where a car is from its next position update, a moment after the answer.
    /// </summary>
    public const long ReserveMilliseconds = 10_000;

    private const long Never = long.MinValue / 2;

    private readonly NaviService _navi;
    private readonly INaviWorld _world;
    private readonly long[] _movedAt = new long[256];
    private readonly long[] _contactAt = new long[256];
    // By player, so that leaving and joining again does not end the wait
    private readonly Dictionary<ulong, long> _teleportAt = new();
    private readonly List<Vector3> _others = [];
    private readonly List<(EntryCar Car, Vector3 Place, long At)> _granted = [];
    private readonly object _lock = new();

    public NaviTeleports(NaviService navi, INaviWorld world)
    {
        _navi = navi;
        _world = world;
        Array.Fill(_movedAt, Never);
        Array.Fill(_contactAt, Never);
    }

    /// <summary>A player took the slot: it has to stand before it can teleport, and has no contact yet</summary>
    public void Joined(EntryCar car)
    {
        _movedAt[car.SessionId] = _world.Now;
        _contactAt[car.SessionId] = Never;
        lock (_lock) _granted.RemoveAll(g => g.Car == car);
    }

    /// <summary>A position update of a player's car</summary>
    public void Moved(EntryCar car, Vector3 velocity)
    {
        const float stand = NaviTeleportRules.StandKph / 3.6f;
        if (velocity.LengthSquared() >= stand * stand) _movedAt[car.SessionId] = _world.Now;
    }

    /// <summary>A contact with another car</summary>
    public void Contact(EntryCar car) => _contactAt[car.SessionId] = _world.Now;

    private static NaviTeleportResultPacket Refused(NaviTeleportPacket request, NaviTeleportResult result, int waitSeconds = 0) => new()
    {
        Result = (byte)result,
        Wait = (ushort)Math.Clamp(waitSeconds, 0, ushort.MaxValue),
        Landmark = request.Landmark,
        Slot = AnySlot
    };

    /// <summary>The answer to a request. With <see cref="NaviTeleportResult.Ok"/> the teleport counts as done (the wait until the next one starts)</summary>
    public NaviTeleportResultPacket Request(EntryCar car, NaviTeleportPacket request)
    {
        var p = _navi.Params;
        long now = _world.Now;
        if (!_navi.Enabled || p.Teleport == NaviTeleportMode.Off) return Refused(request, NaviTeleportResult.Off);
        if (car.Client?.CSPVersion is { } csp && csp < MinCspTeleport) return Refused(request, NaviTeleportResult.OldCsp);

        NaviLandmark? landmark = request.Landmark != FreePoint && request.Landmark < _navi.Landmarks.Count ? _navi.Landmarks[request.Landmark] : null;
        if (request.Landmark != FreePoint && landmark is not { Points.Count: > 0 }) return Refused(request, NaviTeleportResult.NoPlace);

        ulong player = car.Client?.Guid ?? car.SessionId;
        lock (_lock)
        {
            int slot = -1;
            if (landmark != null)
            {
                _others.Clear();
                // Places just given out first: a car seen at its place meanwhile is then in the positions read after
                for (int i = _granted.Count - 1; i >= 0; i--)
                {
                    var (other, place, grantedAt) = _granted[i];
                    bool seenThere = Vector3.DistanceSquared(other.Status.Position, place) < NaviTeleportRules.SlotClearMeters * NaviTeleportRules.SlotClearMeters;
                    if (seenThere || now - grantedAt >= ReserveMilliseconds) _granted.RemoveAt(i);
                    else if (other != car) _others.Add(place);
                }

                _world.OtherCars(car, _others);
                slot = NaviTeleportRules.PickSlot(landmark.Points, _others, request.Slot == AnySlot ? -1 : request.Slot);
            }

            long? since = _teleportAt.TryGetValue(player, out long at) ? now - at : null;
            long contactAt = _contactAt[car.SessionId];
            var state = new NaviTeleportState(
                ToLandmark: landmark != null,
                SlotFree: slot >= 0,
                StandingMilliseconds: Math.Max(0, now - _movedAt[car.SessionId]),
                StopInProgress: _world.StopInProgress(car),
                SinceContactMilliseconds: contactAt == Never ? null : now - contactAt,
                PoliceSlot: car.IsPoliceSlot,
                SinceTeleportMilliseconds: since);
            var (result, wait) = NaviTeleportRules.Check(p, _navi.Official, state);
            if (result != NaviTeleportResult.Ok) return Refused(request, result, wait);

            var answer = new NaviTeleportResultPacket { Result = (byte)NaviTeleportResult.Ok, Landmark = request.Landmark, Slot = AnySlot };
            if (landmark != null)
            {
                var place = landmark.Points[slot];
                answer.Position = place.Position;
                answer.Heading = place.HeadingDegrees;
                answer.Slot = (byte)Math.Min(slot, AnySlot - 1);
                answer.Flags = NaviTeleportFlags.Heading;
            }
            else
            {
                // A free point: on the lane nearest to it, the way the lane runs
                bool hasHeight = (request.Flags & NaviTeleportFlags.Height) != 0;
                if (_navi.Graph is not { } graph || !graph.TrySnap(request.Position, FreePointMeters, hasHeight ? NaviService.StartHeightMeters : null, null, out var snap))
                    return Refused(request, NaviTeleportResult.NoPlace);
                answer.Position = graph.PointPosition[snap.Point];
                answer.Direction = graph.PointDirection(snap.Point);
                answer.Flags = NaviTeleportFlags.Direction;
            }

            _granted.RemoveAll(g => g.Car == car);
            if (landmark != null) _granted.Add((car, answer.Position, now));
            _teleportAt[player] = now;
            // The car is somewhere else now: it has to stand there before the next one
            _movedAt[car.SessionId] = now;
            return answer;
        }
    }
}

[Flags]
public enum NaviTeleportFlags : byte
{
    None = 0,
    /// <summary>Request: the position has a height (else the nearest lane in x/z). Answer: the car faces <see cref="NaviTeleportResultPacket.Heading"/></summary>
    Height = 1,
    Heading = 1,
    /// <summary>Answer: the car faces <see cref="NaviTeleportResultPacket.Direction"/></summary>
    Direction = 2
}

// Online events of the navi (acg_navi.lua). The Lua side declares the same fields with the same names and types.

/// <summary>Client to server: the script runs (State 1) or failed to draw (State 0)</summary>
[OnlineEvent(Key = "ACG_NaviHello")]
public class NaviHelloPacket : OnlineEvent<NaviHelloPacket>
{
    [OnlineEventField(Name = "version")]
    public byte Version;
    [OnlineEventField(Name = "state")]
    public byte State;
}

/// <summary>
/// Server to client, the answer to the hello: the player's key for the requests that are about this player (the
/// route: X-Car-Id and X-Api-Key, as the server's other Lua requests)
/// </summary>
[OnlineEvent(Key = "ACG_NaviKey")]
public class NaviKeyPacket : OnlineEvent<NaviKeyPacket>
{
    [OnlineEventField(Name = "key", Size = 32)]
    public string Key = "";
}

/// <summary>Client to server: move me to a landmark (its id in /acg/navi/info), or with Landmark 65535 to the lane nearest to Position</summary>
[OnlineEvent(Key = "ACG_NaviTeleport")]
public class NaviTeleportPacket : OnlineEvent<NaviTeleportPacket>
{
    [OnlineEventField(Name = "position")]
    public Vector3 Position;
    [OnlineEventField(Name = "landmark")]
    public ushort Landmark;
    /// <summary>The wanted place of the landmark, 255 for any</summary>
    [OnlineEventField(Name = "slot")]
    public byte Slot = NaviTeleports.AnySlot;
    [OnlineEventField(Name = "flags")]
    public NaviTeleportFlags Flags;
}

/// <summary>
/// Server to client: the answer. Result is a <see cref="NaviTeleportResult"/>; with Ok the script puts the car at
/// Position, facing Heading (degrees as in [TELEPORT_DESTINATIONS]) or along Direction (a lane's direction of travel).
/// Wait: seconds until a refused request could be granted (standing, contact, cooldown).
/// </summary>
[OnlineEvent(Key = "ACG_NaviTeleportResult")]
public class NaviTeleportResultPacket : OnlineEvent<NaviTeleportResultPacket>
{
    [OnlineEventField(Name = "position")]
    public Vector3 Position;
    [OnlineEventField(Name = "direction")]
    public Vector3 Direction;
    [OnlineEventField(Name = "heading")]
    public float Heading;
    [OnlineEventField(Name = "wait")]
    public ushort Wait;
    [OnlineEventField(Name = "landmark")]
    public ushort Landmark;
    [OnlineEventField(Name = "result")]
    public byte Result;
    [OnlineEventField(Name = "slot")]
    public byte Slot;
    [OnlineEventField(Name = "flags")]
    public NaviTeleportFlags Flags;
}

/// <summary>Server to every navi client: this car (session id) just teleported and can't be hit for so many seconds</summary>
[OnlineEvent(Key = "ACG_NaviGhost")]
public class NaviGhostPacket : OnlineEvent<NaviGhostPacket>
{
    [OnlineEventField(Name = "car")]
    public byte Car;
    [OnlineEventField(Name = "seconds")]
    public byte Seconds;
}
