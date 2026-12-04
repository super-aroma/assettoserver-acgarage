using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

public enum CourtesyKind
{
    /// <summary>The thanker changed lanes in front of the other car, which let it in</summary>
    LetIn,
    /// <summary>The other car left the thanker's lane ahead of it and the thanker passed it</summary>
    MadeWay
}

/// <summary>
/// ACGarage (Driving.Courtesy): thank-you hazards. The lanes of the players and of the AI cars near them are followed
/// on the AI spline (a lane change counts once the car is near the middle of the new lane):
/// - let in: a car changes lanes in front of a car up to LetInBehindMeters behind it in the new lane, which wasn't
///   catching up faster than LetInMaxClosingKph (it was there, not closing in) and doesn't brake harder than
///   CutInBrakingMs2 in the next CutInWatchSeconds (else it was a cut-in);
/// - made way: the car up to MadeWayAheadMeters ahead in the lane of a player leaves it, and the player passes it within
///   MadeWayPassSeconds.
/// A player who then switches the hazards on within HazardWithinSeconds, for HazardMinSeconds to HazardMaxSeconds,
/// thanks the other car: points for both when it is a player (and Cr for the one thanked), for the thanker when it is an
/// AI car. A car around a lane change is in a lane when it committed to it and is nearest to it now (a car that drifted
/// toward another lane without committing is not in the lane it left). An AI car let in by a player thanks it itself:
/// two flashes of the hazards and points for the player (not Jerk drivers, police on duty or lane closure cars). The
/// hazards of the players come with their position updates (CarStatusFlags.HazardsOn). Limits: the same two cars once
/// per SamePairMinutes, MaxPerHour thanks given and received per player, both at MinSpeedKph or faster, no contact
/// between the two in the last NoContactSeconds. Each thanks counted is logged with what was judged.
/// </summary>
public sealed class CourtesyService : BackgroundService
{
    private const int TickMilliseconds = 100;
    private const float MaxDistanceToSplineMeters = 15;
    // AI cars farther than this from every player are not followed (m)
    private const float WatchMeters = 150;
    // A lane change counts once the car is this share of a lane width or less from the middle of the new lane
    private const float LaneCommitShare = 0.3f;
    // Other cars in the same lane: at most this far to the side (share of a lane width)
    private const float SameLaneShare = 0.6f;
    // Hazards off for less than this: a blink, the same episode (ms)
    private const long BlinkGapMilliseconds = 700;
    // Braking from the speeds of this long (ms)
    private const long BrakeWindowMilliseconds = 500;
    private const long HourMilliseconds = 3_600_000;
    // Lane changes count only above this speed (m/s)
    private const float MovingSpeed = 3;

    private sealed class Car
    {
        public EntryCar? Player;
        public AiState? Ai;
        public byte Spawn;
        public string Key = "";
        public Vector3 Position;
        public Vector3 Forward;
        public float Speed;
        public float Braking;
        public int Lanes = -1;
        /// <summary>The lane it committed to (a lane change counts near the middle of the new lane)</summary>
        public int Lane = -1;
        /// <summary>The lane it is nearest to now (-1: off the spline or against the lanes)</summary>
        public int NearestLane = -1;
        public long SeenAt;
        public readonly Queue<(long At, float Speed)> Speeds = new();
        public bool HazardsOn;
        public long HazardsSince = -1;
        public long HazardsOffSince = -1;
        public bool HazardsTooLong;
    }

    private sealed class Pending
    {
        public required CourtesyKind Kind;
        public required Car Thanker;
        public required Car Other;
        /// <summary>The let-in, or the pass of a made way (0 until then)</summary>
        public long At;
        public long WatchUntil;
        public long PassBy;
        public bool CutIn;
        public long ThankedAt = -1;
        public float ThankerKph;
        public float OtherKph;
        /// <summary>Let in: how far behind the other car was (m), for the log</summary>
        public float Gap;
        /// <summary>The thanker is an AI car let in by the other car, a player: it thanks by itself</summary>
        public bool AiThanks;
    }

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly AiSpline? _spline;
    private readonly DrivingService _driving;
    private readonly CourtesyParams _params;
    private readonly object _lock = new();
    private readonly Dictionary<object, Car> _cars = new();
    private readonly List<Pending> _pending = new();
    private readonly Dictionary<(string, string), long> _pairs = new();
    private readonly Dictionary<string, Queue<long>> _given = new();
    private readonly Dictionary<string, Queue<long>> _received = new();
    private readonly List<((string, string) Pair, long At)> _contacts = new();
    private readonly List<AiState> _states = new();
    private readonly List<EntryCar> _players = new();
    // Lane changes of this tick, handled once every car was seen
    private readonly List<(Car Car, int From, int To)> _laneChanges = new();

