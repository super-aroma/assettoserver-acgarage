using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>What a police AI car is doing: the player it stops and how far the stop is</summary>
public readonly record struct PoliceAssignment(EntryCar Target, PursuitPhase Phase);

/// <summary>
/// ACGarage (Driving.Police): AI cars of the driver type police see players above SpeedCapKph within RadarMeters, ask
/// them by chat to pull over to the slow side, stop behind them and give a ticket; not stopping is an escape. The
/// police cars drive by themselves (AiState); this service decides who is stopped and judges the stop.
/// </summary>
public sealed class PoliceService : BackgroundService
{
    private const int TickMilliseconds = 200;
    private const float MaxDistanceToSplineMeters = 15;

    private sealed class Pursuit
    {
        public required EntryCar Target { get; init; }
        public required ulong Guid { get; init; }
        public required AiState Police { get; init; }
        public required int PoliceSpawn { get; init; }
        public required PursuitTimeline Timeline { get; init; }
        public float SpeedKph { get; set; }
    }

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly AiSpline _spline;
    private readonly DrivingService _driving;
    private readonly PoliceParams _params;
    private readonly object _lock = new();
    private readonly Dictionary<EntryCar, Pursuit> _byTarget = new();
    private readonly Dictionary<AiState, Pursuit> _byPolice = new();
    private readonly Dictionary<ulong, long> _cooldownUntil = new();
    private readonly Dictionary<EntryCar, SpeedWatch> _watches = new();
    private readonly List<AiState> _police = new();
    private readonly List<Pursuit> _pursuits = new();

