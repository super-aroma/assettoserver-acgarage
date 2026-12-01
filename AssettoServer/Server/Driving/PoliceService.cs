using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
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
/// ACGarage (Driving.Police): police see players above SpeedCapKph within RadarMeters and ask them by chat to pull over
/// to the slow side, then give a ticket once they stand there; not stopping is an escape.
/// - AI police (driver type police) ask at once and drive by themselves (AiState).
/// - Player police (ACG_ROLE=police slots, gold licence) only get the radar: a flagged player can be asked to stop by
///   flashing the headlights, honking or /stop. They can't stop anyone the radar didn't flag, and lose their powers
///   for a while when they hit a car (DrivingService). They are not stopped themselves while on duty (a radio message
///   in the last FlagSeconds, or a stop of their own); off duty other police stop them like anyone else.
/// </summary>
public sealed class PoliceService : BackgroundService
{
    private const int TickMilliseconds = 100;
    private const float MaxDistanceToSplineMeters = 15;
    // HUD: the stop banner of the stopped player and the radio of police players
    private const int HudStopMilliseconds = 300;
    private const int HudRadioMilliseconds = 500;
    private const int HudRadioRepeatMilliseconds = 2000;
    // The radio lists flagged players up to this far away
    private const float RadioMeters = 1000;

    private sealed class Pursuit
    {
        public required EntryCar Target { get; init; }
        public required ulong Guid { get; init; }
        public required string Name { get; init; }
        public AiState? PoliceAi { get; init; }
        public int PoliceSpawn { get; init; }
        public EntryCar? PolicePlayer { get; init; }
        public ulong PoliceGuid { get; init; }
        public required PursuitTimeline Timeline { get; init; }
        public float SpeedKph { get; set; }
        public object PoliceKey => (object?)PoliceAi ?? PolicePlayer!;
        // HUD: last stop banner sent; where the police car was while the player still moved
        public long HudAt { get; set; } = long.MinValue / 2;
        public bool PoliceAhead { get; set; }
    }

    private readonly record struct Flag(long Until, float Kph, ulong Guid);

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly AiSpline? _spline;
    private readonly DrivingService _driving;
    private readonly PoliceParams _params;
    private readonly object _lock = new();
    // Guards _flags (update loop and /stop)
    private readonly object _requestLock = new();
    private readonly Dictionary<EntryCar, Pursuit> _byTarget = new();
    private readonly Dictionary<object, Pursuit> _byPolice = new();
    private readonly Dictionary<ulong, long> _cooldownUntil = new();
    private readonly Dictionary<EntryCar, SpeedWatch> _watches = new();
    private readonly Dictionary<EntryCar, Flag> _flags = new();
    private readonly Dictionary<EntryCar, AiSignalDetector> _signals = new();
    private readonly Dictionary<(ulong Police, ulong Driver), long> _rewardedAt = new();
    // Police players on duty (not stopped themselves): until then, from a radio message about a flagged player
    private readonly Dictionary<EntryCar, long> _onDutyUntil = new();
    private readonly List<AiState> _police = new();
    private readonly List<EntryCar> _policePlayers = new();
    private readonly List<Pursuit> _pursuits = new();
    private readonly Dictionary<EntryCar, (long At, string Key)> _radioSent = new();
    private long _radioAt;

