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

/// <summary>What a police AI car is doing: the player it measures or stops, how far it is, and how the player brakes (m/s^2, smoothed)</summary>
public readonly record struct PoliceAssignment(EntryCar Target, PursuitPhase Phase, float TargetAcceleration = 0);

/// <summary>
/// ACGarage (Driving.Police): police see players above SpeedCapKph within RadarMeters and ask them by chat to pull over
/// to the slow side, then give a ticket once they stand there; not stopping is an escape.
/// - AI police (driver type police, unmarked) first measure the speed by following the player (SpeedMeasurement,
///   nothing shown), then ask with the measured speed and drive by themselves (AiState): they stay behind the player
///   and stop behind it. When they can't come, the stop is cancelled with a notice, without a ticket.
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
    // Debug log: where the AI police is, once a minute while players drive; a player above the cap near one, at most this often
    private const int StatusLogMilliseconds = 60_000;
    private const int NearLogMilliseconds = 10_000;

    private sealed class Pursuit
    {
        public required EntryCar Target { get; init; }
        public required ulong Guid { get; init; }
        public required string Name { get; init; }
        public AiState? PoliceAi { get; init; }
        public int PoliceSpawn { get; init; }
        public EntryCar? PolicePlayer { get; init; }
        public ulong PoliceGuid { get; init; }
        /// <summary>AI police: the measurement before the stop request</summary>
        public SpeedMeasurement? Measurement { get; init; }
        /// <summary>The stop from its request on; null while measuring</summary>
        public PursuitTimeline? Timeline { get; set; }
        public PursuitPhase Phase => Timeline?.Phase ?? PursuitPhase.Measuring;
        /// <summary>Speed of the violation: measured (AI police), or the radar's (police players)</summary>
        public float SpeedKph { get; set; }
        // The player's speed (m/s) at the last update and its smoothed acceleration, for the AI police following it
        public float TargetSpeed { get; set; } = -1;
        public long TargetSpeedAt { get; set; }
        public float TargetAcceleration { get; set; }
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
    private long _statusAt;
    private readonly Dictionary<EntryCar, long> _nearLoggedAt = new();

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

    /// <summary>
    /// A stop of this car is going on: it was asked to stop, the stop is being confirmed or the ticket is being
    /// written. Not while an AI police car only measures its speed (nothing was asked of the player yet).
    /// </summary>
    public bool IsStopInProgress(EntryCar car)
    {
        lock (_lock)
        {
            return _byTarget.TryGetValue(car, out var pursuit) && pursuit.Phase is PursuitPhase.Requested or PursuitPhase.Stopped;
        }
    }

    /// <summary>The stop this police AI car takes part in, if any (called from the AI obstacle detection)</summary>
    public bool TryGetAssignment(AiState police, out PoliceAssignment assignment)
    {
        lock (_lock)
        {
            if (_byPolice.TryGetValue(police, out var pursuit) && pursuit.PoliceSpawn == police.SpawnCounter)
            {
                assignment = new PoliceAssignment(pursuit.Target, pursuit.Phase, pursuit.TargetAcceleration);
                return true;
            }
        }

        assignment = default;
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStatus();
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

    /// <summary>One tick of the police (every TickMilliseconds; internal for the simulation tests)</summary>
    internal void Update(long now)
    {
        _police.Clear();
        _policePlayers.Clear();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car.AiControlled && car.DriverTypes.Contains(AiDriverType.Police)) car.CopyAiStates(_police);
            if (car.IsPoliceSlot && car.Client is { HasSentFirstUpdate: true } client && !_driving.IsPoliceSuspended(client.Guid)) _policePlayers.Add(car);
        }
        _police.RemoveAll(s => !s.Initialized || s.DriverType != AiDriverType.Police);

        LogWhereThePoliceIs(now);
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

    /// <summary>
    /// AI police: along the road (its lane's direction) from the police car to the player, centre to centre; + = the
    /// police car is behind. Police players: 0 (not used)
    /// </summary>
    private float PoliceBehind(Pursuit pursuit)
    {
        if (pursuit.PoliceAi is not { } ai || _spline == null) return 0;
        var forward = _spline.Operations.GetForwardVector(ai.CurrentSplinePointId);
        if (forward.LengthSquared() < 1e-6f) return 0;
        return Vector3.Dot(pursuit.Target.Status.Position - ai.Status.Position, Vector3.Normalize(forward));
    }

    private void UpdatePursuits(long now)
    {
        _pursuits.Clear();
        lock (_lock) _pursuits.AddRange(_byTarget.Values);

        foreach (var pursuit in _pursuits)
        {
            SampleTarget(pursuit, now);
            if (pursuit.Timeline is not { } timeline)
            {
                UpdateMeasurement(pursuit, now);
                continue;
            }

            var target = pursuit.Target;
            bool present = target.Client is { HasSentFirstUpdate: true } client && client.Guid == pursuit.Guid;
            bool alive = PoliceAlive(pursuit);
            float speedKph = target.Status.Velocity.Length() * 3.6f;
            float distance = Vector3.Distance(PolicePosition(pursuit), target.Status.Position);
            bool inPlace = present && speedKph < _params.StopSpeedKph && InPullOverPlace(target.Status.Position);
            bool policeStopped = alive && PoliceSpeed(pursuit) < 1 && distance < PursuitTimeline.ReachMeters(_params);

            // Police players: the radar's speed goes up while the player keeps speeding after the request. The AI
            // police's measured speed stays
            if (pursuit.PolicePlayer != null && timeline.Phase == PursuitPhase.Requested && speedKph > _params.SpeedCapKph)
                pursuit.SpeedKph = MathF.Max(pursuit.SpeedKph, speedKph);
            // Ahead or behind along the player's way (kept while it stands)
            var velocity = target.Status.Velocity;
            if (velocity.LengthSquared() > 4) pursuit.PoliceAhead = Vector3.Dot(PolicePosition(pursuit) - target.Status.Position, velocity) > 0;

            var input = new PursuitInput(present, alive, speedKph, inPlace, distance, policeStopped, alive ? PoliceBehind(pursuit) : 0);
            var e = timeline.Update(now, in input, _params);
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
                    // The police car is gone (or the police player): the player is told, not left waiting
                    End(pursuit, now, false, "lost the police car");
                    _driving.Notify(target, DrivingNotice.StopCancelled, _driving.Messages.StopCancelled(), HudPackets.Toast(HudToastKind.StopCancelled));
                    break;
                case PursuitEvent.Cancelled:
                    // The police car can't come: no ticket, and not measured again at once
                    End(pursuit, now, false, $"cancelled, the police car {(input.PoliceBehindMeters < 0 ? "passed the player" : "did not arrive")}",
                        (long)(_params.MeasureCooldownSeconds * 1000));
                    _driving.Notify(target, DrivingNotice.StopCancelled, _driving.Messages.StopCancelled(), HudPackets.Toast(HudToastKind.StopCancelled));
                    break;
            }

            if (present && timeline.Phase != PursuitPhase.Done && (e != PursuitEvent.None || now - pursuit.HudAt >= HudStopMilliseconds))
            {
                pursuit.HudAt = now;
                SendStop(pursuit, now, distance, inPlace, speedKph < _params.StopSpeedKph);
            }
        }
    }

    /// <summary>The player's acceleration, smoothed: the AI police following it brakes in time when it brakes hard</summary>
    private static void SampleTarget(Pursuit pursuit, long now)
    {
        float speed = pursuit.Target.Status.Velocity.Length();
        long dt = now - pursuit.TargetSpeedAt;
        if (pursuit.TargetSpeed >= 0 && dt is > 0 and < 1000)
            pursuit.TargetAcceleration += 0.5f * ((speed - pursuit.TargetSpeed) / (dt / 1000.0f) - pursuit.TargetAcceleration);
        else if (dt > 0)
            pursuit.TargetAcceleration = 0;
        pursuit.TargetSpeed = speed;
        pursuit.TargetSpeedAt = now;
    }

    /// <summary>
    /// AI police measuring a player's speed by following it (nothing shown). Completed: the stop request with the
    /// measured speed. Given up: back to traffic quietly, the player isn't measured again for MeasureCooldownSeconds
    /// </summary>
    private void UpdateMeasurement(Pursuit pursuit, long now)
    {
        var target = pursuit.Target;
        var measurement = pursuit.Measurement!;
        bool present = target.Client is { HasSentFirstUpdate: true } client && client.Guid == pursuit.Guid;
        bool alive = PoliceAlive(pursuit);
        var input = new MeasureInput(present, alive, target.Status.Velocity.Length() * 3.6f, alive ? PoliceBehind(pursuit) : 0);
        switch (measurement.Update(now, in input, _params))
        {
            case MeasureEvent.Completed:
                Request(pursuit, now, measurement.MeasuredKph);
                break;
            case MeasureEvent.Abandoned:
                End(pursuit, now, false, $"measurement given up ({measurement.End}) after {(now - measurement.StartedAt) / 1000.0:F1} s",
                    measurement.End == MeasureEnd.Lost ? 0 : (long)(_params.MeasureCooldownSeconds * 1000));
                break;
        }
    }

    /// <summary>The stop banner of the player being stopped (HUD only)</summary>
    private void SendStop(Pursuit pursuit, long now, float distance, bool inPlace, bool standing)
    {
        var client = pursuit.Target.Client;
        if (!Hud.IsActive(client)) return;
        var packet = HudPackets.Stop(pursuit.Timeline!, now, _params, pursuit.SpeedKph, distance, SlowLaneDirection > 0, pursuit.PoliceAhead, inPlace, standing,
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

    /// <param name="cooldown">Not stopped again for CooldownMinutes (a ticket or an escape)</param>
    /// <param name="shortCooldownMilliseconds">Otherwise not measured or stopped again for this long (a measurement given up, a cancelled stop)</param>
    private void End(Pursuit pursuit, long now, bool cooldown, string how, long shortCooldownMilliseconds = 0)
    {
        lock (_lock)
        {
            _byTarget.Remove(pursuit.Target);
            _byPolice.Remove(pursuit.PoliceKey);
            long until = cooldown ? now + (long)(_params.CooldownMinutes * 60_000) : shortCooldownMilliseconds > 0 ? now + shortCooldownMilliseconds : 0;
            if (until > 0) _cooldownUntil[pursuit.Guid] = Math.Max(until, _cooldownUntil.GetValueOrDefault(pursuit.Guid));
        }

        // Hides the banner (the ticket card comes with the ticket). Nothing was shown during a measurement
        if (pursuit.Timeline != null && pursuit.Target.Client is { } client && client.Guid == pursuit.Guid) Hud.SendHud(client, HudPackets.StopEnded());

        Log.Information("Police: {What} of {Player} ended ({How}), {Speed:F0} km/h, by {Police}", pursuit.Timeline != null ? "stop" : "measurement", pursuit.Name, how,
            pursuit.SpeedKph, pursuit.PolicePlayer?.Client?.Name ?? $"AI {pursuit.PoliceAi?.EntryCar.SessionId}");
    }

    /// <summary>At the start: what the police does on this server, and why when it can't stop anyone</summary>
    private void LogStatus()
    {
        // Driving off: DrivingService already says why (not an official server, not confirmed)
        if (!_driving.Enabled) return;
        var aiParams = _configuration.Extra.AiParams;
        bool driverTypes = _configuration.Extra.EnableAi && aiParams.DriverTypes.Enabled && aiParams.FollowingModel == AiFollowingModel.Acc && aiParams.LaneChanges.Enabled;
        // The entry list's slots, not the cars' AiMode: without EnableAi every car is None, and the warning below says why
        var aiModels = _configuration.EntryList.Cars.Take(_entryCarManager.EntryCars.Length)
            .Where(e => e.AiMode != AiMode.None && AiDriverTypes.Parse(e.AiDriverTypes).Contains(AiDriverType.Police)).Select(e => e.Model).ToList();
        int playerSlots = _entryCarManager.EntryCars.Count(c => c.IsPoliceSlot);
        foreach (var (warning, line) in StatusLines(_params.Enabled, _params.SpeedCapKph, driverTypes, aiModels, playerSlots))
        {
            if (warning) Log.Warning("{Line}", line);
            else Log.Information("{Line}", line);
        }
    }

    /// <summary>The start's police lines (internal for the tests): true = a warning</summary>
    internal static List<(bool Warning, string Line)> StatusLines(bool enabled, float capKph, bool driverTypes, IReadOnlyList<string> aiModels, int playerSlots)
    {
        if (!enabled) return [(false, "Police: off (Driving.Police.Enabled is false), the AI police slots drive as normal traffic")];
        if (aiModels.Count == 0 && playerSlots == 0)
            return [(true, "Police: on, but no slot is a police car (AI_DRIVER_TYPES=police or ACG_ROLE=police): nobody is stopped")];

        var lines = new List<(bool, string)>();
        string models = string.Join(", ", aiModels.GroupBy(m => m).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));
        lines.Add((false, $"Police: on, players above {capKph:F0} km/h are stopped; {aiModels.Count} AI police slots{(aiModels.Count > 0 ? $" ({models})" : "")}, {playerSlots} police player slots"));
        if (aiModels.Count > 0 && !driverTypes)
            lines.Add((true, "Police: AI driver types are off (they need EnableAi, AiParams.DriverTypes.Enabled, the Acc following model and lane changes): the AI police slots drive as normal traffic"));
        return lines;
    }

    /// <summary>Debug, once a minute while players drive: how many AI police cars are on the road and how far the nearest is from each player</summary>
    private void LogWhereThePoliceIs(long now)
    {
        if (now - _statusAt < StatusLogMilliseconds) return;
        _statusAt = now;
        var players = _entryCarManager.EntryCars.Where(c => !c.AiControlled && c.Client is { HasSentFirstUpdate: true }).ToList();
        if (players.Count == 0) return;

        var nearest = players.Take(8).Select(p =>
        {
            float best = float.MaxValue;
            foreach (var police in _police) best = MathF.Min(best, Vector3.Distance(police.Status.Position, p.Status.Position));
            string name = p.Client?.Name ?? $"#{p.SessionId}";
            return best < float.MaxValue ? $"{name} {best:F0} m" : $"{name} -";
        });
        Log.Debug("Police: {Count} AI police cars on the road; nearest to {Players}", _police.Count, string.Join(", ", nearest));
    }

    /// <summary>Claims the player and the police car for a pursuit, unless either is already in one (under the lock)</summary>
    private bool TryClaim(Pursuit pursuit)
    {
        lock (_lock)
        {
            if (_byTarget.ContainsKey(pursuit.Target) || _byPolice.ContainsKey(pursuit.PoliceKey)) return false;
            _byTarget.Add(pursuit.Target, pursuit);
            _byPolice.Add(pursuit.PoliceKey, pursuit);
        }

        lock (_requestLock) _flags.Remove(pursuit.Target);
        return true;
    }

    /// <summary>AI police: starts measuring the player's speed by following it, unless the player or the police car is busy</summary>
    private bool TryMeasure(EntryCar target, ulong guid, string name, float radarKph, long now, AiState ai)
    {
        var pursuit = new Pursuit
        {
            Target = target,
            Guid = guid,
            Name = name,
            PoliceAi = ai,
            PoliceSpawn = ai.SpawnCounter,
            Measurement = new SpeedMeasurement(now)
        };
        if (!TryClaim(pursuit)) return false;
        Log.Information("Police: AI {Police} measures {Player} ({Speed:F0} km/h on the radar)", ai.EntryCar.SessionId, name, radarKph);
        return true;
    }

    /// <summary>
    /// Starts a stop request at once (police players; internal for the simulation tests), unless the player or the
    /// police car is busy
    /// </summary>
    internal bool TryStart(EntryCar target, ulong guid, string name, float kph, long now, AiState? ai, EntryCar? player)
    {
        var pursuit = new Pursuit
        {
            Target = target,
            Guid = guid,
            Name = name,
            PoliceAi = ai,
            PoliceSpawn = ai?.SpawnCounter ?? 0,
            PolicePlayer = player,
            PoliceGuid = player?.Client?.Guid ?? 0
        };
        if (!TryClaim(pursuit)) return false;
        Request(pursuit, now, kph);
        return true;
    }

    /// <summary>The stop request: the timeline starts, the player is told the speed and the limit</summary>
    private void Request(Pursuit pursuit, long now, float kph)
    {
        pursuit.SpeedKph = kph;
        lock (_lock) pursuit.Timeline = new PursuitTimeline(now, aiPolice: pursuit.PoliceAi != null);
        var target = pursuit.Target;
        Log.Information("Police: {Police} stops {Player} at {Speed:F0} km/h", pursuit.PolicePlayer?.Client?.Name ?? $"AI {pursuit.PoliceAi?.EntryCar.SessionId}", pursuit.Name, kph);
        _driving.Notify(target, DrivingNotice.StopRequest, _driving.Messages.StopRequest(kph, _params.SpeedCapKph));
        if (pursuit.PolicePlayer is { } player)
            _driving.Notify(player, DrivingNotice.PoliceRequested, _driving.Messages.PoliceRequested(pursuit.Name),
                HudPackets.Toast(HudToastKind.PoliceRequested, other: target.SessionId));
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
            if (nearest != null && velocity.Length() * 3.6f > _params.SpeedCapKph
                && (!_nearLoggedAt.TryGetValue(car, out long loggedAt) || now - loggedAt >= NearLogMilliseconds))
            {
                _nearLoggedAt[car] = now;
                Log.Debug("Police: {Player} at {Speed:F0} km/h, {Distance:F0} m from AI police {Police}", client.Name ?? $"#{car.SessionId}",
                    velocity.Length() * 3.6f, MathF.Sqrt(nearestSquared), nearest.EntryCar.SessionId);
            }

            ref var watch = ref CollectionsMarshal.GetValueRefOrAddDefault(_watches, car, out _);
            if (!watch.Update(now, velocity.Length() * 3.6f, nearest != null || playerPoliceNear, _params)) continue;

            float kph = watch.MaxKph;
            watch = default;
            string name = client.Name ?? $"#{car.SessionId}";
            // Police players near decide themselves: the AI police only measures players no police player can see
            if (!playerPoliceNear)
            {
                if (nearest != null) TryMeasure(car, client.Guid, name, kph, now, nearest);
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
        foreach (var car in _nearLoggedAt.Keys)
        {
            if (car.Client == null) _nearLoggedAt.Remove(car);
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
                    radio.StopPhase = own.Phase == PursuitPhase.Stopped ? HudStopPhase.Stopped : HudStopPhase.Requested;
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
