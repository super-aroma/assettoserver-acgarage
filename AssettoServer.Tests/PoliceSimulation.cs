using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Tests;

/// <summary>
/// A straight road with AI police and traffic and one scripted player, driven by the real AiState and PoliceService code
/// on a simulated clock (the server time is a stopped Stopwatch moved forward step by step). Movement at 50 Hz, obstacle
/// detection and the police update at 10 Hz, as on the server. The player's chat and HUD packets are collected.
/// The road runs along +X; lane 0 is the leftmost lane (z = 0) and the slow lane (RightLaneOffsetKph >= 0, as in Japan),
/// lane i is at z = i * LaneWidthMeters; the shoulder is left of lane 0 (z &lt; 0).
/// </summary>
internal sealed class PoliceSimulation : IDisposable
{
    public const float PointSpacingMeters = 2.0f;
    private const int MoveStepMilliseconds = 20;
    private const int DetectionEveryMoves = 5;

    private readonly string _splinePath;
    private readonly SessionManager _session;
    private readonly Stopwatch _clock = new();
    private readonly EntryCarManager _manager;
    private readonly WeatherManager _weather;
    private readonly AiPlayerLanes _playerLanes;
    private readonly AiMerges _merges;
    private readonly AiTrace _trace;
    private readonly List<EntryCar> _cars = new();
    private readonly int _pointsPerLane;
    private int _moves;

    public ACServerConfiguration Configuration { get; }
    public PoliceParams Police => Configuration.Extra.Driving.Police;
    public AiSpline Spline { get; }
    public PoliceService PoliceService { get; }
    public ClosureService Closures { get; }
    public CourtesyService Courtesy { get; }
    public DrivingService Driving { get; }
    public List<AiState> Ai { get; } = new();
    public List<PolicePlayer> Players { get; } = new();
    public long Now => _session.ServerTimeMilliseconds;
    /// <summary>Lane closures and thank-you hazards take part in the run (off: the police tests stay as they were)</summary>
    public bool RunClosures { get; set; }
    public bool RunCourtesy { get; set; }

    /// <param name="curveFromMeters">The road bends from there on with <paramref name="curveRadius"/> (to the right, towards the higher lanes); 0 = straight</param>
    /// <param name="lastLaneFromMeters">The last lane begins there (a lane added on the right), 0 = everywhere</param>
    public PoliceSimulation(int lanes = 3, Action<ACExtraConfiguration>? configure = null, float lengthMeters = 6000, float curveFromMeters = 0, float curveRadius = 0,
        float lastLaneFromMeters = 0)
    {
        var extra = new ACExtraConfiguration();
        var ai = extra.AiParams;
        ai.MaxSpeedKph = 80;
        ai.RightLaneOffsetKph = 10;
        ai.Acc.DesiredSpeedVariationPercent = 0;
        ai.Acc.SlowDriverShare = 0;
        ai.Acc.MinTimeHeadwaySeconds = ai.Acc.MaxTimeHeadwaySeconds = 0.8f;
        ai.Acc.MinStandstillGapMeters = ai.Acc.MaxStandstillGapMeters = 2.0f;
        ai.Acc.MinAccelerationFactor = ai.Acc.MaxAccelerationFactor = 0.8f;
        ai.Acc.MinComfortableDecelerationMs2 = ai.Acc.MaxComfortableDecelerationMs2 = 2.5f;
        ai.LaneChanges.AggressiveDriverShare = 0;
        ai.LaneChanges.MinDurationSeconds = ai.LaneChanges.MaxDurationSeconds = 4.0f;
        ai.LaneChanges.MinIndicatorSeconds = ai.LaneChanges.MaxIndicatorSeconds = 0.8f;
        // An official server: Driving and the police run (nothing is sent to the ranking server, its uploader doesn't run)
        extra.Driving.Enabled = true;
        extra.Driving.Hud = false;
        extra.Driving.DataFolder = Path.Combine(Path.GetTempPath(), $"acg_police_sim_{Guid.NewGuid():N}");
        extra.Driving.Ranking = new RankingParams
        {
            Url = "https://ac-garage-ranking.studioaroma-game.workers.dev", ServerId = "sim", Key = new string('k', 32), Salt = new string('s', 32)
        };
        // Builds that also ask the ranking server at the start whether it knows the server (DrivingParams.Registered)
        typeof(DrivingParams).GetProperty("Registered")?.SetValue(extra.Driving, true);
        configure?.Invoke(extra);

        Configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(Configuration, extra);

        _session = (SessionManager)RuntimeHelpers.GetUninitializedObject(typeof(SessionManager));
        typeof(SessionManager).GetField("_timeSource", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_session, _clock);
        SetTime(1000);

        _manager = (EntryCarManager)RuntimeHelpers.GetUninitializedObject(typeof(EntryCarManager));
        SetEntryCars();

        _weather = (WeatherManager)RuntimeHelpers.GetUninitializedObject(typeof(WeatherManager));
        typeof(WeatherManager).GetProperty(nameof(WeatherManager.CurrentWeather))!.SetValue(_weather, new WeatherData(null!, null!));

        _pointsPerLane = (int)(lengthMeters / PointSpacingMeters) + 1;
        _splinePath = Path.Combine(Path.GetTempPath(), $"acg_police_sim_{Guid.NewGuid():N}.aic1");
        new AiSplineWriter().ToFile(BuildRoad(lanes, _pointsPerLane, ai.LaneWidthMeters, curveFromMeters, curveRadius, lastLaneFromMeters), _splinePath);
        Spline = new AiSpline(_splinePath);

        _merges = new AiMerges(Configuration, Spline);
        _playerLanes = new AiPlayerLanes(Configuration, _manager, Spline);
        _trace = new AiTrace(Configuration, _session, _manager, Spline, _merges);
        Driving = new DrivingService(Configuration, _manager, _session, [Spline], new DrivingHud(Configuration, null!, null!, null!));
        PoliceService = new PoliceService(Configuration, _manager, _session, [Spline], Driving);
        Closures = new ClosureService(Configuration, _manager, _session, [Spline], [_merges], Driving);
        Courtesy = new CourtesyService(Configuration, _manager, _session, [Spline], Driving);
    }