    public PoliceService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, IEnumerable<AiSpline> splines, DrivingService driving)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _spline = splines.FirstOrDefault();
        _driving = driving;
        _params = configuration.Extra.Driving.Police;
    }

    public bool Enabled => _driving.Enabled && _params.Enabled;
    public PoliceParams Params => _params;

    private int SlowLaneDirection => _configuration.Extra.AiParams.RightLaneOffsetKph >= 0 ? -1 : 1;
    private DrivingHud Hud => _driving.Hud;

    /// <summary>The stop this police AI car takes part in, if any (called from the AI obstacle detection)</summary>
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
        _policePlayers.Clear();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car.AiControlled && car.DriverTypes.Contains(AiDriverType.Police)) car.CopyAiStates(_police);
            if (car.IsPoliceSlot && car.Client is { HasSentFirstUpdate: true } client && !_driving.IsPoliceSuspended(client.Guid)) _policePlayers.Add(car);
        }
        _police.RemoveAll(s => !s.Initialized || s.DriverType != AiDriverType.Police);

        UpdatePursuits(now);
        Detect(now);
        UpdatePolicePlayers(now);
        if (now - _radioAt >= HudRadioMilliseconds)
        {
            _radioAt = now;
            SendRadios(now);
        }
    }

    private bool PoliceAlive(Pursuit pursuit)
    {
        if (pursuit.PoliceAi is { } ai) return ai.Initialized && ai.SpawnCounter == pursuit.PoliceSpawn;
        return pursuit.PolicePlayer!.Client is { } client && client.Guid == pursuit.PoliceGuid && !_driving.IsPoliceSuspended(pursuit.PoliceGuid);
    }

    private static Vector3 PolicePosition(Pursuit pursuit) => pursuit.PoliceAi?.Status.Position ?? pursuit.PolicePlayer!.Status.Position;
    private static float PoliceSpeed(Pursuit pursuit) => pursuit.PoliceAi?.CurrentSpeed ?? pursuit.PolicePlayer!.Status.Velocity.Length();

    private void UpdatePursuits(long now)
    {
        _pursuits.Clear();
        lock (_lock) _pursuits.AddRange(_byTarget.Values);

        foreach (var pursuit in _pursuits)
        {
            var target = pursuit.Target;
            bool present = target.Client is { HasSentFirstUpdate: true } client && client.Guid == pursuit.Guid;
            bool alive = PoliceAlive(pursuit);
            float speedKph = target.Status.Velocity.Length() * 3.6f;
            float distance = Vector3.Distance(PolicePosition(pursuit), target.Status.Position);
            bool inPlace = present && speedKph < _params.StopSpeedKph && InPullOverPlace(target.Status.Position);
            bool policeStopped = alive && PoliceSpeed(pursuit) < 1 && distance < _params.StopBehindMeters + 30;

            if (pursuit.Timeline.Phase == PursuitPhase.Requested && speedKph > _params.SpeedCapKph)
                pursuit.SpeedKph = MathF.Max(pursuit.SpeedKph, speedKph);
            // Ahead or behind along the player's way (kept while it stands)
            var velocity = target.Status.Velocity;
            if (velocity.LengthSquared() > 4) pursuit.PoliceAhead = Vector3.Dot(PolicePosition(pursuit) - target.Status.Position, velocity) > 0;

            var input = new PursuitInput(present, alive, speedKph, inPlace, distance, policeStopped);
            var e = pursuit.Timeline.Update(now, in input, _params);
            switch (e)
            {
                case PursuitEvent.AskMoveOver:
                    _driving.Notify(target, DrivingNotice.MoveOver, _driving.Messages.MoveOver());
                    break;
                case PursuitEvent.StopConfirmed:
                    _driving.Notify(target, DrivingNotice.StopConfirmed, _driving.Messages.StopConfirmed());
                    if (pursuit.PolicePlayer is { } police)
                        _driving.Notify(police, DrivingNotice.PoliceTargetStopped, _driving.Messages.PoliceTargetStopped(pursuit.Name),
                            HudPackets.Toast(HudToastKind.PoliceTargetStopped, other: target.SessionId));
                    break;
                case PursuitEvent.Ticket:
                    End(pursuit, now, true, "ticket");
                    _driving.Ticket(target, pursuit.SpeedKph);
                    RewardPolicePlayer(pursuit, now, target.SessionId);
                    break;
                case PursuitEvent.Escaped:
                    End(pursuit, now, true, "escaped");
                    _driving.Escape(target);
                    if (pursuit.PolicePlayer is { } chaser)
                        _driving.Notify(chaser, DrivingNotice.PoliceEscaped, _driving.Messages.PoliceEscaped(pursuit.Name),
                            HudPackets.Toast(HudToastKind.PoliceEscaped, other: present ? target.SessionId : (byte)255));
                    break;
                case PursuitEvent.Lost when !present:
                    // Leaving the server doesn't get rid of the ticket
                    End(pursuit, now, true, "left");
                    _driving.TicketOffline(pursuit.Guid, pursuit.SpeedKph);
                    RewardPolicePlayer(pursuit, now, 255);
                    break;
                case PursuitEvent.Lost:
                    End(pursuit, now, false, "lost");
                    break;
            }

            if (present && pursuit.Timeline.Phase != PursuitPhase.Done && (e != PursuitEvent.None || now - pursuit.HudAt >= HudStopMilliseconds))
            {
                pursuit.HudAt = now;
                SendStop(pursuit, now, distance, inPlace, speedKph < _params.StopSpeedKph);
            }
        }
    }

    /// <summary>The stop banner of the player being stopped (HUD only)</summary>
    private void SendStop(Pursuit pursuit, long now, float distance, bool inPlace, bool standing)
    {
        var client = pursuit.Target.Client;
        if (!Hud.IsActive(client)) return;
        var packet = HudPackets.Stop(pursuit.Timeline, now, _params, pursuit.SpeedKph, distance, SlowLaneDirection > 0, pursuit.PoliceAhead, inPlace, standing,
            pursuit.PolicePlayer != null, _driving.PreviewTicket(pursuit.Guid, pursuit.SpeedKph));
        Hud.SendHud(client, packet);
    }

    private void RewardPolicePlayer(Pursuit pursuit, long now, byte driver)
    {
        if (pursuit.PolicePlayer is not { } police || !PoliceAlive(pursuit)) return;
        var key = (pursuit.PoliceGuid, pursuit.Guid);
        bool recently = _rewardedAt.TryGetValue(key, out long last) && now - last < (long)(_params.SameDriverRewardMinutes * 60_000);
        if (!recently) _rewardedAt[key] = now;
        _driving.RewardPolice(police, pursuit.Name, driver, recently);
    }

    private void End(Pursuit pursuit, long now, bool cooldown, string how)
    {
        lock (_lock)
        {
            _byTarget.Remove(pursuit.Target);
            _byPolice.Remove(pursuit.PoliceKey);
            if (cooldown) _cooldownUntil[pursuit.Guid] = now + (long)(_params.CooldownMinutes * 60_000);
        }

        // Hides the banner (the ticket card comes with the ticket)
        if (pursuit.Target.Client is { } client && client.Guid == pursuit.Guid) Hud.SendHud(client, HudPackets.StopEnded());

        Log.Information("Police: stop of {Player} ended ({How}), {Speed:F0} km/h, by {Police}", pursuit.Name, how, pursuit.SpeedKph,
            pursuit.PolicePlayer?.Client?.Name ?? "AI");
    }

    /// <summary>Starts a stop unless the player or the police car is already in one (both claimed under the lock)</summary>
    private bool TryStart(EntryCar target, ulong guid, string name, float kph, long now, AiState? ai, EntryCar? player)
    {
        var pursuit = new Pursuit
        {
            Target = target,
            Guid = guid,
            Name = name,
            PoliceAi = ai,
            PoliceSpawn = ai?.SpawnCounter ?? 0,
            PolicePlayer = player,
            PoliceGuid = player?.Client?.Guid ?? 0,
            Timeline = new PursuitTimeline(now),
            SpeedKph = kph
        };
        lock (_lock)
        {
            if (_byTarget.ContainsKey(target) || _byPolice.ContainsKey(pursuit.PoliceKey)) return false;
            _byTarget.Add(target, pursuit);
            _byPolice.Add(pursuit.PoliceKey, pursuit);
        }

        lock (_requestLock) _flags.Remove(target);
        Log.Information("Police: {Police} stops {Player} at {Speed:F0} km/h", player?.Client?.Name ?? $"AI {ai?.EntryCar.SessionId}", name, kph);
        _driving.Notify(target, DrivingNotice.StopRequest, _driving.Messages.StopRequest(kph));
        if (player != null)
            _driving.Notify(player, DrivingNotice.PoliceRequested, _driving.Messages.PoliceRequested(name),
                HudPackets.Toast(HudToastKind.PoliceRequested, other: target.SessionId));
        return true;
    }

    private bool IsBusy(object police)
    {
        lock (_lock) return _byPolice.ContainsKey(police);
    }

    private void Detect(long now)
    {
        if (_police.Count == 0 && _policePlayers.Count == 0)
        {
            _watches.Clear();
            lock (_requestLock) _flags.Clear();
            return;
        }

        float radarSquared = _params.RadarMeters * _params.RadarMeters;
        foreach (var car in _entryCarManager.EntryCars)
        {
            var client = car.Client;
            // Police players on duty are not stopped; off duty they are like anyone else
            if (car.AiControlled || client is not { HasSentFirstUpdate: true } || (car.IsPoliceSlot && IsOnDuty(car, now))) continue;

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
                if (IsBusy(police)) continue;
                float d2 = Vector3.DistanceSquared(police.Status.Position, car.Status.Position);
                // Same direction of travel: a police car on the other side of a two-way road doesn't count
                if (d2 < nearestSquared && Vector3.Dot(police.Status.Velocity, velocity) >= 0)
                {
                    nearest = police;
                    nearestSquared = d2;
                }
            }

            bool playerPoliceNear = _policePlayers.Any(p => p != car && Vector3.DistanceSquared(p.Status.Position, car.Status.Position) < radarSquared);

            ref var watch = ref CollectionsMarshal.GetValueRefOrAddDefault(_watches, car, out _);
            if (!watch.Update(now, velocity.Length() * 3.6f, nearest != null || playerPoliceNear, _params)) continue;

            float kph = watch.MaxKph;
            watch = default;
            string name = client.Name ?? $"#{car.SessionId}";
            // Police players near decide themselves: the AI police only stops players no police player can see
            if (!playerPoliceNear)
            {
                TryStart(car, client.Guid, name, kph, now, nearest, null);
                continue;
            }

            // Police players near: flag the player, they decide
            bool known;
            lock (_requestLock)
            {
                known = _flags.TryGetValue(car, out var flag) && now < flag.Until;
                _flags[car] = new Flag(now + (long)(_params.FlagSeconds * 1000), MathF.Max(kph, known ? flag.Kph : 0), client.Guid);
            }
            if (known) continue;
            foreach (var police in _policePlayers)
            {
                if (police == car || Vector3.DistanceSquared(police.Status.Position, car.Status.Position) >= radarSquared) continue;
                // The HUD's radio shows the flagged players
                _driving.Notify(police, DrivingNotice.Flagged, _driving.Messages.Flagged(name, kph));
                _onDutyUntil[police] = now + (long)(_params.FlagSeconds * 1000);
            }
        }

        foreach (var car in _watches.Keys)
        {
            if (car.Client == null) _watches.Remove(car);
        }

        lock (_requestLock)
        {
            foreach (var (car, flag) in _flags)
            {
                if (now >= flag.Until || car.Client?.Guid != flag.Guid) _flags.Remove(car);
            }
        }
    }

    /// <summary>A police player answering a radio message or making a stop</summary>
    private bool IsOnDuty(EntryCar police, long now)
    {
        if (IsBusy(police)) return true;
        if (_onDutyUntil.TryGetValue(police, out long until) && now < until) return true;
        _onDutyUntil.Remove(police);
        return false;
    }

    /// <summary>Police players: a headlight flash or the horn asks the nearest flagged player ahead to stop</summary>
    private void UpdatePolicePlayers(long now)
    {
        foreach (var car in _signals.Keys)
        {
            if (!_policePlayers.Contains(car)) _signals.Remove(car);
        }

        foreach (var police in _policePlayers)
        {
            ref var signals = ref CollectionsMarshal.GetValueRefOrAddDefault(_signals, police, out bool exists);
            long before = signals.LastSignal;
            signals.Sample(now, police.Status.StatusFlag);
            if (exists && signals.LastSignal != before && signals.LastSignal == now && !IsBusy(police))
                TryRequest(police, now);
        }
    }

    /// <summary>/stop of a police player: asks the nearest flagged player ahead to stop. Returns the reply</summary>
    public string RequestStop(EntryCar police)
    {
        if (!Enabled || !police.IsPoliceSlot || police.Client is not { } client || _driving.IsPoliceSuspended(client.Guid))
            return _driving.Messages.NotPolice();
        // Runs on the command thread; the flags are shared with the update loop under _requestLock
        return TryRequest(police, _sessionManager.ServerTimeMilliseconds) ? "" : _driving.Messages.PoliceNoTarget();
    }

    private bool TryRequest(EntryCar police, long now)
    {
        lock (_requestLock)
        {
            if (IsBusy(police)) return false;
            var (best, bestFlag) = PickTarget(police, now);
            return best != null && TryStart(best, bestFlag.Guid, best.Client?.Name ?? $"#{best.SessionId}", bestFlag.Kph, now, null, police);
        }
    }

    /// <summary>The flagged player a flash, the horn or /stop would ask to stop now: the nearest ahead within PlayerRequestMeters. Call with _requestLock held</summary>
    private (EntryCar? Car, Flag Flag) PickTarget(EntryCar police, long now)
    {
        var forward = police.Status.Velocity;
        EntryCar? best = null;
        float bestDistance = _params.PlayerRequestMeters;
        Flag bestFlag = default;
        foreach (var (car, flag) in _flags)
        {
            if (car == police || now >= flag.Until || car.Client?.Guid != flag.Guid) continue;
            lock (_lock)
            {
                if (_byTarget.ContainsKey(car)) continue;
            }

            var offset = car.Status.Position - police.Status.Position;
            float distance = offset.Length();
            // Ahead of the police car (or anywhere close when it stands still)
            if (distance < bestDistance && (forward.LengthSquared() < 1 || Vector3.Dot(offset, forward) > 0))
            {
                best = car;
                bestDistance = distance;
                bestFlag = flag;
            }
        }

        return (best, bestFlag);
    }

    /// <summary>The radio of police players on the HUD: the flagged players nearby, on change or every 2 s</summary>
    private void SendRadios(long now)
    {
        foreach (var police in _radioSent.Keys)
        {
            if (!_policePlayers.Contains(police)) _radioSent.Remove(police);
        }

        foreach (var police in _policePlayers)
        {
            if (police.Client is not { } client || !Hud.IsActive(client)) continue;

            var radio = new HudRadioPacket { RequestMeters = HudEncode.U16(_params.PlayerRequestMeters) };
            if (_onDutyUntil.TryGetValue(police, out long until) && now < until) radio.Duty = HudEncode.U16((until - now) / 1000.0);
            lock (_requestLock)
            {
                var near = _flags
                    .Where(f => f.Key != police && now < f.Value.Until && f.Key.Client?.Guid == f.Value.Guid)
                    .Select(f => (Car: f.Key, f.Value.Kph, Distance: Vector3.Distance(f.Key.Status.Position, police.Status.Position)))
                    .Where(f => f.Distance < RadioMeters)
                    .OrderBy(f => f.Distance)
                    .Take(HudRadioPacket.Slots)
                    .ToList();
                var (next, _) = PickTarget(police, now);
                for (int i = 0; i < near.Count; i++)
                {
                    radio.Set(i, near[i].Car.SessionId, HudEncode.U16(near[i].Kph));
                    if (near[i].Car == next) radio.Next = (byte)i;
                }
            }

            lock (_lock)
            {
                if (_byPolice.TryGetValue(police, out var own))
                {
                    radio.StopId = own.Target.SessionId;
                    radio.StopPhase = own.Timeline.Phase == PursuitPhase.Stopped ? HudStopPhase.Stopped : HudStopPhase.Requested;
                }
            }

            string key = $"{radio.Duty}|{radio.Id0}:{radio.Kph0}|{radio.Id1}:{radio.Kph1}|{radio.Id2}:{radio.Kph2}|{radio.Id3}:{radio.Kph3}|{radio.Next}|{radio.StopId}:{radio.StopPhase}";
            if (_radioSent.TryGetValue(police, out var sent) && sent.Key == key && now - sent.At < HudRadioRepeatMilliseconds) continue;
            _radioSent[police] = (now, key);
            Hud.SendHud(client, radio);
        }
    }

    /// <summary>
    /// The position is in the lane on the slow side of the road, or beyond it (shoulder), or off the road. Measured from
    /// the slow side lane at the nearest AI spline point, across towards the slow side. Without AI splines: anywhere
    /// </summary>
    public bool InPullOverPlace(Vector3 position)
    {
        if (_spline == null) return true;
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
        ref readonly var point = ref _spline!.Points[pointId];
        int neighborId = direction < 0 ? point.LeftId : point.RightId;
        return neighborId >= 0 && _spline.Operations.IsSameDirection(pointId, neighborId) ? neighborId : -1;
    }
}
