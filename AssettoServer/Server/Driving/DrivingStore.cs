using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>Content of driving.json: drivers by Steam ID, best laps by "track|layout|car" and Steam ID</summary>
public sealed class DrivingData
{
    public int Version { get; set; } = 1;
    public Dictionary<string, DriverRecord> Drivers { get; set; } = new();
    public Dictionary<string, Dictionary<string, LapRecord>> Laps { get; set; } = new();
    /// <summary>Not reported to the ranking server yet: driver keys, and "lap key\tdriver key"</summary>
    public List<string> PendingDrivers { get; set; } = new();
    public List<string> PendingLaps { get; set; } = new();
    /// <summary>Official servers: money entries the ranking server has not acknowledged yet (MoneyLedger)</summary>
    public List<MoneyEntry> PendingMoney { get; set; } = new();
    /// <summary>The ranking server ServerId everything was queued for once; another one queues everything again</summary>
    public string RankingServerId { get; set; } = "";
}

/// <summary>Reads and writes driving.json. Writing goes through a temporary file, so a crash never leaves half a file</summary>
public static class DrivingStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static DrivingData Load(string path)
    {
        if (!File.Exists(path)) return new DrivingData();

        try
        {
            var data = JsonSerializer.Deserialize<DrivingData>(File.ReadAllText(path), Options) ?? new DrivingData();
            data.Drivers ??= new();
            data.Laps ??= new();
            data.PendingDrivers ??= new();
            data.PendingLaps ??= new();
            data.PendingMoney ??= new();
            data.PendingMoney.RemoveAll(m => m == null || string.IsNullOrEmpty(m.Tx) || string.IsNullOrEmpty(m.Driver));
            data.RankingServerId ??= "";
            return data;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Keep the broken file for a look, start empty
            string bad = $"{path}.bad-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            Log.Error(ex, "Could not read {Path}, moved it to {Bad}", path, bad);
            File.Move(path, bad, true);
            return new DrivingData();
        }
    }

    public static void Save(string path, DrivingData data)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, Options));
        File.Move(tmp, path, true);
    }

    public static string LapKey(string track, string layout, string car) => $"{track}|{layout}|{car}";

    /// <summary>
    /// Official servers: the data is queued for this ranking ServerId from now on. False when it was already; true on a
    /// change, when the caller queues every driver and lap once, and the money entries not acknowledged yet are dropped
    /// (<paramref name="dropped"/>): the ranking server applies an entry once per ServerId and tx, so under another
    /// ServerId it would pay them again
    /// </summary>
    public static bool ForRankingServer(DrivingData data, string serverId, out List<MoneyEntry> dropped)
    {
        dropped = [];
        if (data.RankingServerId == serverId) return false;

        dropped.AddRange(data.PendingMoney);
        data.PendingMoney.Clear();
        data.RankingServerId = serverId;
        return true;
    }
}