    private static MutableAiSpline BuildRoad(int lanes, int pointsPerLane, float laneWidth, float curveFrom, float curveRadius, float lastLaneFrom)
    {
        // Along the road at s (m), lateral z: straight along +X, then (curveRadius > 0) an arc bending towards +z
        Vector3 At(float along, float z)
        {
            if (curveRadius <= 0 || along <= curveFrom) return new Vector3(along, 0, z);
            float angle = (along - curveFrom) / curveRadius;
            var centre = new Vector3(curveFrom + curveRadius * MathF.Sin(angle), 0, curveRadius - curveRadius * MathF.Cos(angle));
            return centre + new Vector3(-MathF.Sin(angle), 0, MathF.Cos(angle)) * z;
        }

        var splines = new Dictionary<string, FastLane>();
        int id = 0;
        for (int lane = 0; lane < lanes; lane++)
        {
            int first = lane == lanes - 1 && lastLaneFrom > 0 ? (int)(lastLaneFrom / PointSpacingMeters) : 0;
            int count = pointsPerLane - first;
            var points = new SplinePoint[count];
            for (int i = 0; i < count; i++)
            {
                float along = (first + i) * PointSpacingMeters;
                points[i] = new SplinePoint
                {
                    Id = id + i,
                    Position = At(along, lane * laneWidth),
                    Radius = curveRadius > 0 && along > curveFrom ? curveRadius : 100_000,
                    Length = i < count - 1 ? Vector3.Distance(At(along, lane * laneWidth), At(along + PointSpacingMeters, lane * laneWidth)) : 1,
                    JunctionStartId = -1,
                    JunctionEndId = -1,
                    PreviousId = i > 0 ? id + i - 1 : -1,
                    NextId = i < count - 1 ? id + i + 1 : -1,
                    LeftId = -1,
                    RightId = -1,
                    LanesId = -1
                };
            }

            splines.Add($"fast_lane{lane}.ai", new FastLane { Name = $"lane{lane}", Points = points });
            id += count;
        }

        return new MutableAiSpline(splines, laneWidth);
    }

