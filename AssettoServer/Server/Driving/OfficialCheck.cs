using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>official.json: when the ranking server last confirmed this server (ServerId) as an official one</summary>
public sealed class OfficialConfirmation
{
    public string ServerId { get; set; } = "";
    /// <summary>Unix ms</summary>
    public long ConfirmedAt { get; set; }
}

/// <summary>What the answer of GET /v1/server says of this server</summary>
public enum OfficialAnswer
{
    /// <summary>200 with this ServerId: the ranking server knows its ServerId and Key</summary>
    Registered,
    /// <summary>403 unknown-server, 401 stale or bad-signature: not registered, or the wrong Key or clock</summary>
    Refused,
    /// <summary>No answer (network, timeout), 404 (a ranking server without the route), 429, 5xx, a 200 that is not for this server</summary>
    Unknown
}

public enum OfficialOutcome
{
    /// <summary>Registered: on, official.json written</summary>
    Confirmed,
    /// <summary>Refused: off, official.json deleted</summary>
    NotRegistered,
    /// <summary>Unknown with a confirmation of this ServerId from the last 7 days: on</summary>
    LastConfirmation,
    /// <summary>Unknown without one: off</summary>
    Unconfirmed
}

/// <summary>The answer of GET /v1/server: Status null when none came (network error, timeout), Problem then says why</summary>
public readonly record struct ServerReply(int? Status, string Body, string Problem);

/// <summary>
/// ACGarage: an official server is one the ranking server knows, not one whose Driving.Ranking is filled in (anyone can
/// type values there). At the start, before the services that read DrivingParams.IsActive are made, a server whose
/// configuration claims to be official asks GET {Url}/v1/server, signed like the entitlements lookup: 200 with its
/// ServerId confirms it (DataFolder/official.json), 401 or 403 keeps driver points, classes and the police off. When the
/// ranking server can't answer, a confirmation of the last 7 days counts; OfficialRecord keeps it fresh while the server runs.
/// </summary>
public static class OfficialCheck
{
    public const string FileName = "official.json";
    public const long MaxAgeMilliseconds = 7 * 24 * 3600_000L;
    // A confirmation a little ahead of now (the clock set back since) still counts, not one from far ahead
    public const long MaxAheadMilliseconds = 5 * 60_000;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string PathOf(DrivingParams p) => Path.Join(p.DataFolder, FileName);

    /// <summary>The answer of GET /v1/server (<paramref name="status"/> null: none came)</summary>
    public static OfficialAnswer Classify(int? status, string body, string serverId) => status switch
    {
        200 => !string.IsNullOrEmpty(serverId) && RankingProtocol.ServerIdOf(body) == serverId ? OfficialAnswer.Registered : OfficialAnswer.Unknown,
        401 or 403 => OfficialAnswer.Refused,
        _ => OfficialAnswer.Unknown
    };

    /// <summary>A confirmation of this ServerId from the last <see cref="MaxAgeMilliseconds"/></summary>
    public static bool IsFresh(OfficialConfirmation? stored, string serverId, long now) =>
        stored != null && !string.IsNullOrEmpty(serverId) && stored.ServerId == serverId
        && now - stored.ConfirmedAt <= MaxAgeMilliseconds && stored.ConfirmedAt - now <= MaxAheadMilliseconds;

    /// <summary>The check (pure, for unit tests): the answer of GET /v1/server, and official.json when the answer says nothing</summary>
    public static OfficialOutcome Decide(int? status, string body, string serverId, OfficialConfirmation? stored, long now) => Classify(status, body, serverId) switch
    {
        OfficialAnswer.Registered => OfficialOutcome.Confirmed,
        OfficialAnswer.Refused => OfficialOutcome.NotRegistered,
        _ => IsFresh(stored, serverId, now) ? OfficialOutcome.LastConfirmation : OfficialOutcome.Unconfirmed
    };

    /// <summary>The official features run</summary>
    public static bool Registered(this OfficialOutcome outcome) => outcome is OfficialOutcome.Confirmed or OfficialOutcome.LastConfirmation;

    /// <summary>
    /// At the start, before the services: sets DrivingParams.Registered. Asks the ranking server only when the
    /// configuration claims an official server (Driving.Enabled with a complete Driving.Ranking); null otherwise. Never throws
    /// </summary>
    public static async Task<OfficialOutcome?> RunAsync(DrivingParams p, CancellationToken token = default)
    {
        using var http = new HttpClient { Timeout = Timeout, MaxResponseContentBufferSize = 64 * 1024 };
        return await RunAsync(p, http, token);
    }

    /// <inheritdoc cref="RunAsync(DrivingParams, CancellationToken)"/>
    public static async Task<OfficialOutcome?> RunAsync(DrivingParams p, HttpClient http, CancellationToken token = default)
    {
        p.Registered = false;
        if (!p.ClaimsOfficial) return null;

        var ranking = p.Ranking;
        string path = PathOf(p);
        var reply = await AskAsync(http, ranking, token);
        var stored = Load(path);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var outcome = Decide(reply.Status, reply.Body, ranking.ServerId, stored, now);
        switch (outcome)
        {
            case OfficialOutcome.Confirmed:
                TrySave(path, new OfficialConfirmation { ServerId = ranking.ServerId, ConfirmedAt = now });
                Log.Information("Driving: the ranking server confirmed {ServerId} as an official ACGarage server", ranking.ServerId);
                break;
            case OfficialOutcome.NotRegistered:
                TryDelete(path);
                Log.Error("Driving: {ServerId} is not registered as an official ACGarage server (Driving.Ranking ServerId/Key; the ranking server answered {Answer}): points, classes and the police stay off",
                    ranking.ServerId, Describe(reply));
                break;
            case OfficialOutcome.LastConfirmation:
                Log.Warning("Driving: could not reach the ranking server to confirm {ServerId} ({Problem}), its last confirmation of {ConfirmedAt} counts for 7 days",
                    ranking.ServerId, Describe(reply), DateTimeOffset.FromUnixTimeMilliseconds(stored!.ConfirmedAt));
                break;
            default:
                Log.Warning("Driving: could not reach the ranking server to confirm {ServerId} as an official ACGarage server ({Problem}), and it has no confirmation of the last 7 days: points, classes and the police stay off until a start reaches it",
                    ranking.ServerId, Describe(reply));
                break;
        }

        p.Registered = outcome.Registered();
        return outcome;
    }

