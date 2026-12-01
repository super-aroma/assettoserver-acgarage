using System;
using System.Collections.Generic;
using System.Net.Http;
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

/// <summary>A change of a driver's money for the central wallet (ACGarage Online): applied once per server and tx</summary>
public sealed class RankingMoney
{
    public string Id { get; set; } = "";
    public long Delta { get; set; }
    /// <summary><see cref="MoneyReasons"/></summary>
    public string Reason { get; set; } = "";
    public string Tx { get; set; } = "";
}

/// <summary>Body of POST /v1/report to the ACGarage ranking server</summary>
public sealed class RankingReport
{
    public List<RankingDriver> Drivers { get; set; } = new();
    public List<RankingLap> Laps { get; set; } = new();
    /// <summary>Official servers: the money entries of the central wallet, left out when there are none</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RankingMoney>? Money { get; set; }
}

/// <summary>Body of POST /v1/lobby/heartbeat: this server in the server browser of the AC Garage app</summary>
public sealed class LobbyHeartbeat
{
    /// <summary>TCP port the AC client joins</summary>
    public int Port { get; set; }
    public int HttpPort { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Track folder (without the CSP options), and its layout</summary>
    public string Track { get; set; } = "";
    public string Layout { get; set; } = "";
    /// <summary>driving, timeattack or other (Driving.Online.Kind)</summary>
    public string Kind { get; set; } = "";
    public int Clients { get; set; }
    public int MaxClients { get; set; }
    public List<string> Features { get; set; } = new();
    public string Version { get; set; } = "";
}

/// <summary>A driver's car classes and money in the central wallet (GET /v1/entitlements)</summary>
public sealed class Entitlement
{
    public List<string> Tiers { get; set; } = new();
    public long Money { get; set; }
}

/// <summary>
/// ACGarage ranking server protocol (v1). POST {Url}/v1/report with the JSON body and the headers X-ACG-Server
/// (ServerId), X-ACG-Time (Unix ms) and X-ACG-Signature: hex HMAC-SHA256(Key, "{ServerId}\n{time}\n{body}").
/// A signed GET (GET {Url}/v1/entitlements?ids=, GET {Url}/v1/server) signs "GET {path and query}" in the place of the body.
/// POST {Url}/v1/lobby/heartbeat is signed the same way by official servers, sent unsigned by the others.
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
    public static string Serialize(LobbyHeartbeat heartbeat) => JsonSerializer.Serialize(heartbeat, Options);

    /// <summary>Signs a request of an official server: <paramref name="signed"/> is the body, or <see cref="SignedGet"/> for a GET</summary>
    public static void SignRequest(HttpRequestMessage request, string serverId, string key, string signed)
    {
        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        request.Headers.Add(ServerHeader, serverId);
        request.Headers.Add(TimeHeader, time.ToString());
        request.Headers.Add(SignatureHeader, Sign(key, serverId, time, signed));
    }

    /// <summary>What a signed GET signs in the place of the body: "GET " and the URL after the origin, as sent</summary>
    public static string SignedGet(Uri uri) => $"GET {uri.PathAndQuery}";

    public static Uri EntitlementsUri(string url, IEnumerable<string> ids) => new(url.TrimEnd('/') + "/v1/entitlements?ids=" + string.Join(',', ids));

    /// <summary>GET /v1/server, signed: whether the ranking server knows this server (OfficialCheck)</summary>
    public static Uri ServerUri(string url) => new(url.TrimEnd('/') + "/v1/server");

    /// <summary>The 200 answer of GET /v1/server, {"id", "name"}: the id the ranking server knows the signing server by, null when it is none</summary>
    public static string? ServerIdOf(string json) =>
        ReadObject(json, o => o.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null);

    /// <summary>The 200 answer of POST /v1/lobby/heartbeat, {"ok", "ip", "httpPort", "official"}: true when the ranking server took the signature</summary>
    public static bool HeartbeatOfficial(string json) =>
        ReadObject(json, o => o.TryGetProperty("official", out var official) && official.ValueKind == JsonValueKind.True);

    /// <summary>The "error" of a refusal of the ranking server ({"error": "unknown-server"}), "" if none</summary>
    public static string ErrorOf(string json) =>
        ReadObject(json, o => o.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null) ?? "";

    /// <summary>What <paramref name="read"/> takes of a JSON object, default when <paramref name="json"/> is none</summary>
    private static T? ReadObject<T>(string json, Func<JsonElement, T?> read)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? read(doc.RootElement) : default;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>
    /// The 200 answer of POST /v1/report, {"ok", "drivers", "laps", "skipped", "money"}, has "money" (a count) only when
    /// the ranking server took the money entries: one that doesn't know them yet leaves it out
    /// </summary>
    public static bool ReportTookMoney(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("money", out var money) && money.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The answer of GET /v1/entitlements: {"<driver id>": {"tiers": [...], "money": n}}, null when it is none</summary>
    public static Dictionary<string, Entitlement>? ParseEntitlements(string json)
    {
        try
        {
            var answer = JsonSerializer.Deserialize<Dictionary<string, Entitlement?>>(json, Options);
            if (answer == null) return null;
            var result = new Dictionary<string, Entitlement>();
            foreach (var (id, e) in answer)
            {
                if (e == null) continue;
                e.Tiers ??= new();
                e.Tiers.RemoveAll(string.IsNullOrWhiteSpace);
                result[id] = e;
            }
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
