using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Driving;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

/// <summary>
/// A straight road with AI cars and scripted players, driven by the real AiState code on a simulated clock: the server
/// time is a stopped Stopwatch moved forward step by step. Movement at 50 Hz, obstacle detection at 10 Hz, as on the
/// server (AiUpdater, AiBehavior). The AI trace events (AiTrace) are collected for the checks.
/// The road runs along +X; lane 0 is the leftmost lane (z = 0), lane i is at z = i * LaneWidthMeters. With
/// RightLaneOffsetKph >= 0 lane 0 is the slow lane, as on the Shutoko.
/// </summary>
internal sealed class AiSimulation : IDisposable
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
    private readonly PoliceService _police;
    private readonly ClosureService _closures;
    private readonly Channel<string> _traceLines;
    private readonly List<EntryCar> _cars = new();
    private readonly int _pointsPerLane;
    private int _moves;

    public ACServerConfiguration Configuration { get; }
    public AiParams AiParams => Configuration.Extra.AiParams;
    public AiSpline Spline { get; }
    public int Lanes { get; }
    public List<AiState> Ai { get; } = new();
    public List<SimPlayer> Players { get; } = new();
    /// <summary>Trace events (not snapshots), in order</summary>
    public List<JsonElement> Events { get; } = new();
    /// <summary>Car pairs that overlapped (contact), with the time</summary>
    public List<(long Time, string A, string B)> Contacts { get; } = new();
    public long Now => _session.ServerTimeMilliseconds;

    /// <summary>
    /// <paramref name="configure"/> runs before the AI is set up. The defaults are made deterministic where they are
    /// random per driver (speed variation, slow drivers, Acc and lane change ranges).
    /// </summary>
    public AiSimulation(int lanes, Action<ACExtraConfiguration>? configure = null, float lengthMeters = 8000)
    {
        Lanes = lanes;
        var extra = new ACExtraConfiguration();
        var ai = extra.AiParams;
        ai.MaxSpeedKph = 80;
        ai.RightLaneOffsetKph = 10;
        ai.Acc.DesiredSpeedVariationPercent = 0;
        ai.Acc.SlowDriverShare = 0;
        ai.Acc.MinTimeHeadwaySeconds = ai.Acc.MaxTimeHeadwaySeconds = 0.8f;
        ai.Acc.MinStandstillGapMeters = ai.Acc.MaxStandstillGapMeters = 2.0f;
        ai.Acc.MinAccelerationFactor = ai.Acc.MaxAccelerationFactor = 1.0f;
        ai.Acc.MinComfortableDecelerationMs2 = ai.Acc.MaxComfortableDecelerationMs2 = 2.0f;
        ai.LaneChanges.MinPoliteness = ai.LaneChanges.MaxPoliteness = 0.2f;
        ai.LaneChanges.AggressiveDriverShare = 0;
        ai.LaneChanges.MinDurationSeconds = ai.LaneChanges.MaxDurationSeconds = 4.0f;
        ai.LaneChanges.MinIndicatorSeconds = ai.LaneChanges.MaxIndicatorSeconds = 0.8f;
        ai.LaneChanges.MinCooldownSeconds = ai.LaneChanges.MaxCooldownSeconds = 8.0f;
        foreach (var type in new[] { AiDriverType.Reserved, AiDriverType.Normal, AiDriverType.Fast, AiDriverType.Sunday })
            extra.AiParams.DriverTypes.Get(type).AggressiveShare = 0;
        configure?.Invoke(extra);

        Configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(Configuration, extra);
        SetBackingField(Configuration, nameof(ACServerConfiguration.AiTraceDirectory), "unused");

        _session = (SessionManager)RuntimeHelpers.GetUninitializedObject(typeof(SessionManager));
        typeof(SessionManager).GetField("_timeSource", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_session, _clock);
        SetTime(1000);

        _manager = (EntryCarManager)RuntimeHelpers.GetUninitializedObject(typeof(EntryCarManager));
        SetEntryCars();

        _weather = (WeatherManager)RuntimeHelpers.GetUninitializedObject(typeof(WeatherManager));
        typeof(WeatherManager).GetProperty(nameof(WeatherManager.CurrentWeather))!.SetValue(_weather, new WeatherData(null!, null!));

        _pointsPerLane = (int)(lengthMeters / PointSpacingMeters) + 1;
        _splinePath = Path.Combine(Path.GetTempPath(), $"acg_sim_{Guid.NewGuid():N}.aic1");
        new AiSplineWriter().ToFile(BuildRoad(lanes, _pointsPerLane, ai.LaneWidthMeters), _splinePath);
        Spline = new AiSpline(_splinePath);

        _merges = new AiMerges(Configuration, Spline);
        _playerLanes = new AiPlayerLanes(Configuration, _manager, Spline);
        _trace = new AiTrace(Configuration, _session, _manager, Spline, _merges);
        _traceLines = (Channel<string>)typeof(AiTrace).GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_trace)!;
        var driving = new DrivingService(Configuration, null!, null!, [], new DrivingHud(Configuration, null!, null!, null!));
        _police = new PoliceService(Configuration, _manager, _session, [Spline], driving);
        _closures = new ClosureService(Configuration, _manager, _session, [Spline], [_merges], driving);
    }

    private static MutableAiSpline BuildRoad(int lanes, int pointsPerLane, float laneWidth)
    {
        var splines = new Dictionary<string, FastLane>();
        int id = 0;
        for (int lane = 0; lane < lanes; lane++)
        {
            var points = new SplinePoint[pointsPerLane];
            for (int i = 0; i < pointsPerLane; i++)
            {
                points[i] = new SplinePoint
                {
                    Id = id + i,
                    Position = new Vector3(i * PointSpacingMeters, 0, lane * laneWidth),
                    Radius = 100_000,
                    Length = i < pointsPerLane - 1 ? PointSpacingMeters : 1,
                    JunctionStartId = -1,
                    JunctionEndId = -1,
                    PreviousId = i > 0 ? id + i - 1 : -1,
                    NextId = i < pointsPerLane - 1 ? id + i + 1 : -1,
                    LeftId = -1,
                    RightId = -1,
                    LanesId = -1
                };
            }

            splines.Add($"fast_lane{lane}.ai", new FastLane { Name = $"lane{lane}", Points = points });
            id += pointsPerLane;
        }

        return new MutableAiSpline(splines, laneWidth);
    }

    private static void SetBackingField(object target, string property, object? value) =>
        target.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private void SetTime(long milliseconds)
    {
        // A stopped Stopwatch: ElapsedMilliseconds = _elapsed (Stopwatch ticks) converted
        typeof(Stopwatch).GetField("_elapsed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_clock, milliseconds * Stopwatch.Frequency / 1000);
    }

    private void SetEntryCars() => SetBackingField(_manager, nameof(EntryCarManager.EntryCars), _cars.ToArray());

    public int PointAt(int lane, float x) => lane * _pointsPerLane + Math.Clamp((int)MathF.Round(x / PointSpacingMeters), 0, _pointsPerLane - 2);

    /// <summary>An AI car of this type at <paramref name="x"/> in a lane, spawned at the flow speed like on the server</summary>
    public AiState AddAi(int lane, float x, AiDriverType type)
    {
        var car = new EntryCar("traffic_car", null, (byte)_cars.Count, _ => null!, _session, Configuration, _manager, Spline)
        {
            AiControlled = true,
            AiMode = AiMode.Fixed,
            DriverTypes = [type]
        };
        _cars.Add(car);
        SetEntryCars();

        var state = new AiState(car, _session, _weather, Configuration, _manager, Spline, _trace, _playerLanes, _merges, _police, _closures);
        state.Teleport(PointAt(lane, x));
        Ai.Add(state);
        DrainTrace();
        return state;
    }

    public SimPlayer AddPlayer(int lane, float x, float speedKph)
    {
        var car = new EntryCar("player_car", null, (byte)_cars.Count, _ => null!, _session, Configuration, _manager, Spline);
        var client = (ACTcpClient)RuntimeHelpers.GetUninitializedObject(typeof(ACTcpClient));
        typeof(ACTcpClient).GetProperty(nameof(ACTcpClient.HasSentFirstUpdate))!.SetValue(client, true);
        car.Client = client;
        _cars.Add(car);
        SetEntryCars();

        var player = new SimPlayer(car, Configuration.Extra.AiParams.LaneWidthMeters) { DesiredSpeed = speedKph / 3.6f, Speed = speedKph / 3.6f };
        player.Place(lane, x);
        Players.Add(player);
        return player;
    }

    /// <summary>Runs the simulation for <paramref name="seconds"/>; <paramref name="eachDetection"/> after every obstacle detection</summary>
    public void Run(float seconds, Action? eachDetection = null)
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
                eachDetection?.Invoke();
            }

            foreach (var state in Ai) state.Update();
            DrainTrace();
            CheckContacts();
        }
    }

    private void DrainTrace()
    {
        while (_traceLines.Reader.TryRead(out var line))
        {
            using var document = JsonDocument.Parse(line);
            Events.Add(document.RootElement.Clone());
        }
    }

    public IEnumerable<JsonElement> EventsOf(string type, AiState? state = null) =>
        Events.Where(e => e.GetProperty("e").GetString() == type && (state == null || (e.TryGetProperty("id", out var id) && id.GetInt32() == state.TraceId)));

    /// <summary>Lane index of an AI car or player from its lateral position</summary>
    public int LaneOf(Vector3 position) => (int)MathF.Round(position.Z / AiParams.LaneWidthMeters);

    public int LaneOf(AiState state) => LaneOf(state.Status.Position);

    // Car bodies for the contact check: 4.5 m x 1.8 m along the road
    private const float CarLength = 4.5f, CarWidth = 1.8f;

    private void CheckContacts()
    {
        var bodies = new List<(string Name, Vector3 Position)>();
        foreach (var state in Ai)
            if (state.Initialized) bodies.Add(($"ai{state.TraceId}", state.Status.Position));
        foreach (var player in Players)
            bodies.Add((player.Name, player.Car.Status.Position));

        for (int i = 0; i < bodies.Count; i++)
        for (int j = i + 1; j < bodies.Count; j++)
        {
            var d = bodies[i].Position - bodies[j].Position;
            if (MathF.Abs(d.X) < CarLength && MathF.Abs(d.Z) < CarWidth)
            {
                string a = bodies[i].Name, b = bodies[j].Name;
                if (Contacts.Count == 0 || Contacts[^1].A != a || Contacts[^1].B != b || Now - Contacts[^1].Time > 1000)
                    Contacts.Add((Now, a, b));
            }
        }
    }

    /// <summary>Nearest car ahead of <paramref name="position"/> whose body is in the same lane band (AI or player), gap bumper to bumper</summary>
    public (float Gap, float Speed)? LeaderOf(Vector3 position, float halfBand)
    {
        (float Gap, float Speed)? best = null;
        foreach (var state in Ai)
        {
            if (!state.Initialized) continue;
            var d = state.Status.Position - position;
            if (d.X <= 0 || MathF.Abs(d.Z) >= halfBand) continue;
            float gap = d.X - CarLength;
            if (best == null || gap < best.Value.Gap) best = (gap, state.CurrentSpeed);
        }

        foreach (var player in Players)
        {
            var d = player.Car.Status.Position - position;
            if (d.X <= 0 || MathF.Abs(d.Z) >= halfBand) continue;
            float gap = d.X - CarLength;
            if (best == null || gap < best.Value.Gap) best = (gap, player.Speed);
        }

        return best;
    }

    public void Dispose()
    {
        Spline.Dispose();
        try { File.Delete(_splinePath); } catch (IOException) { }
    }
}

