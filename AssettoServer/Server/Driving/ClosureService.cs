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
using AssettoServer.Shared.Network.Packets.Shared;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>
/// ACGarage (Driving.Closures): lane closures. Every IntervalMinMinutes to IntervalMaxMinutes a lane of a nearly
/// straight road with two or more lanes is closed, out of sight of the players: by a broken-down car (an ordinary AI car
/// that comes driving, turns on its hazards and stops) or by roadworks (1 or 2 AI cars of work slots, with cones and an
/// arrow board drawn by acg_closures.lua). AI states only exist near players, so the cars of a closure are free states
/// taken from their slots and placed on the road before the closure (out of sight), and kept there (IsOnDuty) until it
/// ends. AI traffic leaves the closed lane from MergeBeforeMeters before it and slows down to pass (AiState), players get
/// a notice NoticeMeters before it and points for passing slowly without a contact. At its end, with no player near,
/// the cars switch their hazards off, indicate and drive off as traffic.
/// </summary>
public sealed class ClosureService : BackgroundService
{
    private const int TickMilliseconds = 250;
    private const float MaxDistanceToSplineMeters = 15;
    /// <summary>A broken-down car starts this far before its place (m), work vehicles this far before theirs</summary>
    internal const float BreakdownApproachMeters = 250;
    internal const float WorkApproachMeters = 150;
    // Hazards of a broken-down car from this far before its place (m), slowing down
    private const float BreakdownHazardsMeters = 150;
    // Two work vehicles: the second stands this far ahead of the first (centre to centre, m)
    private const float WorkSpacingMeters = 16;
    // Half a car: the blocked part starts this far before the centre of the first car (m)
    private const float HalfCarMeters = 4;
    /// <summary>After the blocked part the traffic still passes slowly for this far (m)</summary>
    public const float AfterMeters = 30;
    // Cones: the taper from the outer edge of the lane to the lane line, and how far the line goes past the vehicles (m)
    private const float TaperStartMeters = 55;
    private const float TaperEndMeters = 15;
    private const float ConesPastMeters = 5;
    // The arrow board stands this far before the first vehicle (m)
    private const float ArrowBeforeMeters = 10;
    // The cones keep this far off the lane line, inside the closed lane (m)
    private const float ConeLineMarginMeters = 0.3f;
    /// <summary>The cones appear one after the other within this time once the vehicles stand (ms)</summary>
    public const long ConesMilliseconds = 3000;
    private const long ArriveTimeoutMilliseconds = 120_000;
    // A place could not be found: try again after this long (ms)
    private const long RetryMilliseconds = 15_000;
    private const int SiteAttempts = 80;
    // The pass bonus: speed counted from this far before the blocked part (m)
    private const float PassWatchBeforeMeters = 30;
    // A state taken for a closure is this far from every player at least (m, or not on the road)
    private const float FreeStateMeters = 400;
    // A place to start from needs no AI car this close (m)
    private const float StartClearMeters = 40;

    private sealed class PlayerWatch
    {
        public bool Noticed;
        public bool Watching;
        public bool Done;
        public float MaxKph;
        public long WatchFrom;
    }

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly AiSpline? _spline;
    private readonly AiMerges? _merges;
    private readonly DrivingService _driving;
    private readonly ClosureHud? _hud;
    private readonly ClosureParams _params;
    private readonly object _lock = new();
    private readonly List<Closure> _closures = new();
    private readonly Dictionary<(Closure, ulong), PlayerWatch> _watches = new();
    private readonly Dictionary<EntryCar, long> _lastContact = new();
    private readonly List<AiState> _states = new();
    private readonly List<EntryCar> _players = new();
    private volatile Closure[] _placed = [];
    private int _nextId = 1;
    private long _nextStartAt = -1;
    private int _target = -1;
    private bool _noWorkSlotsLogged;
    private readonly SessionManager _sessionManager;

