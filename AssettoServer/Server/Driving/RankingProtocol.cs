using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssettoServer.Server.Driving;

public sealed class RankingDriver
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Points { get; set; }
    public double Km { get; set; }
    public string License { get; set; } = "";
    public int Tickets { get; set; }
    public int Escapes { get; set; }
    public long LastSeenAt { get; set; }
}

public sealed class RankingLap
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Track { get; set; } = "";
    public string Layout { get; set; } = "";
    public string Car { get; set; } = "";
    public uint Ms { get; set; }
    public long At { get; set; }
}

/// <summary>Body of POST /v1/report to the ACGarage ranking server</summary>
public sealed class RankingReport
{
    public List<RankingDriver> Drivers { get; set; } = new();
    public List<RankingLap> Laps { get; set; } = new();
}

/// <summary>
/// ACGarage ranking server protocol (v1). POST {Url}/v1/report with the JSON body and the headers X-ACG-Server
/// (ServerId), X-ACG-Time (Unix ms) and X-ACG-Signature: hex HMAC-SHA256(Key, "{ServerId}\n{time}\n{body}").
/// Steam IDs never leave the server: drivers are identified by hex HMAC-SHA256(Salt, Steam ID), 32 characters.
/// </summary>
public static class RankingProtocol
{
    public const string ServerHeader = "X-ACG-Server";
    public const string TimeHeader = "X-ACG-Time";
    public const string SignatureHeader = "X-ACG-Signature";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string DriverId(string salt, ulong guid) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(salt), Encoding.UTF8.GetBytes(guid.ToString()))).ToLowerInvariant()[..32];

    public static string Sign(string key, string serverId, long time, string body) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{serverId}\n{time}\n{body}"))).ToLowerInvariant();

    public static string Serialize(RankingReport report) => JsonSerializer.Serialize(report, Options);
}
