using System.Globalization;

namespace AiTraceReport;

/// <summary>Plain text report of a <see cref="TraceAnalyzer"/>, see README (Yielding to players)</summary>
public static class Report
{
    public static void Write(TraceAnalyzer trace, TextWriter w, string fileName, int listCount)
    {
        w.WriteLine($"AI trace report: {fileName}");
        string track = trace.Layout.Length > 0 ? $"{trace.Track} ({trace.Layout})" : trace.Track;
        string duration = trace.EndTime >= 0 ? trace.FormatTime(trace.EndTime) : "00:00";
        w.WriteLine($"Track {(track.Length > 0 ? track : "?")}, {duration} recorded, {trace.SpawnedCars} AI cars spawned, {trace.Players} players seen");
        string boost = trace.BoostKph is { } kph
            ? $"+{F0(kph)} km/h at most ({F1(trace.BoostKphPerSecond)} km/h per s, up to {F0(trace.MaxSpeedKph)} km/h)"
            : $"{F0(trace.SpeedBoostPercent * 100)}%";
        w.WriteLine($"Yielding to players: {(trace.YieldEnabled ? "on" : "off")}, speed boost {boost}, slow lane on the {(trace.SlowLaneDirection < 0 ? "left" : "right")}");

        if (!trace.HeaderSeen) w.WriteLine("! No header line: is this an AI trace written with --ai-trace?");
        if (!trace.YieldFeaturePresent) w.WriteLine("! This trace comes from a server without yielding to players");
        else if (!trace.YieldEnabled) w.WriteLine("! AiParams.YieldToPlayers.Enabled is false");
        if (!trace.LaneChangesEnabled) w.WriteLine("! AiParams.LaneChanges.Enabled is false: no lane changes, no yielding");
        if (!trace.AccModel) w.WriteLine("! FollowingModel is not Acc: no lane changes, no yielding");
        if (trace.Players == 0) w.WriteLine("! No player was on the road during the trace: nothing to check");
        if (trace.BadLines > 0) w.WriteLine($"  {trace.BadLines} lines could not be read (the last line is often cut off while the server runs)");

        w.WriteLine();
        WriteEpisodes(trace, w, listCount);
        w.WriteLine();
        WriteBackToPassingLane(trace, w, listCount);
        w.WriteLine();
        WriteCutIns(trace, w, listCount);
        w.WriteLine();
        WriteBoost(trace, w, listCount);
        w.WriteLine();
        WriteDriverTypes(trace, w);
        w.WriteLine();
        w.WriteLine("pt = AI spline point: an admin can go there with /tppt <pt> [km/h]. slot = car slot (session id) of the entry list");
    }

    private static void WriteEpisodes(TraceAnalyzer trace, TextWriter w, int listCount)
    {
        var episodes = trace.Episodes;
        w.WriteLine($"1. Yielding (yield_start .. yield_end): {episodes.Count} times");
        if (episodes.Count == 0)
        {
            w.WriteLine("   A player has to follow an AI car in a passing lane closely (TimeGapSeconds) for MinSecondsBehind");
            return;
        }

        int Count(TraceAnalyzer.EpisodeOutcome outcome) => episodes.Count(e => e.Outcome == outcome);
        int moved = Count(TraceAnalyzer.EpisodeOutcome.MovedOver);
        w.WriteLine($"   moved over to the slow lane        {moved,5}  {Percent(moved, episodes.Count)}");
        w.WriteLine($"   lane change aborted or unfinished  {Count(TraceAnalyzer.EpisodeOutcome.MoveNotFinished),5}");
        w.WriteLine($"   indicated, the gap was gone        {Count(TraceAnalyzer.EpisodeOutcome.SignalOnly),5}");
        w.WriteLine($"   no lane change                     {Count(TraceAnalyzer.EpisodeOutcome.NoLaneChange),5}");

        var toMove = episodes.Where(e => e.SecondsToMove.HasValue).Select(e => e.SecondsToMove!.Value).ToList();
        if (toMove.Count > 0)
            w.WriteLine($"   time from yield_start to the lane change: {Distribution(toMove)}");

        var lengths = episodes.Select(e => Length(trace, e)).ToList();
        w.WriteLine($"   yielding lasted: {Distribution(lengths)}");

        var endings = episodes.GroupBy(e => e.EndReason).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}");
        w.WriteLine($"   ended by: {string.Join(", ", endings)}");