    public CourtesyService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, IEnumerable<AiSpline> splines, DrivingService driving)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _spline = splines.FirstOrDefault();
        _driving = driving;
        _params = configuration.Extra.Driving.Courtesy;
    }

    /// <summary>On official servers (Driving) with an AI spline to tell the lanes</summary>
    public bool Enabled => _driving.Enabled && _params.Enabled && _spline != null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        _entryCarManager.ClientConnected += (client, _) => client.Collision += OnCollision;
        _entryCarManager.ClientDisconnected += (client, _) => client.Collision -= OnCollision;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Update(_sessionManager.ServerTimeMilliseconds);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Courtesy: error in the update");
            }

            try
            {
                await Task.Delay(TickMilliseconds, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private void OnCollision(ACTcpClient client, CollisionEventArgs args)
    {
        if (args.TargetCar is not { } target) return;
        object other = target;
        if (target.AiControlled)
        {
            var (ai, distanceSquared) = target.GetClosestAiState(client.EntryCar.Status.Position);
            if (ai == null || distanceSquared > 25 * 25) return;
            other = ai;
        }
        Contact(client.EntryCar, other, _sessionManager.ServerTimeMilliseconds);
    }

    /// <summary>A contact of a player with a car (a player's EntryCar or an AiState); internal for the simulation tests</summary>
    internal void Contact(EntryCar player, object other, long now)
    {
        string a = PlayerKey(player), b = other is AiState ai ? AiKey(ai) : other is EntryCar car ? PlayerKey(car) : "";
        if (a == "" || b == "") return;
        lock (_lock) _contacts.Add((Pair(a, b), now));
    }

    private static string PlayerKey(EntryCar car) => car.Client is { } client ? "p" + client.Guid : "";
    private static string AiKey(AiState ai) => $"a{ai.TraceId}:{ai.SpawnCounter}";
    private static (string, string) Pair(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    /// <summary>One tick (every TickMilliseconds; internal for the simulation tests)</summary>
    internal void Update(long now)
    {
        if (_spline == null) return;
        lock (_lock)
        {
            Observe(now);
            UpdatePending(now);
            Forget(now);
        }
    }

    // Following the cars ------------------------------------------------------------------------------------------------

    private void Observe(long now)
    {
        _players.Clear();
        _laneChanges.Clear();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (!car.AiControlled && car.Client is { HasSentFirstUpdate: true }) _players.Add(car);
        }

        foreach (var player in _players)
        {
            Observe(player, player, null, now);
        }

        if (_players.Count == 0) return;
        foreach (var slot in _entryCarManager.EntryCars)
        {
            if (!slot.AiControlled) continue;
            _states.Clear();
            slot.CopyAiStates(_states);
            foreach (var state in _states)
            {
                if (!state.Initialized || !NearPlayer(state.Status.Position)) continue;
                Observe(state, null, state, now);
            }
        }

        // Cars not seen any more (gone, far away, despawned)
        foreach (var key in _cars.Where(c => c.Value.SeenAt != now).Select(c => c.Key).ToList())
        {
            var gone = _cars[key];
            _cars.Remove(key);
            _pending.RemoveAll(p => p.Thanker == gone || p.Other == gone);
        }

        foreach (var (car, from, to) in _laneChanges) OnLaneChange(car, from, to, now);
    }

    private bool NearPlayer(Vector3 position)
    {
        foreach (var player in _players)
        {
            if (Vector3.DistanceSquared(player.Status.Position, position) < WatchMeters * WatchMeters) return true;
        }
        return false;
    }

    private void Observe(object key, EntryCar? player, AiState? ai, long now)
    {
        if (!_cars.TryGetValue(key, out var car) || (ai != null && car.Spawn != ai.SpawnCounter))
        {
            if (car != null) _pending.RemoveAll(p => p.Thanker == car || p.Other == car);
            car = new Car { Player = player, Ai = ai, Spawn = ai?.SpawnCounter ?? 0 };
            _cars[key] = car;
        }

        car.Key = player != null ? PlayerKey(player) : AiKey(ai!);
        car.SeenAt = now;
        car.Position = player?.Status.Position ?? ai!.Status.Position;
        var velocity = player?.Status.Velocity ?? ai!.Status.Velocity;
        car.Speed = ai?.CurrentSpeed ?? velocity.Length();

        car.Speeds.Enqueue((now, car.Speed));
        while (car.Speeds.Count > 1 && now - car.Speeds.Peek().At > BrakeWindowMilliseconds) car.Speeds.Dequeue();
        var (oldAt, oldSpeed) = car.Speeds.Peek();
        float braking = now - oldAt >= BrakeWindowMilliseconds / 2 ? (oldSpeed - car.Speed) / ((now - oldAt) / 1000.0f) : 0;
        car.Braking = ai != null ? MathF.Max(braking, -ai.Acceleration) : braking;

        if (player != null) ObserveHazards(car, (player.Status.StatusFlag & CarStatusFlags.HazardsOn) != 0, now);

        var (pointId, distanceSquared) = _spline!.WorldToSpline(car.Position);
        car.NearestLane = -1;
        if (pointId < 0 || distanceSquared > MaxDistanceToSplineMeters * MaxDistanceToSplineMeters)
        {
            car.Lanes = car.Lane = -1;
            return;
        }

        var points = _spline.Points;
        var forward = Vector3.Normalize(_spline.Operations.GetForwardVector(pointId));
        // Driving against the lanes: not followed
        if (Vector3.Dot(velocity, forward) < 0)
        {
            car.Lanes = car.Lane = -1;
            return;
        }

        car.Forward = forward;
        var lanes = _spline.GetLanes(pointId);
        int index = lanes.IndexOf(pointId);
        if (lanes.Length == 0 || index < 0) return;
        car.NearestLane = index;
        if (lanes.Length != car.Lanes || car.Lane < 0)
        {
            // A new road or another number of lanes: the lane it is in, no lane change
            car.Lanes = lanes.Length;
            car.Lane = index;
            return;
        }

        if (index == car.Lane) return;
        var normal = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forward));
        float lateral = MathF.Abs(Vector3.Dot(car.Position - points[pointId].Position, normal));
        if (lateral > LaneCommitShare * _configuration.Extra.AiParams.LaneWidthMeters) return;

        int from = car.Lane;
        car.Lane = index;
        if (Math.Abs(index - from) == 1 && car.Speed >= MovingSpeed) _laneChanges.Add((car, from, index));
    }

    /// <summary>Hazard episodes of a player: blinks merged, an episode longer than HazardMaxSeconds doesn't count</summary>
    private void ObserveHazards(Car car, bool on, long now)
    {
        if (on)
        {
            if (!car.HazardsOn)
            {
                if (car.HazardsOffSince < 0)
                {
                    car.HazardsSince = now;
                    car.HazardsTooLong = false;
                }
                car.HazardsOn = true;
                car.HazardsOffSince = -1;
            }
            if (now - car.HazardsSince > _params.HazardMaxSeconds * 1000) car.HazardsTooLong = true;
            return;
        }

        if (car.HazardsOn)
        {
            car.HazardsOn = false;
            car.HazardsOffSince = now;
        }

        if (car.HazardsOffSince >= 0 && now - car.HazardsOffSince >= BlinkGapMilliseconds)
        {
            long duration = car.HazardsOffSince - car.HazardsSince;
            car.HazardsOffSince = -1;
            if (!car.HazardsTooLong && duration >= _params.HazardMinSeconds * 1000 && duration <= _params.HazardMaxSeconds * 1000)
                OnHazards(car, car.HazardsSince);
        }
    }

    /// <summary>The nearest car in the lane behind <paramref name="car"/> within <paramref name="meters"/> (centre to centre)</summary>
    private Car? Behind(Car car, int lane, float meters, bool playersOnly)
    {
        Car? nearest = null;
        float best = float.MaxValue;
        float width = _configuration.Extra.AiParams.LaneWidthMeters;
        var normal = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, car.Forward));
        foreach (var other in _cars.Values)
        {
            // In that lane: committed to it and nearest to it now (a car that drifted toward another lane without
            // committing is not behind in the lane it left)
            if (other == car || other.SeenAt != car.SeenAt || other.Lanes != car.Lanes || other.Lane != lane || other.NearestLane != lane) continue;
            if (playersOnly && other.Player == null) continue;
            var offset = car.Position - other.Position;
            float along = Vector3.Dot(offset, car.Forward);
            float side = Vector3.Dot(offset, normal);
            // Beside: the other lane's car in the same cross-section counts from 0 m behind
            if (along <= 0 || along > meters || MathF.Abs(side) > (Math.Abs(lane - car.Lane) + SameLaneShare) * width) continue;
            if (along < best)
            {
                best = along;
                nearest = other;
            }
        }
        return nearest;
    }

    private void OnLaneChange(Car mover, int from, int to, long now)
    {
        // Let in: the car behind in the new lane, not catching up (a car closing in was cut off or simply had a car move
        // over in front of it: it didn't make room)
        if (Behind(mover, to, _params.LetInBehindMeters, false) is { } follower && follower.Speed >= MovingSpeed
            && (follower.Speed - mover.Speed) * 3.6f <= _params.LetInMaxClosingKph)
        {
            float gap = Vector3.Dot(mover.Position - follower.Position, mover.Forward);
            if (mover.Player != null)
            {
                _pending.Add(new Pending
                {
                    Kind = CourtesyKind.LetIn, Thanker = mover, Other = follower, At = now, WatchUntil = now + (long)(_params.CutInWatchSeconds * 1000),
                    ThankerKph = mover.Speed * 3.6f, OtherKph = follower.Speed * 3.6f, Gap = gap
                });
            }
            else if (mover.Ai is { CanThank: true } && follower.Player != null && _params.AiThanks)
            {
                _pending.Add(new Pending
                {
                    Kind = CourtesyKind.LetIn, Thanker = mover, Other = follower, At = now, WatchUntil = now + (long)(_params.CutInWatchSeconds * 1000),
                    ThankerKph = mover.Speed * 3.6f, OtherKph = follower.Speed * 3.6f, Gap = gap, AiThanks = true
                });
            }
        }

        // Made way: the player that was behind it in the old lane, once it passes
        if (Behind(mover, from, _params.MadeWayAheadMeters, true) is { } player)
        {
            _pending.Add(new Pending { Kind = CourtesyKind.MadeWay, Thanker = player, Other = mover, PassBy = now + (long)(_params.MadeWayPassSeconds * 1000) });
        }
    }

    private void OnHazards(Car car, long since)
    {
        long within = (long)(_params.HazardWithinSeconds * 1000);
        Pending? match = null;
        foreach (var pending in _pending)
        {
            if (pending.Thanker != car || pending.AiThanks || pending.ThankedAt >= 0 || pending.At <= 0) continue;
            if (since < pending.At || since > pending.At + within) continue;
            if (match == null || pending.At > match.At) match = pending;
        }
        if (match != null) match.ThankedAt = since;
    }

    // Thanks ------------------------------------------------------------------------------------------------------------

    private void UpdatePending(long now)
    {
        long within = (long)(_params.HazardWithinSeconds * 1000);
        long longest = (long)(_params.HazardMaxSeconds * 1000) + BlinkGapMilliseconds + TickMilliseconds;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var pending = _pending[i];
            if (pending.Kind == CourtesyKind.MadeWay && pending.At == 0)
            {
                if (Vector3.Dot(pending.Thanker.Position - pending.Other.Position, pending.Other.Forward) > 0)
                {
                    pending.At = now;
                    pending.ThankerKph = pending.Thanker.Speed * 3.6f;
                    pending.OtherKph = pending.Other.Speed * 3.6f;
                }
                else if (now > pending.PassBy)
                {
                    _pending.RemoveAt(i);
                }
                continue;
            }

            // Let in: the car behind brakes hard, it was a cut-in
            if (pending.Kind == CourtesyKind.LetIn && now <= pending.WatchUntil && pending.Other.Braking >= _params.CutInBrakingMs2)
                pending.CutIn = true;

            if (pending.AiThanks)
            {
                if (now < pending.WatchUntil) continue;
                _pending.RemoveAt(i);
                if (!pending.CutIn) AiThanks(pending, now);
                continue;
            }

            if (pending.ThankedAt >= 0)
            {
                if (pending.Kind == CourtesyKind.LetIn && now < pending.WatchUntil) continue;
                _pending.RemoveAt(i);
                if (!pending.CutIn) Thanks(pending, now);
                continue;
            }

            // No hazards in time (an episode that started in time ends at the latest HazardMaxSeconds later)
            if (now > pending.At + within + longest && now > pending.WatchUntil) _pending.RemoveAt(i);
        }
    }

    /// <summary>Both fast enough, no contact between them lately, the pair not thanked lately</summary>
    private bool Allowed(Pending pending, long now)
    {
        if (pending.ThankerKph < _params.MinSpeedKph || pending.OtherKph < _params.MinSpeedKph) return false;
        var pair = Pair(pending.Thanker.Key, pending.Other.Key);
        long noContactFrom = pending.At - (long)(_params.NoContactSeconds * 1000);
        foreach (var contact in _contacts)
        {
            if (contact.Pair == pair && contact.At >= noContactFrom) return false;
        }
        return !_pairs.TryGetValue(pair, out long last) || now - last >= _params.SamePairMinutes * 60_000;
    }

    private bool UnderHourlyLimit(Dictionary<string, Queue<long>> counts, string key, long now)
    {
        if (!counts.TryGetValue(key, out var times)) return true;
        while (times.Count > 0 && now - times.Peek() >= HourMilliseconds) times.Dequeue();
        return times.Count < _params.MaxPerHour;
    }

    private static void Count(Dictionary<string, Queue<long>> counts, string key, long now)
    {
        if (!counts.TryGetValue(key, out var times)) counts[key] = times = new Queue<long>();
        times.Enqueue(now);
    }

    /// <summary>A player thanked with the hazards</summary>
    private void Thanks(Pending pending, long now)
    {
        var thanker = pending.Thanker.Player!;
        if (!Allowed(pending, now) || !UnderHourlyLimit(_given, pending.Thanker.Key, now)) return;
        _pairs[Pair(pending.Thanker.Key, pending.Other.Key)] = now;
        Count(_given, pending.Thanker.Key, now);

        var other = pending.Other.Player;
        int points = _params.ThankerPoints;
        var flags = other != null ? HudToastFlags.Player : HudToastFlags.None;
        _driving.Reward(thanker, points, 0, DrivingNotice.Courtesy, total => _driving.Messages.Courtesy(points, total),
            HudPackets.Toast(HudToastKind.Courtesy, points, other: HudEncode.SessionId(other), flags: flags));
        Log.Information("Courtesy: {Name} thanked {Other} ({What})", thanker.Client?.Name, other?.Client?.Name ?? "an AI car", Describe(pending));

        if (other == null || !UnderHourlyLimit(_received, pending.Other.Key, now)) return;
        Count(_received, pending.Other.Key, now);
        int thankedPoints = _params.ThankedPoints;
        long money = _params.ThankedMoney;
        string? name = thanker.Client?.Name;
        _driving.Reward(other, thankedPoints, money, DrivingNotice.CourtesyThanked, total => _driving.Messages.CourtesyThanked(name, thankedPoints, money, total),
            HudPackets.Toast(HudToastKind.CourtesyThanked, thankedPoints, money, other: thanker.SessionId, flags: HudToastFlags.Player));
    }

    /// <summary>An AI car let in by a player flashes its hazards twice; the player gets points</summary>
    private void AiThanks(Pending pending, long now)
    {
        var ai = pending.Thanker.Ai!;
        var player = pending.Other.Player!;
        if (!ai.CanThank || !Allowed(pending, now) || !UnderHourlyLimit(_received, pending.Other.Key, now)) return;
        _pairs[Pair(pending.Thanker.Key, pending.Other.Key)] = now;
        Count(_received, pending.Other.Key, now);
        ai.ThankWithHazards(now);
        Log.Information("Courtesy: an AI car thanked {Name} ({What})", player.Client?.Name, Describe(pending));

        int points = _params.AiThanksPoints;
        _driving.Reward(player, points, 0, DrivingNotice.CourtesyThanked, total => _driving.Messages.CourtesyThanked(null, points, 0, total),
            HudPackets.Toast(HudToastKind.CourtesyThanked, points));
    }

    /// <summary>What was thanked, for the log: the kind, the gap of a let-in, the speeds of the thanker and the other car</summary>
    private static string Describe(Pending pending) => pending.Kind == CourtesyKind.LetIn
        ? $"let in, {pending.Gap:F0} m behind, {pending.ThankerKph:F0} / {pending.OtherKph:F0} km/h"
        : $"made way, {pending.ThankerKph:F0} / {pending.OtherKph:F0} km/h";

    private void Forget(long now)
    {
        long keep = (long)(MathF.Max(_params.NoContactSeconds, 30) * 1000) + (long)(_params.MadeWayPassSeconds * 1000);
        _contacts.RemoveAll(c => now - c.At > keep);
        if (_pairs.Count > 256)
        {
            foreach (var key in _pairs.Where(p => now - p.Value >= _params.SamePairMinutes * 60_000).Select(p => p.Key).ToList()) _pairs.Remove(key);
        }
    }
}