    public ClosureService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, IEnumerable<AiSpline> splines,
        IEnumerable<AiMerges> merges, DrivingService driving, ClosureHud? hud = null)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _spline = splines.FirstOrDefault();
        _merges = merges.FirstOrDefault();
        _driving = driving;
        _hud = hud;
        _params = configuration.Extra.Driving.Closures;
        _sessionManager = sessionManager;
        if (_hud != null) _hud.Ready += OnConesReady;
    }

    public ClosureParams Params => _params;

    /// <summary>
    /// Closures happen: an official server (Driving), AI traffic with the Acc model and lane changes (AI traffic must be able
    /// to leave the lane) on one-way roads
    /// </summary>
    public bool Enabled
    {
        get
        {
            var ai = _configuration.Extra.AiParams;
            return _driving.Enabled && _params.Enabled && (_params.Breakdowns || _params.Roadworks) && _spline != null
                   && ai.FollowingModel == AiFollowingModel.Acc && ai.LaneChanges.Enabled && !ai.TwoWayTraffic;
        }
    }

    /// <summary>The closures there are now (a copy)</summary>
    public IReadOnlyList<Closure> Closures
    {
        get
        {
            lock (_lock) return _closures.ToList();
        }
    }

    /// <summary>
    /// The closure (in place) whose road this point belongs to, with the distance to its site (+ before it), from the AI
    /// threads. None when no closure is near
    /// </summary>
    public ClosureAhead Ahead(int pointId)
    {
        var placed = _placed;
        foreach (var closure in placed)
        {
            if (closure.Section.TryGetValue(pointId, out float distance))
                return new ClosureAhead(closure, distance, closure.ClosedLane.ContainsKey(pointId));
        }
        return default;
    }

    /// <summary>The point is in a closed lane, from MergeBeforeMeters before the closure to AfterMeters after it: AI cars don't change into it or spawn there</summary>
    public bool IsClosedLane(int pointId)
    {
        var ahead = Ahead(pointId);
        return ahead is { Found: true, ClosedLane: true } && ahead.Distance <= _params.MergeBeforeMeters && ahead.Distance >= -(ahead.Closure!.LengthMeters + AfterMeters);
    }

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
                Log.Error(ex, "Closures: error in the update");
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
        if (args.TargetCar == null) return;
        Contact(client.EntryCar, _sessionManager.ServerTimeMilliseconds);
    }

    /// <summary>A contact of the player with a car (internal for the simulation tests)</summary>
    internal void Contact(EntryCar car, long now)
    {
        lock (_lock) _lastContact[car] = now;
    }

    /// <summary>One tick (every TickMilliseconds; internal for the simulation tests)</summary>
    internal void Update(long now)
    {
        if (_spline == null) return;
        lock (_lock)
        {
            RefreshPlayers();
            UpdateClosures(now);
            UpdatePlayers(now);

            if (_target < 0) _target = ClosureSites.Target(ClosureSites.RoadKm(_spline), _params);
            // No players, no closures: nobody would see them
            if (_players.Count == 0) return;
            if (_nextStartAt < 0) _nextStartAt = now + RandomInterval();
            if (now >= _nextStartAt && _closures.Count(c => c.Phase != ClosurePhase.Done) < _target)
            {
                _nextStartAt = TryStartRandom(now) != null ? now + RandomInterval() : now + RetryMilliseconds;
            }
        }
    }

    private void RefreshPlayers()
    {
        _players.Clear();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (!car.AiControlled && car.Client is { HasSentFirstUpdate: true }) _players.Add(car);
        }
    }

    private long RandomInterval() =>
        (long)((_params.IntervalMinMinutes + Random.Shared.NextSingle() * (_params.IntervalMaxMinutes - _params.IntervalMinMinutes)) * 60_000);

    private void UpdateClosures(long now)
    {
        bool changed = false;
        foreach (var closure in _closures)
        {
            bool alive = closure.Cars.All(c => c.Alive);
            switch (closure.Phase)
            {
                case ClosurePhase.Arriving:
                    if (!alive || now - closure.StartedAt > ArriveTimeoutMilliseconds)
                    {
                        Log.Debug("Closures: closure {Id} given up before it was in place", closure.Id);
                        End(closure, now);
                        changed = true;
                    }
                    else if (closure.Cars.All(c => c.StoppedAt > 0))
                    {
                        closure.Phase = ClosurePhase.Placed;
                        closure.PlacedAt = now;
                        changed = true;
                        Log.Information("Closures: {Kind} in the {Side} lane at {Position} for {Minutes:0.0} min", closure.Kind, closure.Right ? "right" : "left",
                            closure.Position, closure.Duration / 60_000.0);
                        if (closure.Kind == ClosureKind.Roadworks) _hud?.Broadcast(ClosureHud.Packet(closure, now, true));
                    }
                    break;
                case ClosurePhase.Placed:
                    if (!alive)
                    {
                        End(closure, now);
                        changed = true;
                    }
                    else if (now >= closure.PlacedAt + closure.Duration)
                    {
                        // Not under the eyes of a player, waiting at most EndMaxWaitMinutes
                        bool watched = PlayerNear(closure.Position, _params.EndAwayMeters, null);
                        if (!watched || now >= closure.PlacedAt + closure.Duration + (long)(_params.EndMaxWaitMinutes * 60_000))
                        {
                            End(closure, now);
                            changed = true;
                        }
                    }
                    break;
                case ClosurePhase.Leaving:
                    if (closure.Cars.All(c => !c.Alive))
                    {
                        closure.Phase = ClosurePhase.Done;
                        changed = true;
                    }
                    break;
            }
        }

        if (_closures.RemoveAll(c => c.Phase == ClosurePhase.Done) > 0)
        {
            foreach (var key in _watches.Keys.Where(k => k.Item1.Phase == ClosurePhase.Done).ToList()) _watches.Remove(key);
        }
        if (changed) _placed = _closures.Where(c => c.Phase == ClosurePhase.Placed).ToArray();
    }

    /// <summary>The closure is over: the cones go, the cars switch off their hazards, indicate and drive off</summary>
    private void End(Closure closure, long now)
    {
        bool shown = closure.Phase == ClosurePhase.Placed && closure.Kind == ClosureKind.Roadworks;
        closure.Phase = ClosurePhase.Leaving;
        closure.EndedAt = now;
        foreach (var car in closure.Cars) car.LeaveAt = now;
        if (shown) _hud?.Broadcast(ClosureHud.Packet(closure, now, false));
        Log.Debug("Closures: closure {Id} ends", closure.Id);
    }

    private bool PlayerNear(Vector3 position, float meters, Vector3? sameDirectionAs)
    {
        foreach (var player in _players)
        {
            if (Vector3.DistanceSquared(player.Status.Position, position) > meters * meters) continue;
            // Driving the other way (another carriageway): doesn't see the start
            if (sameDirectionAs is { } forward && Vector3.Dot(player.Status.Velocity, forward) < -1) continue;
            return true;
        }
        return false;
    }

    // Players: the notice before a closure, the bonus for passing it slowly without a contact ------------------------------

    private void UpdatePlayers(long now)
    {
        if (_placed.Length == 0) return;
        foreach (var car in _players)
        {
            var client = car.Client!;
            var (pointId, distanceSquared) = _spline!.WorldToSpline(car.Status.Position);
            if (pointId < 0 || distanceSquared > MaxDistanceToSplineMeters * MaxDistanceToSplineMeters) continue;

            foreach (var closure in _placed)
            {
                if (!closure.Section.TryGetValue(pointId, out float distance)) continue;
                // Along the road the closure is on
                if (Vector3.Dot(car.Status.Velocity, closure.Forward) <= 0) continue;
                var key = (closure, client.Guid);
                if (!_watches.TryGetValue(key, out var watch)) _watches[key] = watch = new PlayerWatch();
                float kph = car.Status.Velocity.Length() * 3.6f;

                if (!watch.Noticed && distance > PassWatchBeforeMeters && distance <= _params.NoticeMeters)
                {
                    watch.Noticed = true;
                    var flags = closure.Right ? HudToastFlags.Right : HudToastFlags.None;
                    _driving.Notify(car, DrivingNotice.ClosureAhead, _driving.Messages.ClosureAhead(closure.Right, closure.Kind, distance),
                        HudPackets.Toast(HudToastKind.ClosureAhead, value: (long)MathF.Round(distance), rank: (int)closure.Kind, flags: flags));
                }

                if (watch.Done) continue;
                if (!watch.Watching && distance <= PassWatchBeforeMeters && distance > -closure.LengthMeters)
                {
                    watch.Watching = true;
                    watch.WatchFrom = now;
                    watch.MaxKph = 0;
                }

                if (!watch.Watching) continue;
                watch.MaxKph = MathF.Max(watch.MaxKph, kph);
                if (distance < -closure.LengthMeters)
                {
                    watch.Done = true;
                    bool contact = _lastContact.TryGetValue(car, out long at) && at >= watch.WatchFrom;
                    if (!contact && watch.MaxKph <= _params.PassBonusMaxKph && _params.PassBonusPoints > 0)
                    {
                        int points = _params.PassBonusPoints;
                        _driving.Reward(car, points, 0, DrivingNotice.ClosurePassed, total => _driving.Messages.ClosurePassed(points, total),
                            HudPackets.Toast(HudToastKind.ClosurePassed, points, speedKph: _params.PassBonusMaxKph));
                    }
                }
            }
        }
    }

    private void OnConesReady(ACTcpClient client)
    {
        long now = _sessionManager.ServerTimeMilliseconds;
        foreach (var closure in _placed)
        {
            if (closure.Kind == ClosureKind.Roadworks) _hud?.Send(client, ClosureHud.Packet(closure, now, true));
        }
    }

    // Starting a closure ----------------------------------------------------------------------------------------------------

    /// <summary>A closure of a random kind at a random place, null if none could start now</summary>
    private Closure? TryStartRandom(long now)
    {
        var kinds = new List<ClosureKind>();
        if (_params.Breakdowns) kinds.Add(ClosureKind.Breakdown);
        if (_params.Roadworks)
        {
            if (WorkSlots().Any()) kinds.Add(ClosureKind.Roadworks);
            else if (!_noWorkSlotsLogged)
            {
                _noWorkSlotsLogged = true;
                Log.Information("Closures: no AI slot with AI_DRIVER_TYPES=work, no roadworks");
            }
        }
        if (kinds.Count == 0) return null;

        var kind = kinds[Random.Shared.Next(kinds.Count)];
        var points = _spline!.Points;
        bool slowRight = _configuration.Extra.AiParams.RightLaneOffsetKph < 0;
        for (int attempt = 0; attempt < SiteAttempts; attempt++)
        {
            int pointId = Random.Shared.Next(points.Length);
            var lanes = _spline.GetLanes(pointId);
            if (lanes.Length < 2) continue;
            // Broken-down cars mostly on the slow side, roadworks on either side
            bool slowSide = Random.Shared.NextSingle() < (kind == ClosureKind.Breakdown ? 0.75f : 0.5f);
            bool right = slowSide == slowRight;
            int site = right ? lanes[^1] : lanes[0];
            var closure = TryStart(kind, site, now, out _);
            if (closure != null) return closure;
        }
        return null;
    }

    private IEnumerable<EntryCar> WorkSlots() => _entryCarManager.EntryCars.Where(c => c.AiControlled && c.DriverTypes.Contains(AiDriverType.Work));

    private IEnumerable<EntryCar> TrafficSlots() =>
        _entryCarManager.EntryCars.Where(c => c.AiControlled && !c.DriverTypes.Contains(AiDriverType.Work) && !c.DriverTypes.Contains(AiDriverType.Police));

    /// <summary>
    /// A state of these slots a closure may take: not driving near a player, not on duty, not about to go (overbooking).
    /// One per slot: two states of a slot driving close together, the slot removes one of them (RemoveUnsafeStates)
    /// </summary>
    private AiState? FreeState(IEnumerable<EntryCar> slots, long now, ICollection<AiState> taken)
    {
        var candidates = new List<AiState>();
        foreach (var slot in slots.OrderBy(_ => Random.Shared.Next()))
        {
            if (taken.Any(t => t.EntryCar == slot)) continue;
            _states.Clear();
            slot.CopyUsableAiStates(_states);
            candidates.AddRange(_states.Where(s => !taken.Contains(s) && IsFree(s, now)));
        }
        // Unused states first
        return candidates.OrderBy(s => s.Initialized).FirstOrDefault();
    }

    private bool IsFree(AiState state, long now) =>
        !state.Initialized || (!state.IsOnDuty && now > state.SpawnProtectionEnds && !PlayerNear(state.Status.Position, FreeStateMeters, null));

    /// <summary>
    /// Starts a closure of the lane of <paramref name="site"/> there (the blocked part from there on); null with the reason
    /// when it can't (the place, another closure, a player near, no free car). Internal for the tests
    /// </summary>
    internal Closure? TryStart(ClosureKind kind, int site, long now, out string? why)
    {
        RefreshPlayers();
        var spline = _spline!;
        var points = spline.Points;
        var taken = new List<AiState>();
        var slots = kind == ClosureKind.Breakdown ? TrafficSlots().ToList() : WorkSlots().ToList();
        int vehicles = kind == ClosureKind.Breakdown ? 1 : Random.Shared.Next(1, 3);
        // The cars, before checking the place: the length depends on how many there are
        for (int i = 0; i < vehicles; i++)
        {
            var state = FreeState(slots, now, taken);
            if (state == null) break;
            taken.Add(state);
        }
        if (taken.Count == 0)
        {
            why = "no_car";
            return null;
        }

        vehicles = taken.Count;
        float length = 2 * HalfCarMeters + (vehicles - 1) * WorkSpacingMeters;
        float before = MathF.Max(_params.MergeBeforeMeters, _params.AwayFromJunctionsMeters) + 50;
        why = ClosureSites.Reject(spline, _merges, site, length, before, _params);
        if (why != null) return null;

        var position = points[site].Position;
        var forward = Vector3.Normalize(spline.Operations.GetForwardVector(site));
        foreach (var other in _closures)
        {
            if (Vector3.DistanceSquared(other.Position, position) < _params.MinSpacingMeters * _params.MinSpacingMeters)
            {
                why = "spacing";
                return null;
            }
        }

        float approach = kind == ClosureKind.Breakdown ? BreakdownApproachMeters : WorkApproachMeters;
        var stops = new int[vehicles];
        var starts = new int[vehicles];
        for (int i = 0; i < vehicles; i++)
        {
            stops[i] = ClosureSites.Walk(spline, site, HalfCarMeters + i * WorkSpacingMeters, out _);
            starts[i] = ClosureSites.Walk(spline, stops[i], -approach, out _);
        }

        if (PlayerNear(position, _params.StartAwayMeters, forward) || PlayerNear(points[starts[0]].Position, _params.StartAwayMeters, forward))
        {
            why = "player";
            return null;
        }

        if (!StartIsClear(starts, taken))
        {
            why = "traffic";
            return null;
        }

        var closedLane = new Dictionary<int, float>();
        var section = new Dictionary<int, float>();
        float mapBefore = MathF.Max(before, _params.NoticeMeters + 50);
        ClosureSites.MapLane(spline, site, mapBefore, length + AfterMeters, closedLane);
        foreach (int lane in spline.GetLanes(site))
        {
            ClosureSites.MapLane(spline, lane, mapBefore, length + AfterMeters, section);
        }

        var lanes = spline.GetLanes(site);
        var closure = new Closure
        {
            Id = _nextId,
            Kind = kind,
            SitePointId = site,
            Right = lanes.IndexOf(site) == lanes.Length - 1,
            LengthMeters = length,
            Position = position,
            Forward = forward,
            ClosedLane = closedLane,
            Section = section,
            StartedAt = now,
            Duration = (long)(60_000 * (kind == ClosureKind.Breakdown
                ? _params.BreakdownMinMinutes + Random.Shared.NextSingle() * (_params.BreakdownMaxMinutes - _params.BreakdownMinMinutes)
                : _params.RoadworksMinMinutes + Random.Shared.NextSingle() * (_params.RoadworksMaxMinutes - _params.RoadworksMinMinutes)))
        };
        if (kind == ClosureKind.Roadworks) PlaceCones(closure, length);

        for (int i = 0; i < vehicles; i++)
        {
            var car = new ClosureCar(closure, stops[i], kind == ClosureKind.Breakdown,
                kind == ClosureKind.Breakdown ? BreakdownHazardsMeters : float.MaxValue);
            if (!taken[i].TryStartClosure(car, starts[i], s => IsFree(s, now)))
            {
                // Taken by the traffic meanwhile: the ones already placed drive on as traffic
                foreach (var started in closure.Cars) started.State?.EndClosure();
                why = "taken";
                return null;
            }
            closure.Cars.Add(car);
        }

        _nextId = _nextId % 250 + 1;
        _closures.Add(closure);
        Log.Debug("Closures: {Kind} {Id} starts at point {Point}", kind, closure.Id, site);
        return closure;
    }

    /// <summary>No AI car (other than the ones taken) near the points the cars start from</summary>
    private bool StartIsClear(int[] starts, List<AiState> taken)
    {
        var points = _spline!.Points;
        foreach (var slot in _entryCarManager.EntryCars)
        {
            if (!slot.AiControlled) continue;
            _states.Clear();
            slot.CopyAiStates(_states);
            foreach (var state in _states)
            {
                if (!state.Initialized || taken.Contains(state)) continue;
                foreach (int start in starts)
                {
                    if (Vector3.DistanceSquared(state.Status.Position, points[start].Position) < StartClearMeters * StartClearMeters) return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Cones from the outer edge of the closed lane TaperStartMeters before the blocked part to its lane line at
    /// TaperEndMeters, then along the lane line until ConesPastMeters after it; the arrow board in the middle of the lane
    /// </summary>
    private void PlaceCones(Closure closure, float length)
    {
        var spline = _spline!;
        var points = spline.Points;
        int site = closure.SitePointId;
        var lanes = spline.GetLanes(site);
        int open = closure.Right ? lanes[^2] : lanes[1];
        float halfLane = Vector3.Distance(points[open].Position, points[site].Position) / 2;
        float lineOffset = halfLane - ConeLineMarginMeters;

        // Distance along the lane (m, from the site) → lateral offset towards the open lane (m)
        var cones = new List<(float Along, float Lateral)>();
        const int taperCones = 5;
        for (int i = 0; i < taperCones; i++)
        {
            float t = i / (float)(taperCones - 1);
            cones.Add((-TaperStartMeters + t * (TaperStartMeters - TaperEndMeters), -lineOffset + t * 2 * lineOffset));
        }
        int lineCones = ClosureConesPacket.MaxCones - taperCones;
        float lineLength = TaperEndMeters + length + ConesPastMeters;
        for (int i = 1; i <= lineCones; i++)
        {
            cones.Add((-TaperEndMeters + i * lineLength / lineCones, lineOffset));
        }

        closure.Cones = cones.Select(c => LanePosition(site, open, c.Along, c.Lateral)).ToArray();
        closure.Arrow = LanePosition(site, open, -ArrowBeforeMeters, 0);
    }

    /// <summary>A position <paramref name="along"/> m along the closed lane from the site and <paramref name="lateral"/> m towards the open lane</summary>
    private Vector3 LanePosition(int site, int open, float along, float lateral)
    {
        var spline = _spline!;
        var points = spline.Points;
        int at = ClosureSites.Walk(spline, site, along, out float walked);
        var position = points[at].Position;
        int next = points[at].NextId >= 0 ? points[at].NextId : at;
        var direction = next != at ? Vector3.Normalize(points[next].Position - position) : Vector3.Normalize(spline.Operations.GetForwardVector(at));
        // The rest of the way between the points
        position += direction * (along - walked);
        var lanes = spline.GetLanes(at);
        int index = lanes.IndexOf(at);
        int openHere = lanes.Length >= 2 ? (index == 0 ? lanes[1] : lanes[^2]) : open;
        var toOpen = points[openHere].Position - points[at].Position;
        toOpen -= direction * Vector3.Dot(toOpen, direction);
        if (toOpen.LengthSquared() > 1e-4f) position += Vector3.Normalize(toOpen) * lateral;
        return position;
    }
}