    public PoliceService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, AiSpline spline, DrivingService driving)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _spline = spline;
        _driving = driving;
        _params = configuration.Extra.Driving.Police;
    }

    public bool Enabled => _driving.Enabled && _params.Enabled && _configuration.Extra.AiParams.DriverTypes.Enabled;
    public PoliceParams Params => _params;

    private int SlowLaneDirection => _configuration.Extra.AiParams.RightLaneOffsetKph >= 0 ? -1 : 1;

    /// <summary>The stop this police car takes part in, if any (called from the AI obstacle detection)</summary>
    public bool TryGetAssignment(AiState police, out PoliceAssignment assignment)
    {
        lock (_lock)
        {
            if (_byPolice.TryGetValue(police, out var pursuit) && pursuit.PoliceSpawn == police.SpawnCounter)
            {
                assignment = new PoliceAssignment(pursuit.Target, pursuit.Timeline.Phase);
                return true;
            }
        }

        assignment = default;
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Update(_sessionManager.ServerTimeMilliseconds);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Police: error in the update");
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

    private void Update(long now)
    {
        _police.Clear();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car.AiControlled && car.DriverTypes.Contains(AiDriverType.Police)) car.CopyAiStates(_police);
        }
        _police.RemoveAll(s => !s.Initialized || s.DriverType != AiDriverType.Police);

        UpdatePursuits(now);
        Detect(now);
    }

    private void UpdatePursuits(long now)
    {
        _pursuits.Clear();
        lock (_lock) _pursuits.AddRange(_byTarget.Values);

        foreach (var pursuit in _pursuits)
        {
            var target = pursuit.Target;
            var police = pursuit.Police;
            bool present = target.Client is { HasSentFirstUpdate: true } client && client.Guid == pursuit.Guid;
            bool alive = police.Initialized && police.SpawnCounter == pursuit.PoliceSpawn;
            float speedKph = target.Status.Velocity.Length() * 3.6f;
            float distance = Vector3.Distance(police.Status.Position, target.Status.Position);
            bool inPlace = present && speedKph < _params.StopSpeedKph && InPullOverPlace(target.Status.Position);
            bool policeStopped = alive && police.CurrentSpeed < 1 && distance < _params.StopBehindMeters + 30;

            if (pursuit.Timeline.Phase == PursuitPhase.Requested && speedKph > _params.SpeedCapKph)
                pursuit.SpeedKph = MathF.Max(pursuit.SpeedKph, speedKph);

            var input = new PursuitInput(present, alive, speedKph, inPlace, distance, policeStopped);
            switch (pursuit.Timeline.Update(now, in input, _params))
            {
                case PursuitEvent.AskMoveOver:
                    _driving.Send(target, _driving.Messages.MoveOver());
                    break;
                case PursuitEvent.StopConfirmed:
                    _driving.Send(target, _driving.Messages.StopConfirmed());
                    break;
                case PursuitEvent.Ticket:
                    _driving.Ticket(target, pursuit.SpeedKph);
                    End(pursuit, now, true, "ticket");
                    break;
                case PursuitEvent.Escaped:
                    _driving.Escape(target);
                    End(pursuit, now, true, "escaped");
                    break;
                case PursuitEvent.Lost when !present:
                    // Leaving the server doesn't get rid of the ticket
                    _driving.TicketOffline(pursuit.Guid, pursuit.SpeedKph);
                    End(pursuit, now, true, "left");
                    break;
                case PursuitEvent.Lost:
                    End(pursuit, now, false, "lost");
                    break;
            }
        }
    }

    private void End(Pursuit pursuit, long now, bool cooldown, string how)
    {
        lock (_lock)
        {
            _byTarget.Remove(pursuit.Target);
            _byPolice.Remove(pursuit.Police);
            if (cooldown) _cooldownUntil[pursuit.Guid] = now + (long)(_params.CooldownMinutes * 60_000);
        }

        Log.Information("Police: stop of {Player} ended ({How}), {Speed:F0} km/h", pursuit.Target.Client?.Name ?? pursuit.Guid.ToString(), how, pursuit.SpeedKph);
    }

    private void Detect(long now)
    {
        if (_police.Count == 0)
        {
            _watches.Clear();
            return;
        }

        float radarSquared = _params.RadarMeters * _params.RadarMeters;
        foreach (var car in _entryCarManager.EntryCars)
        {
            var client = car.Client;
            if (car.AiControlled || client is not { HasSentFirstUpdate: true }) continue;

            lock (_lock)
            {
                if (_byTarget.ContainsKey(car)) continue;
                if (_cooldownUntil.TryGetValue(client.Guid, out long until))
                {
                    if (now < until) continue;
                    _cooldownUntil.Remove(client.Guid);
                }
            }

            var velocity = car.Status.Velocity;
            AiState? nearest = null;
            float nearestSquared = radarSquared;
            foreach (var police in _police)
            {
                lock (_lock)
                {
                    if (_byPolice.ContainsKey(police)) continue;
                }

                float d2 = Vector3.DistanceSquared(police.Status.Position, car.Status.Position);
                // Same direction of travel: a police car on the other side of a two-way road doesn't count
                if (d2 < nearestSquared && Vector3.Dot(police.Status.Velocity, velocity) >= 0)
                {
                    nearest = police;
                    nearestSquared = d2;
                }
            }

            ref var watch = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_watches, car, out _);
            if (!watch.Update(now, velocity.Length() * 3.6f, nearest != null, _params) || nearest == null) continue;

            var pursuit = new Pursuit
            {
                Target = car,
                Guid = client.Guid,
                Police = nearest,
                PoliceSpawn = nearest.SpawnCounter,
                Timeline = new PursuitTimeline(now),
                SpeedKph = watch.MaxKph
            };
            watch = default;
            lock (_lock)
            {
                _byTarget[car] = pursuit;
                _byPolice[nearest] = pursuit;
            }

            Log.Information("Police: AI {Police} stops {Player} at {Speed:F0} km/h", nearest.EntryCar.SessionId, client.Name, pursuit.SpeedKph);
            _driving.Send(car, _driving.Messages.StopRequest(pursuit.SpeedKph));
        }

        // Forget players that left
        foreach (var car in _watches.Keys)
        {
            if (car.Client == null)
            {
                _watches.Remove(car);
            }
        }
    }

    /// <summary>
    /// The position is in the lane on the slow side of the road, or beyond it (shoulder), or off the road. Measured from
    /// the slow side lane at the nearest AI spline point, across towards the slow side.
    /// </summary>
    public bool InPullOverPlace(Vector3 position)
    {
        var (nearestId, distanceSquared) = _spline.WorldToSpline(position);
        if (nearestId < 0 || distanceSquared > MaxDistanceToSplineMeters * MaxDistanceToSplineMeters) return true;

        int slow = nearestId;
        for (int i = 0; i < 8; i++)
        {
            int next = Neighbor(slow, SlowLaneDirection);
            if (next < 0) break;
            slow = next;
        }

        int fast = Neighbor(slow, -SlowLaneDirection);
        if (fast < 0) return DrivingRules.IsPullOverPlace(true, 0, 0);

        var points = _spline.Points;
        var slowPosition = points[slow].Position;
        var fastPosition = points[fast].Position;
        var across = Vector2.Normalize(new Vector2(slowPosition.X - fastPosition.X, slowPosition.Z - fastPosition.Z));
        float lateral = Vector2.Dot(new Vector2(position.X - slowPosition.X, position.Z - slowPosition.Z), across);
        return DrivingRules.IsPullOverPlace(false, lateral, _configuration.Extra.AiParams.LaneWidthMeters);
    }

    /// <summary>Neighbour lane point in the same direction, -1 if none. Direction -1 = left (LeftId), 1 = right (RightId)</summary>
    private int Neighbor(int pointId, int direction)
    {
        ref readonly var point = ref _spline.Points[pointId];
        int neighborId = direction < 0 ? point.LeftId : point.RightId;
        return neighborId >= 0 && _spline.Operations.IsSameDirection(pointId, neighborId) ? neighborId : -1;
    }
}