/// <summary>
/// A player driven by the simulation: keeps its lane (or moves to <see cref="TargetLane"/> at 1 m/s sideways), drives at
/// <see cref="DesiredSpeed"/> and follows the car ahead with an IDM like a careful driver. Flashes the headlights while
/// <see cref="Flashing"/> is set.
/// </summary>
internal sealed class SimPlayer
{
    private readonly float _laneWidth;

    public EntryCar Car { get; }
    public string Name => $"player{Car.SessionId}";
    public float Speed { get; set; }
    public float DesiredSpeed { get; set; }
    public int TargetLane { get; set; }
    public bool Flashing { get; set; }
    /// <summary>The player doesn't brake for cars ahead (a car that is not looking, for contact checks)</summary>
    public bool Blind { get; set; }
    /// <summary>Like a real driver the speed wanders around DesiredSpeed: this amplitude (m/s) over WobblePeriodSeconds</summary>
    public float WobbleAmplitude { get; set; }
    public float WobblePeriodSeconds { get; set; } = 6;

    public SimPlayer(EntryCar car, float laneWidth)
    {
        Car = car;
        _laneWidth = laneWidth;
    }

    public float X => Car.Status.Position.X;
    public float Z => Car.Status.Position.Z;

    public void Place(int lane, float x)
    {
        TargetLane = lane;
        Car.Status.Position = new Vector3(x, 0, lane * _laneWidth);
        Car.Status.Velocity = new Vector3(Speed, 0, 0);
        Car.Status.StatusFlag = CarStatusFlags.LightsOn | CarStatusFlags.HighBeamsOff;
    }

