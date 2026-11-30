using System.Globalization;
using System.Text.Json;

namespace AiTraceReport;

/// <summary>
/// Reads an AI trace (server option --ai-trace, one JSON object per line) and collects what is needed to check
/// yielding to players (AiParams.YieldToPlayers): yield episodes and the lane changes they lead to, lane changes back
/// towards the passing lane soon after moving over, lane changes in front of players, and AI cars driving above their
/// normal speed while not yielding (the speed boost must end with the yielding).
/// </summary>
public sealed class TraceAnalyzer
{
    /// <summary>A lane change that would make the player behind brake harder than this (m/s^2) is listed. Default of LaneChanges.PlayerSafeDecelerationMs2</summary>
    public const float HardCutInMs2 = 1.5f;

    // Snapshot AI columns, see the "ai" field of the trace header
    private const int ColId = 0, ColSlot = 1, ColPoint = 3, ColMaxSpeed = 12, MinColumns = 13;

    public sealed class Episode
    {
        public int CarId { get; init; }
        public int Slot { get; init; }
        public long Start { get; init; }
        public int Point { get; init; }
        public int Player { get; init; }
        public float Gap { get; init; }
        public float Speed { get; init; }
        public float PlayerSpeed { get; init; }

        /// <summary>Null while the episode is open (still open at the end of the trace)</summary>
        public long? End { get; set; }
        /// <summary>yield_end, despawn, respawn, restart, or open at the end of the trace</summary>
        public string EndReason { get; set; } = "open";

        /// <summary>Indicator towards the slow lane</summary>
        public int Signals { get; set; }
        public List<string> Cancels { get; } = new();
        /// <summary>Lane changes started towards the slow lane</summary>
        public int Moves { get; set; }
        public long? FirstMoveStart { get; set; }
        public int MovesFinished { get; set; }
        public int MovesAborted { get; set; }
        /// <summary>Lane changes started away from the slow lane while yielding</summary>
        public int MovesAway { get; set; }
        public bool BoostSeen { get; set; }

        public double? Seconds => End is { } end ? (end - Start) / 1000.0 : null;
        public double? SecondsToMove => FirstMoveStart is { } move ? (move - Start) / 1000.0 : null;

        public EpisodeOutcome Outcome =>
            MovesFinished > 0 ? EpisodeOutcome.MovedOver
            : Moves > 0 ? EpisodeOutcome.MoveNotFinished
            : Signals > 0 ? EpisodeOutcome.SignalOnly
            : EpisodeOutcome.NoLaneChange;
    }

    public enum EpisodeOutcome
    {
        MovedOver,
        /// <summary>Lane change aborted, or still moving when the episode data ends</summary>
        MoveNotFinished,
        /// <summary>Indicated towards the slow lane, but the gap was gone when it was time to move</summary>
        SignalOnly,
        NoLaneChange
    }

    public sealed record LaneChange(int CarId, int Slot, long Time, int Point, int Direction, bool Yielding, bool GoAround,
        int FollowerPlayer, float FollowerGap, float FollowerAcceleration);

    public sealed record BackToPassingLane(int CarId, int Slot, long Time, int Point, double SecondsAfterMoveOver, bool Yielding);

    public sealed record BoostOutsideYielding(int CarId, int Slot, long Time, int Point, float MaxSpeed, float NormalSpeed);

    private sealed class CarState
    {
        public int Slot = -1;
        public float? NormalSpeed;
        public Episode? Open;
        /// <summary>Episode of the lane change towards the slow lane in progress</summary>
        public Episode? Moving;
        /// <summary>End of the last finished lane change towards the slow lane while yielding, -1 if none since</summary>
        public long LastMoveOverEnd = -1;
        public bool BoostReported;
    }

    private readonly double _backWindowSeconds;
    private readonly Dictionary<int, CarState> _cars = new();
    private readonly HashSet<int> _spawnedCars = new();
    private readonly HashSet<int> _players = new();

    public TraceAnalyzer(double backWindowSeconds = 20)
    {
        _backWindowSeconds = backWindowSeconds;
    }

    public double BackWindowSeconds => _backWindowSeconds;

    public bool HeaderSeen { get; private set; }
    public string Track { get; private set; } = "";
    public string Layout { get; private set; } = "";
    /// <summary>-1 = left (LeftId), 1 = right, as AiState.SlowLaneDirection: from RightLaneOffsetKph</summary>
    public int SlowLaneDirection { get; private set; } = -1;
    public bool AccModel { get; private set; } = true;
    public bool LaneChangesEnabled { get; private set; } = true;
    /// <summary>False when the trace comes from a server without yielding to players</summary>
    public bool YieldFeaturePresent { get; private set; } = true;
    public bool YieldEnabled { get; private set; } = true;
    public float SpeedBoostPercent { get; private set; } = 0.08f;