        var cancels = episodes.SelectMany(e => e.Cancels).GroupBy(c => c).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}").ToList();
        if (cancels.Count > 0)
            w.WriteLine($"   lane changes cancelled after indicating: {string.Join(", ", cancels)}");

        int away = episodes.Sum(e => e.MovesAway);
        w.WriteLine($"   lane changes away from the slow lane while yielding: {away}{(away > 0 ? "  (should be rare)" : "")}");

        if (trace.AccModel && trace.BoostEnabled)
        {
            // Snapshots come at 5 Hz: a short episode can fall between two of them
            var longer = episodes.Where(e => Length(trace, e) >= 1).ToList();
            if (longer.Count > 0)
            {
                int boosted = longer.Count(e => e.BoostSeen);
                w.WriteLine($"   speed boost seen in {boosted} of {longer.Count} episodes of 1 s or longer{(boosted < longer.Count ? "  (expected in all)" : "")}");
            }
        }

        var notMoved = episodes.Where(e => e.Outcome != TraceAnalyzer.EpisodeOutcome.MovedOver)
            .OrderByDescending(e => Length(trace, e)).Take(listCount).ToList();
        if (notMoved.Count > 0)
        {
            w.WriteLine("   longest without moving over:");
            foreach (var e in notMoved)
                w.WriteLine($"     {EpisodeLine(trace, e)}");
        }

        var longest = episodes.Where(e => e.Outcome == TraceAnalyzer.EpisodeOutcome.MovedOver)
            .OrderByDescending(e => e.SecondsToMove).Take(listCount).ToList();
        if (longest.Count > 0)
        {
            w.WriteLine("   slowest to move over:");
            foreach (var e in longest)
                w.WriteLine($"     {EpisodeLine(trace, e)}");
        }
    }

    private static string EpisodeLine(TraceAnalyzer trace, TraceAnalyzer.Episode e)
    {
        string result = e.Outcome switch
        {
            TraceAnalyzer.EpisodeOutcome.MovedOver => $"moved over after {F1(e.SecondsToMove ?? 0)} s",
            TraceAnalyzer.EpisodeOutcome.MoveNotFinished => "lane change aborted",
            TraceAnalyzer.EpisodeOutcome.SignalOnly => e.Cancels.Count > 0 ? $"indicated, cancelled: {string.Join(",", e.Cancels.Distinct())}" : "indicated",
            _ => "no lane change"
        };
        string behind = e.Player < 0 && e.Ai >= 0 ? $"AI car {e.Ai}" : $"player {e.Player}";
        return $"{trace.FormatTime(e.Start)}  car {e.CarId} slot {e.Slot}{TypeLabel(e.DriverType)}  {F1(Length(trace, e))} s{(e.End == null ? " (open)" : "")}  pt {e.Point}"
               + $"  {behind} {F1(e.Gap)} m behind at {Kmh(e.PlayerSpeed)} km/h, AI {Kmh(e.Speed)} km/h  {result}";
    }

    private static void WriteBackToPassingLane(TraceAnalyzer trace, TextWriter w, int listCount)
    {
        int movedOver = trace.Episodes.Sum(e => e.MovesFinished);
        var back = trace.BackToPassingLanes;
        w.WriteLine($"2. Back towards the passing lane within {F0(trace.BackWindowSeconds)} s after moving over: {back.Count} of {movedOver} lane changes {Percent(back.Count, movedOver)}");
        foreach (var b in back.OrderBy(b => b.SecondsAfterMoveOver).Take(listCount))
            w.WriteLine($"     {trace.FormatTime(b.Time)}  car {b.CarId} slot {b.Slot}{TypeLabel(b.DriverType)}  {F1(b.SecondsAfterMoveOver)} s after moving over  pt {b.Point}{(b.Yielding ? "  (still yielding)" : "")}");
    }

    private static void WriteCutIns(TraceAnalyzer trace, TextWriter w, int listCount)
    {
        var all = trace.LaneChanges;
        w.WriteLine($"3. Lane changes: {all.Count} (while yielding {all.Count(l => l.Yielding)}, going around obstacles {all.Count(l => l.GoAround)})");

        var behindPlayer = all.Where(l => l.FollowerPlayer >= 0).ToList();
        w.WriteLine($"   with a player as the new car behind: {behindPlayer.Count}, while yielding {behindPlayer.Count(l => l.Yielding)}");
        if (behindPlayer.Count > 0)
        {
            var gaps = behindPlayer.Where(l => float.IsFinite(l.FollowerGap)).Select(l => (double)l.FollowerGap).ToList();
            if (gaps.Count > 0) w.WriteLine($"   gap to that player: {Distribution(gaps, "m", true)}");
        }

        var hard = behindPlayer.Where(l => float.IsFinite(l.FollowerAcceleration) && l.FollowerAcceleration < -TraceAnalyzer.HardCutInMs2)
            .OrderBy(l => l.FollowerAcceleration).ToList();
        w.WriteLine($"   the player would have to brake harder than {F1(TraceAnalyzer.HardCutInMs2)} m/s^2: {hard.Count}, while yielding {hard.Count(l => l.Yielding)}");
        foreach (var l in hard.Take(listCount))
            w.WriteLine($"     {trace.FormatTime(l.Time)}  car {l.CarId} slot {l.Slot}  player {l.FollowerPlayer} {F1(l.FollowerGap)} m behind, braking {F1(-l.FollowerAcceleration)} m/s^2  pt {l.Point}{(l.Yielding ? "  (yielding)" : "")}");
    }

    private static void WriteBoost(TraceAnalyzer trace, TextWriter w, int listCount)
    {
        if (!trace.AccModel)
        {
            w.WriteLine("4. Speed boost after yielding: not checked (FollowingModel is not Acc)");
            return;
        }

        var boosts = trace.BoostsOutsideYielding;
        if (boosts.Count == 0)
        {
            w.WriteLine("4. Speed boost after yielding: OK, no AI car was above its normal speed outside yielding");
            return;
        }

        w.WriteLine($"4. Speed boost after yielding: {boosts.Count} AI cars were above their normal speed outside yielding ({trace.BoostOutsideYieldingSnapshots} snapshots). This should not happen");
        foreach (var b in boosts.Take(listCount))
            w.WriteLine($"     {trace.FormatTime(b.Time)}  car {b.CarId} slot {b.Slot}  {Kmh(b.MaxSpeed)} km/h instead of {Kmh(b.NormalSpeed)} km/h  pt {b.Point}");
    }

    private static readonly string[] TypeOrder = ["reserved", "normal", "fast", "sunday", "jerk"];

    private static void WriteDriverTypes(TraceAnalyzer trace, TextWriter w)
    {
        if (trace.SpawnsByType.Count == 0)
        {
            w.WriteLine(trace.DriverTypesPresent && !trace.DriverTypesEnabled
                ? "5. Driver types: off (AiParams.DriverTypes.Enabled is false)"
                : "5. Driver types: none in this trace (server without driver types, or no AI car spawned)");
            return;
        }

        w.WriteLine($"5. Driver types{(trace.DriverTypesPresent && !trace.DriverTypesEnabled ? ": off, every car is normal" : "")}");
        w.WriteLine($"   {"type",-9} {"cars",-11} {"pressed",7}  {"moved over",-11}  {"to passing lane",-15}  to slow lane");
        var types = TypeOrder.Where(trace.SpawnsByType.ContainsKey).Concat(trace.SpawnsByType.Keys.Except(TypeOrder).Order());
        int spawned = trace.SpawnsByType.Values.Sum();
        foreach (var type in types)
        {
            var episodes = trace.Episodes.Where(e => e.DriverType == type).ToList();
            int moved = episodes.Count(e => e.Outcome == TraceAnalyzer.EpisodeOutcome.MovedOver);
            var changes = trace.LaneChanges.Where(l => l.DriverType == type && !l.GoAround).ToList();
            var toPassing = changes.Where(l => l.Direction == -trace.SlowLaneDirection).ToList();
            var toSlow = changes.Where(l => l.Direction == trace.SlowLaneDirection).ToList();
            int cars = trace.SpawnsByType[type];
            string passing = $"{toPassing.Count} ({toPassing.Count(l => l.HeldSeconds > 0)})", slow = $"{toSlow.Count} ({toSlow.Count(l => l.HeldSeconds > 0)})";
            w.WriteLine($"   {type,-9} {cars,4} {Percent(cars, spawned),-6} {episodes.Count,7}  {moved,4} {Percent(moved, episodes.Count),-6}  {passing,-15}  {slow}");
        }
        w.WriteLine("   pressed = a car behind pressed it to move over; (n) = lane changes started while held up by a slower car");

        int aiPressed = trace.Episodes.Count(e => e.Player < 0 && e.Ai >= 0);
        if (aiPressed > 0) w.WriteLine($"   pressed by an AI car (fast or jerk) instead of a player: {aiPressed}");

        var sunday = trace.Episodes.Where(e => e.DriverType == "sunday").ToList();
        if (sunday.Count > 0)
            w.WriteLine($"   sunday: horn or flash from behind in {sunday.Count(e => e.Signalled)} of {sunday.Count} pressed, moved over after one {sunday.Count(e => e.Signalled && e.Outcome == TraceAnalyzer.EpisodeOutcome.MovedOver)}");

        if (trace.SpawnsByType.ContainsKey("jerk"))
        {
            var jerk = trace.LaneChanges.Where(l => l.DriverType == "jerk").ToList();
            w.WriteLine($"   jerk: flashed or honked {trace.JerkSignals} times, passed on the slow lane side {jerk.Count(l => l.Direction == trace.SlowLaneDirection && l.HeldSeconds > 0)}, cut in {jerk.Count(l => l.CutIn)}");
            if (trace.HarassPlans.Count > 0 || trace.Harassments.Count > 0)
                w.WriteLine($"         harassment planned: {Counts(trace.HarassPlans)}; done: {Counts(trace.Harassments)}");
            if (trace.JerkPasses.Count > 0 || trace.JerkShows.Count > 0)
            {
                w.WriteLine($"         passes {trace.JerkPasses.Values.Sum()}, show picked: {Counts(trace.JerkPasses)}; ended: {Counts(trace.JerkPassEnds)}");
                w.WriteLine($"         shows done: {Counts(trace.JerkShows)}  (done = cut back in front of the car, back = behind it again)");
            }
        }
    }

    private static string Counts(Dictionary<string, int> counts) =>
        counts.Count == 0 ? "none" : string.Join(", ", counts.OrderByDescending(c => c.Value).Select(c => $"{c.Key} {c.Value}"));

    private static string TypeLabel(string driverType) => driverType.Length > 0 ? $" ({driverType})" : "";

    private static double Length(TraceAnalyzer trace, TraceAnalyzer.Episode e) => e.Seconds ?? Math.Max(0, (trace.EndTime - e.Start) / 1000.0);

    private static string Distribution(List<double> values, string unit = "s", bool showMin = false)
    {
        values.Sort();
        string min = showMin ? $"min {F1(values[0])} {unit}, " : "";
        return $"{min}median {F1(Quantile(values, 0.5))} {unit}, 90% {F1(Quantile(values, 0.9))} {unit}, max {F1(values[^1])} {unit}";
    }

    /// <summary>Nearest rank quantile of sorted values</summary>
    private static double Quantile(List<double> sorted, double q)
    {
        int index = (int)Math.Ceiling(q * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static string Percent(int count, int total) => total > 0 ? $"({F0(100.0 * count / total)}%)" : "";
    private static string Kmh(float metersPerSecond) => float.IsFinite(metersPerSecond) ? F0(metersPerSecond * 3.6) : "?";
    private static string F0(double value) => value.ToString("0", CultureInfo.InvariantCulture);
    private static string F1(double value) => double.IsFinite(value) ? value.ToString("0.0", CultureInfo.InvariantCulture) : "?";
}
