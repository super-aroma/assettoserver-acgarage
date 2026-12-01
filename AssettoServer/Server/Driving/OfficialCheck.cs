using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Driving;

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
    /// <summary>Registered: on</summary>
    Confirmed,
    /// <summary>Refused: off</summary>
    NotRegistered,
    /// <summary>Unknown until <see cref="OfficialCheck.MaxWait"/>: off until the next start</summary>
    Unreachable
}

/// <summary>The answer of GET /v1/server: Status null when none came (network error, timeout), Problem then says why</summary>
public readonly record struct ServerReply(int? Status, string Body, string Problem);

/// <summary>
/// ACGarage: an official server is one the ACGarage ranking server knows, not one whose Driving.Ranking is filled in
/// (anyone can type values there). At the start, before the services that read DrivingParams.IsActive are made, a server
/// whose configuration claims to be official asks GET {Url}/v1/server, signed like the entitlements lookup: 200 with its
/// ServerId turns driver points, classes and the police on, 401 or 403 keeps them off. Nothing is kept from an earlier
/// start: without an answer it asks again for up to <see cref="MaxWait"/>, then they stay off until the next start.
/// </summary>
public static class OfficialCheck
{
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
    // The confirmation an earlier build kept: no longer used
    private const string OldConfirmationFile = "official.json";

    /// <summary>The answer of GET /v1/server (<paramref name="status"/> null: none came)</summary>
    public static OfficialAnswer Classify(int? status, string body, string serverId) => status switch
    {
        200 => !string.IsNullOrEmpty(serverId) && RankingProtocol.ServerIdOf(body) == serverId ? OfficialAnswer.Registered : OfficialAnswer.Unknown,
        401 or 403 => OfficialAnswer.Refused,
        _ => OfficialAnswer.Unknown
    };

    /// <summary>The wait before try <paramref name="retry"/> + 1 (1: after the first): 2, 4, 8, 16 s, then 30 s</summary>
    public static TimeSpan Backoff(int retry) => TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Clamp(retry - 1, 0, 4)));

    /// <summary>
    /// At the start, before the services: sets DrivingParams.Registered. Asks the ranking server only when the
    /// configuration claims an official server (Driving.Enabled with a complete Driving.Ranking of the ACGarage ranking
    /// server); null otherwise. Takes at most about <see cref="MaxWait"/>; throws OperationCanceledException only when
    /// <paramref name="token"/> is cancelled (Ctrl+C meanwhile)
    /// </summary>
    public static async Task<OfficialOutcome?> RunAsync(DrivingParams p, CancellationToken token = default)
    {
        using var http = new HttpClient { Timeout = AttemptTimeout, MaxResponseContentBufferSize = 64 * 1024 };
        return await RunAsync(p, http, MaxWait, Backoff, token);
    }

    /// <param name="p">The Driving section</param>
    /// <param name="http">Tests: a ranking server of their own (its handler)</param>
    /// <param name="maxWait">How long it asks again without an answer</param>
    /// <param name="backoff">The wait after try n</param>
    /// <param name="token">Cancelled: stops at once, OperationCanceledException</param>
    internal static async Task<OfficialOutcome?> RunAsync(DrivingParams p, HttpClient http, TimeSpan maxWait, Func<int, TimeSpan> backoff, CancellationToken token)
    {
        p.Registered = false;
        RemoveOldConfirmation(p);
        if (!p.ClaimsOfficial) return null;

        var ranking = p.Ranking;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(maxWait);
        for (int attempt = 1; ; attempt++)
        {
            // The deadline ends a try that is still waiting for its answer: no answer
            var reply = await AskAsync(http, ranking, deadline.Token);
            token.ThrowIfCancellationRequested();
            switch (Classify(reply.Status, reply.Body, ranking.ServerId))
            {
                case OfficialAnswer.Registered:
                    Log.Information("Driving: the ACGarage ranking server confirmed {ServerId} as an official server", ranking.ServerId);
                    p.Registered = true;
                    return OfficialOutcome.Confirmed;
                case OfficialAnswer.Refused:
                    Log.Error("Driving: {ServerId} is not registered as an official ACGarage server (Driving.Ranking ServerId/Key; the ranking server answered {Answer}): points, classes and the police stay off",
                        ranking.ServerId, Describe(reply));
                    return OfficialOutcome.NotRegistered;
            }

            if (attempt == 1)
            {
                Log.Warning("Driving: could not reach the ACGarage ranking server to confirm {ServerId} ({Problem}), trying again for up to {Minutes} minutes before the server starts",
                    ranking.ServerId, Describe(reply), maxWait.TotalMinutes);
            }
            else
            {
                Log.Debug("Driving: try {Attempt} to reach the ranking server: {Problem}", attempt, Describe(reply));
            }

            try
            {
                await Task.Delay(backoff(attempt), deadline.Token);
            }
            catch (OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                Log.Warning("Driving: the ACGarage ranking server could not confirm {ServerId} within {Minutes} minutes ({Problem}): points, classes and the police stay off until the next start",
                    ranking.ServerId, maxWait.TotalMinutes, Describe(reply));
                return OfficialOutcome.Unreachable;
            }
        }
    }

    /// <summary>GET {Url}/v1/server signed by this server. Never throws: no answer (or <paramref name="token"/> cancelled) is a Status of null</summary>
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
            return new ServerReply(null, "", ex is OperationCanceledException ? "no answer" : ex.Message);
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

    /// <summary>DataFolder/official.json of an earlier build: a confirmation kept there no longer counts</summary>
    private static void RemoveOldConfirmation(DrivingParams p)
    {
        if (string.IsNullOrEmpty(p.DataFolder)) return;
        string path = Path.Join(p.DataFolder, OldConfirmationFile);
        try
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            Log.Debug("Driving: removed {Path}, no longer used", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Driving: could not delete {Path}: {Message}", path, ex.Message);
        }
    }
}

/// <summary>
/// A refusal of the ranking server (401 or 403) to a signed request of this server while it runs: a report, an
/// entitlements lookup, a signed heartbeat. What runs now stays on; OfficialCheck turns it off at the next start.
/// Logged once. Thread safe
/// </summary>
public sealed class OfficialRefusals
{
    private readonly DrivingParams _params;
    private int _logged;

    public OfficialRefusals(ACServerConfiguration configuration) : this(configuration.Extra.Driving)
    {
    }

    internal OfficialRefusals(DrivingParams p)
    {
        _params = p;
    }

    /// <summary>The ranking server refused a signed request with <paramref name="status"/> (<paramref name="error"/>: its "error"). True when it was logged now</summary>
    public bool Refused(int status, string error)
    {
        if (!_params.IsActive) return false;
        if (Interlocked.Exchange(ref _logged, 1) == 0)
        {
            Log.Warning("Driving: the ranking server refused {ServerId} ({Answer}): not registered as an official ACGarage server (Driving.Ranking ServerId/Key). Points, classes and the police stay on until the server restarts; the next start will be off",
                _params.Ranking.ServerId, OfficialCheck.Describe(status, error));
            return true;
        }

        Log.Debug("Driving: the ranking server refused {ServerId} again ({Status} {Error})", _params.Ranking.ServerId, status, error);
        return false;
    }
}