    public void Drive(AiSimulation sim, float dt)
    {
        const float a = 3.0f, b = 3.0f, timeHeadway = 0.9f, standstill = 2.0f, maxBrake = 9.0f;
        float desired = DesiredSpeed + WobbleAmplitude * MathF.Sin(2 * MathF.PI * sim.Now / 1000.0f / WobblePeriodSeconds);
        float acceleration = a * (1 - MathF.Pow(Speed / MathF.Max(desired, 0.1f), 4));
        if (!Blind && sim.LeaderOf(Car.Status.Position, _laneWidth / 2 + 0.9f) is { } leader)
        {
            float gap = MathF.Max(leader.Gap, 0.1f);
            float desiredGap = standstill + MathF.Max(0, Speed * timeHeadway + Speed * (Speed - leader.Speed) / (2 * MathF.Sqrt(a * b)));
            acceleration -= a * (desiredGap / gap) * (desiredGap / gap);
        }

        acceleration = Math.Clamp(acceleration, -maxBrake, a);
        Speed = MathF.Max(0, Speed + acceleration * dt);

        var position = Car.Status.Position;
        float targetZ = TargetLane * _laneWidth;
        position.Z += Math.Clamp(targetZ - position.Z, -1.0f * dt, 1.0f * dt);
        position.X += Speed * dt;
        Car.Status.Position = position;
        Car.Status.Velocity = new Vector3(Speed, 0, 0);
        // Headlight flash: high beam on and off at 4 Hz
        bool highBeam = Flashing && sim.Now / 250 % 2 == 0;
        Car.Status.StatusFlag = highBeam ? CarStatusFlags.LightsOn : CarStatusFlags.LightsOn | CarStatusFlags.HighBeamsOff;
    }
}