    /// <summary>GET {Url}/v1/server signed by this server. Never throws: no answer is a Status of null</summary>
    public static async Task<ServerReply> AskAsync(HttpClient http, RankingParams ranking, CancellationToken token = default)
    {
        try
        {
            var uri = RankingProtocol.ServerUri(ranking.Url);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            RankingProtocol.SignRequest(request, ranking.ServerId, ranking.Key, RankingProtocol.SignedGet(uri));
            using var response = await http.SendAsync(request, token);
            return new ServerReply((int)response.StatusCode, await response.Content.ReadAsStringAsync(token), "");
        }
        catch (Exception ex)
        {
            return new ServerReply(null, "", ex is OperationCanceledException ? $"no answer within {http.Timeout.TotalSeconds:0} s" : ex.Message);
        }
    }

    /// <summary>A refusal or a problem of the ranking server for the log: the status and its error</summary>
    public static string Describe(int status, string error) => (status, error) switch
    {
        (401, "stale") => "401 stale: this computer's clock is more than 5 minutes off",
        (404, "") => "404: no /v1/server there yet",
        (_, "") => status.ToString(),
        _ => $"{status} {error}"
    };

    private static string Describe(ServerReply reply) => reply.Status switch
    {
        null => reply.Problem,
        200 => "200 that is not for this server",
        { } status => Describe(status, RankingProtocol.ErrorOf(reply.Body))
    };

    /// <summary>official.json, null when there is none or it can't be read</summary>
    public static OfficialConfirmation? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<OfficialConfirmation>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warning("Driving: could not read {Path}: {Message}", path, ex.Message);
            return null;
        }
    }

    /// <summary>Writes official.json through a temporary file, so a crash never leaves half a file</summary>
    public static void Save(string path, OfficialConfirmation confirmation)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(confirmation, Options));
        File.Move(tmp, path, true);
    }

    public static void Delete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    internal static bool TrySave(string path, OfficialConfirmation confirmation)
    {
        try
        {
            Save(path, confirmation);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Driving: could not write {Path}: {Message}", path, ex.Message);
            return false;
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Driving: could not delete {Path}: {Message}", path, ex.Message);
        }
    }
}

/// <summary>
/// official.json while the server runs: an answer of the ranking server to a signed request of this server (a report, an
/// entitlements lookup, a signed heartbeat) confirms it again, written at most every 10 minutes; a 401 or 403 deletes it.
/// Either counts from the next start (OfficialCheck): what runs now stays on. Thread safe
/// </summary>
public sealed class OfficialRecord
{
    public const long WriteMilliseconds = 10 * 60_000;

    private readonly DrivingParams _params;
    private readonly string _path;
    private readonly object _lock = new();
    // When official.json was written last, long.MinValue when it was not (or was deleted since)
    private long _writtenAt;
    private bool _refusalLogged;
    private bool _writeLogged;

    public OfficialRecord(ACServerConfiguration configuration) : this(configuration.Extra.Driving)
    {
    }

    internal OfficialRecord(DrivingParams p)
    {
        _params = p;
        _path = OfficialCheck.PathOf(p);
        // Confirmed at the start: not written again within WriteMilliseconds
        _writtenAt = p.IsActive && OfficialCheck.Load(_path) is { } stored && stored.ServerId == p.Ranking.ServerId ? stored.ConfirmedAt : long.MinValue;
    }

    /// <summary>The ranking server took a signed request of this server. True when official.json was written now</summary>
    public bool Confirmed() => Confirmed(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <inheritdoc cref="Confirmed()"/>
    public bool Confirmed(long now)
    {
        if (!_params.IsActive) return false;
        lock (_lock)
        {
            // A clock set back writes at once rather than not for a long time
            if (_writtenAt != long.MinValue && now >= _writtenAt && now - _writtenAt < WriteMilliseconds) return false;
            _writtenAt = now;
            try
            {
                OfficialCheck.Save(_path, new OfficialConfirmation { ServerId = _params.Ranking.ServerId, ConfirmedAt = now });
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (_writeLogged) return false;
                _writeLogged = true;
                Log.Warning("Driving: could not write {Path}: {Message}", _path, ex.Message);
                return false;
            }
        }
    }

    /// <summary>The ranking server refused a signed request of this server with 401 or 403 (<paramref name="error"/>: its "error")</summary>
    public void Refused(int status, string error)
    {
        if (!_params.IsActive) return;
        bool first;
        lock (_lock)
        {
            _writtenAt = long.MinValue;
            OfficialCheck.TryDelete(_path);
            first = !_refusalLogged;
            _refusalLogged = true;
        }

        if (first)
        {
            Log.Error("Driving: the ranking server refused {ServerId} ({Answer}): it is not registered as an official ACGarage server (Driving.Ranking ServerId/Key). Points, classes and the police stay on until the server restarts, then off",
                _params.Ranking.ServerId, OfficialCheck.Describe(status, error));
        }
        else
        {
            Log.Debug("Driving: the ranking server refused {ServerId} again ({Status} {Error})", _params.Ranking.ServerId, status, error);
        }
    }
}