    private static void SetBackingField(object target, string property, object? value) =>
        target.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private void SetTime(long milliseconds) =>
        // A stopped Stopwatch: ElapsedMilliseconds = _elapsed (Stopwatch ticks) converted
        typeof(Stopwatch).GetField("_elapsed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_clock, milliseconds * Stopwatch.Frequency / 1000);

    private void SetEntryCars() => SetBackingField(_manager, nameof(EntryCarManager.EntryCars), _cars.ToArray());

    public int PointAt(int lane, float x) => lane * _pointsPerLane + Math.Clamp((int)MathF.Round(x / PointSpacingMeters), 0, _pointsPerLane - 2);

    /// <summary>A slot of this type with AI states that aren't on the road (a lane closure may take them); the first one</summary>
    public AiState AddIdleAi(AiDriverType type, int states = 1)
    {
        var created = new List<AiState>();
        var car = new EntryCar(type == AiDriverType.Work ? "work_car" : "traffic_car", null, (byte)_cars.Count,
            c =>
            {
                var state = new AiState(c, _session, _weather, Configuration, _manager, Spline, _trace, _playerLanes, _merges, PoliceService, Closures);
                created.Add(state);
                return state;
            },
            _session, Configuration, _manager, Spline)
        {
            AiControlled = true,
            AiMode = AiMode.Fixed,
            DriverTypes = [type]
        };
        car.SetAiOverbooking(states);
        _cars.Add(car);
        SetEntryCars();
        Ai.AddRange(created);
        return created[0];
    }

    /// <summary>An AI car (one state in its own slot) of this type at <paramref name="x"/> in a lane, at its desired speed</summary>
    public AiState AddAi(int lane, float x, AiDriverType type)
    {
        AiState? state = null;
        var car = new EntryCar(type == AiDriverType.Police ? "police_car" : "traffic_car", null, (byte)_cars.Count,
            c => state = new AiState(c, _session, _weather, Configuration, _manager, Spline, _trace, _playerLanes, _merges, PoliceService, Closures),
            _session, Configuration, _manager, Spline)
        {
            AiControlled = true,
            AiMode = AiMode.Fixed,
            DriverTypes = [type]
        };
        car.SetAiOverbooking(1);
        _cars.Add(car);
        SetEntryCars();

        state!.Teleport(PointAt(lane, x));
        Ai.Add(state);
        return state;
    }

    public PolicePlayer AddPlayer(float z, float x, float speedKph, ulong guid = 76561190000000001)
    {
        var car = new EntryCar("player_car", null, (byte)_cars.Count, _ => null!, _session, Configuration, _manager, Spline);
        var client = (ACTcpClient)RuntimeHelpers.GetUninitializedObject(typeof(ACTcpClient));
        typeof(ACTcpClient).GetProperty(nameof(ACTcpClient.HasSentFirstUpdate))!.SetValue(client, true);
        client.IsConnected = true;
        client.Name = $"Player{car.SessionId}";
        client.Guid = guid;
        client.EntryCar = car;
        var packets = Channel.CreateUnbounded<IOutgoingNetworkPacket>();
        SetBackingField(client, "OutgoingPacketChannel", packets);
        car.Client = client;
        _cars.Add(car);
        SetEntryCars();

        var player = new PolicePlayer(car, packets) { DesiredSpeed = speedKph / 3.6f, Speed = speedKph / 3.6f, TargetZ = z };
        player.Place(z, x);
        Players.Add(player);
        return player;
    }

    /// <summary>The player's HUD script said hello: it gets the HUD's online events (and the chat only for the stop request and its cancellation)</summary>
    public void ActivateHud(PolicePlayer player) =>
        typeof(DrivingHud).GetMethod("OnHello", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Driving.Hud, [player.Car.Client!, new HudHelloPacket { State = 1 }]);

    /// <summary>Runs the simulation for <paramref name="seconds"/>, or until <paramref name="until"/> holds after a detection</summary>
    public void Run(float seconds, Func<bool>? until = null)
    {
        long end = Now + (long)(seconds * 1000);
        while (Now < end)
        {
            SetTime(Now + MoveStepMilliseconds);
            float dt = MoveStepMilliseconds / 1000.0f;
            foreach (var player in Players) player.Drive(this, dt);

            if (++_moves % DetectionEveryMoves == 0)
            {
                _playerLanes.Update(Now);
                foreach (var state in Ai) state.DetectObstacles();
                PoliceService.Update(Now);
                if (RunClosures) Closures.Update(Now);
                if (RunCourtesy) Courtesy.Update(Now);
                foreach (var player in Players) player.Receive(this);
                if (until?.Invoke() == true) return;
            }

            foreach (var state in Ai) state.Update();
        }
    }

    public void Dispose()
    {
        Spline.Dispose();
        try { File.Delete(_splinePath); } catch (IOException) { }
    }
}

/// <summary>
/// A player driven by a script: drives at <see cref="DesiredSpeed"/> (accelerating at 4 m/s^2, braking at
/// <see cref="BrakeMs2"/>) and moves sideways to <see cref="TargetZ"/> at 2 m/s. Collects its chat messages and HUD
/// packets; with <see cref="Complies"/> it pulls over to the shoulder and stops <see cref="ReactionSeconds"/> after the
/// stop request.
/// </summary>
internal sealed class PolicePlayer
{
    private readonly Channel<IOutgoingNetworkPacket> _packets;