    public long StartTime { get; private set; } = -1;
    public long EndTime { get; private set; } = -1;
    public int Lines { get; private set; }
    public int BadLines { get; private set; }
    public int Snapshots { get; private set; }
    public int BoostOutsideYieldingSnapshots { get; private set; }

    public List<Episode> Episodes { get; } = new();
    public List<LaneChange> LaneChanges { get; } = new();
    public List<BackToPassingLane> BackToPassingLanes { get; } = new();
    public List<BoostOutsideYielding> BoostsOutsideYielding { get; } = new();
    public int SpawnedCars => _spawnedCars.Count;
    public int Players => _players.Count;

    public void ProcessLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        Lines++;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            // The last line can be cut off while the server is still writing
            BadLines++;
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                BadLines++;
                return;
            }

            string? type = root.TryGetProperty("e", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (type == "header")
            {
                ReadHeader(root);
                return;
            }

            if (!root.TryGetProperty("t", out var timeElement) || !timeElement.TryGetInt64(out long time))
            {
                BadLines++;
                return;
            }

            if (StartTime < 0) StartTime = time;
            EndTime = Math.Max(EndTime, time);

            if (type == null)
                ReadSnapshot(root, time);
            else
                ReadEvent(type, root, time);
        }
    }

    /// <summary>Call after the last line: episodes still open stay open</summary>
    public void Finish()
    {
        foreach (var car in _cars.Values)
        {
            car.Open = null;
            car.Moving = null;
        }
    }

    private void ReadHeader(JsonElement root)
    {
        HeaderSeen = true;
        Track = GetString(root, "track");
        Layout = GetString(root, "layout");
        if (root.TryGetProperty("serverTimeMs", out var serverTime) && serverTime.TryGetInt64(out long start))
            StartTime = start;

        if (!root.TryGetProperty("aiParams", out var aiParams) || aiParams.ValueKind != JsonValueKind.Object) return;

        if (TryGetFloat(aiParams, "RightLaneOffsetKph", out float rightLaneOffset))
            SlowLaneDirection = rightLaneOffset >= 0 ? -1 : 1;

        if (aiParams.TryGetProperty("FollowingModel", out var model))
        {
            AccModel = model.ValueKind switch
            {
                JsonValueKind.Number => model.TryGetInt32(out int value) && value == 1,
                JsonValueKind.String => string.Equals(model.GetString(), "Acc", StringComparison.OrdinalIgnoreCase),
                _ => AccModel
            };
        }

        if (aiParams.TryGetProperty("LaneChanges", out var laneChanges) && laneChanges.ValueKind == JsonValueKind.Object
            && TryGetBool(laneChanges, "Enabled", out bool laneChangesEnabled))
            LaneChangesEnabled = laneChangesEnabled;

        if (aiParams.TryGetProperty("YieldToPlayers", out var yield) && yield.ValueKind == JsonValueKind.Object)
        {
            YieldFeaturePresent = true;
            if (TryGetBool(yield, "Enabled", out bool yieldEnabled)) YieldEnabled = yieldEnabled;
            if (TryGetFloat(yield, "SpeedBoostPercent", out float boost)) SpeedBoostPercent = boost;
        }
        else
        {
            YieldFeaturePresent = false;
            YieldEnabled = false;
        }
    }

    private void ReadEvent(string type, JsonElement root, long time)
    {
        int id = GetInt(root, "id", -1);
        if (id < 0) return;

        if (!_cars.TryGetValue(id, out var car))
        {
            car = new CarState();
            _cars.Add(id, car);
        }
        car.Slot = GetInt(root, "s", car.Slot);

        switch (type)
        {
            case "spawn":
                CloseEpisode(car, time, "respawn");
                _spawnedCars.Add(id);
                car.NormalSpeed = TryGetFloat(root, "v0", out float normalSpeed) ? normalSpeed : null;
                car.Moving = null;
                car.LastMoveOverEnd = -1;
                car.BoostReported = false;
                break;
            case "despawn":
                CloseEpisode(car, time, "despawn");
                car.NormalSpeed = null;
                car.Moving = null;
                car.LastMoveOverEnd = -1;
                break;
            case "yield_start":
                CloseEpisode(car, time, "restart");
                var episode = new Episode
                {
                    CarId = id,
                    Slot = car.Slot,
                    Start = time,
                    Point = GetInt(root, "pt", -1),
                    Player = GetInt(root, "pl", -1),
                    Gap = GetFloat(root, "gap"),
                    Speed = GetFloat(root, "v"),
                    PlayerSpeed = GetFloat(root, "pv")
                };
                Episodes.Add(episode);
                car.Open = episode;
                break;
            case "yield_end":
                CloseEpisode(car, time, "yield_end");
                break;
            case "lc_signal":
                if (car.Open != null && GetInt(root, "dir", 0) == SlowLaneDirection) car.Open.Signals++;
                break;
            case "lc_cancel":
                if (car.Open != null && GetInt(root, "dir", 0) == SlowLaneDirection) car.Open.Cancels.Add(GetString(root, "why"));
                break;
            case "lc_start":
                OnLaneChangeStart(car, id, root, time);
                break;
            case "lc_end":
                OnLaneChangeEnd(car, root, time);
                break;
        }
    }

    private void OnLaneChangeStart(CarState car, int id, JsonElement root, long time)
    {
        int direction = GetInt(root, "dir", 0);
        int point = GetInt(root, "pt", -1);
        bool goAround = GetInt(root, "ga", 0) == 1;
        bool yielding = car.Open != null;

        LaneChanges.Add(new LaneChange(id, car.Slot, time, point, direction, yielding, goAround,
            GetInt(root, "fpl", -1), GetFloat(root, "fgap"), GetFloat(root, "fa")));

        // The first lane change after moving over: back towards the passing lane soon after?
        if (car.LastMoveOverEnd >= 0 && !goAround && direction == -SlowLaneDirection
            && time - car.LastMoveOverEnd <= _backWindowSeconds * 1000)
        {
            BackToPassingLanes.Add(new BackToPassingLane(id, car.Slot, time, point, (time - car.LastMoveOverEnd) / 1000.0, yielding));
        }
        car.LastMoveOverEnd = -1;

        car.Moving = null;
        if (car.Open is not { } episode || goAround) return;

        if (direction == SlowLaneDirection)
        {
            episode.Moves++;
            episode.FirstMoveStart ??= time;
            car.Moving = episode;
        }
        else
        {
            episode.MovesAway++;
        }
    }

    private static void OnLaneChangeEnd(CarState car, JsonElement root, long time)
    {
        // The episode can already be over: the player passed while the car was moving over
        if (car.Moving is not { } episode) return;
        car.Moving = null;

        if (GetInt(root, "aborted", 0) == 1)
        {
            episode.MovesAborted++;
        }
        else
        {
            episode.MovesFinished++;
            car.LastMoveOverEnd = time;
        }
    }

    private void ReadSnapshot(JsonElement root, long time)
    {
        Snapshots++;

        if (root.TryGetProperty("pl", out var players) && players.ValueKind == JsonValueKind.Array)
        {
            foreach (var player in players.EnumerateArray())
            {
                if (player.ValueKind == JsonValueKind.Array && player.GetArrayLength() > 0 && player[0].TryGetInt32(out int slot))
                    _players.Add(slot);
            }
        }

        // MaxSpeed is the desired speed only with the Acc following model
        if (!AccModel) return;
        if (!root.TryGetProperty("ai", out var cars) || cars.ValueKind != JsonValueKind.Array) return;

        foreach (var row in cars.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < MinColumns) continue;
            if (!row[ColId].TryGetInt32(out int id) || !_cars.TryGetValue(id, out var car) || car.NormalSpeed is not { } normalSpeed) continue;
            if (row[ColMaxSpeed].ValueKind != JsonValueKind.Number) continue;

            float maxSpeed = row[ColMaxSpeed].GetSingle();
            // Both values are rounded to 0.01 in the trace
            if (maxSpeed <= normalSpeed + MathF.Max(0.05f, normalSpeed * 0.005f)) continue;

            if (car.Open != null)
            {
                car.Open.BoostSeen = true;
                continue;
            }

            BoostOutsideYieldingSnapshots++;
            if (car.BoostReported) continue;
            car.BoostReported = true;
            int slot = row[ColSlot].TryGetInt32(out int s) ? s : car.Slot;
            int point = row[ColPoint].TryGetInt32(out int p) ? p : -1;
            BoostsOutsideYielding.Add(new BoostOutsideYielding(id, slot, time, point, maxSpeed, normalSpeed));
        }
    }

    private static void CloseEpisode(CarState car, long time, string reason)
    {
        if (car.Open is not { } episode) return;
        episode.End = time;
        episode.EndReason = reason;
        car.Open = null;
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static int GetInt(JsonElement element, string name, int fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : fallback;

    private static float GetFloat(JsonElement element, string name) => TryGetFloat(element, name, out float value) ? value : float.NaN;

    private static bool TryGetFloat(JsonElement element, string name, out float value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetSingle(out value);
    }

    private static bool TryGetBool(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(name, out var property)) return false;
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = property.GetBoolean();
        return true;
    }

    /// <summary>Time since the start of the trace, for the report</summary>
    public string FormatTime(long time)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, time - Math.Max(0, StartTime)));
        return span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }
}