    public EntryCar Car { get; }
    public float Speed { get; set; }
    public float DesiredSpeed { get; set; }
    public float TargetZ { get; set; }
    public float BrakeMs2 { get; set; } = 6;
    /// <summary>The hazards are on (sent with the position updates, CarStatusFlags.HazardsOn)</summary>
    public bool Hazards { get; set; }
    public bool Complies { get; set; } = true;
    public float ReactionSeconds { get; set; } = 1;
    /// <summary>Where the player pulls over to (m, z of the road)</summary>
    public float ShoulderZ { get; set; } = -2.2f;
    public List<(long Time, string Text)> Chat { get; } = new();
    public List<(long Time, HudStopPacket Packet)> Stops { get; } = new();
    public List<(long Time, HudToastPacket Packet)> Toasts { get; } = new();
    public long RequestedAt { get; private set; } = -1;

    public PolicePlayer(EntryCar car, Channel<IOutgoingNetworkPacket> packets)
    {
        Car = car;
        _packets = packets;
    }

    public float X => Car.Status.Position.X;
    public float Z => Car.Status.Position.Z;

    public void Place(float z, float x)
    {
        Car.Status.Position = new Vector3(x, 0, z);
        Car.Status.Velocity = new Vector3(Speed, 0, 0);
    }

    public void Receive(PoliceSimulation sim)
    {
        while (_packets.Reader.TryRead(out var packet))
        {
            switch (packet)
            {
                case ChatMessage chat:
                    Chat.Add((sim.Now, chat.Message));
                    break;
                case HudStopPacket stop:
                    Stops.Add((sim.Now, stop));
                    break;
                case HudToastPacket toast:
                    Toasts.Add((sim.Now, toast));
                    break;
            }
        }

        if (RequestedAt < 0 && Chat.Any(c => c.Text.Contains("止まってください") || c.Text.Contains("Pull over"))) RequestedAt = sim.Now;
    }

    public void Drive(PoliceSimulation sim, float dt)
    {
        if (Complies && RequestedAt >= 0 && sim.Now - RequestedAt >= ReactionSeconds * 1000)
        {
            DesiredSpeed = 0;
            TargetZ = ShoulderZ;
        }

        float acceleration = Speed < DesiredSpeed ? 4 : Speed > DesiredSpeed ? -BrakeMs2 : 0;
        Speed = acceleration > 0 ? MathF.Min(DesiredSpeed, Speed + acceleration * dt) : MathF.Max(DesiredSpeed, Speed + acceleration * dt);

        var position = Car.Status.Position;
        position.Z += Math.Clamp(TargetZ - position.Z, -2.0f * dt, 2.0f * dt);
        position.X += Speed * dt;
        Car.Status.Position = position;
        Car.Status.Velocity = new Vector3(Speed, 0, 0);
        Car.Status.StatusFlag = Hazards ? CarStatusFlags.HazardsOn : 0;
    }
}
