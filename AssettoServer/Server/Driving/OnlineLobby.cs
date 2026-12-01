using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>
/// ACGarage Online (Driving.Online.Public): lists this server in the server browser of the AC Garage app with a
/// heartbeat a minute to {Driving.Ranking.Url}/v1/lobby/heartbeat, signed like a report by official servers. The
/// ranking server takes the address from the connection, never from the body, and drops a server after 3 minutes
/// without a heartbeat.
/// </summary>
public sealed class OnlineLobby : BackgroundService
{
    /// <summary>acg-features.json, embedded: the features of this build</summary>
    public const string FeaturesResource = "AssettoServer.acg-features.json";

    // The first heartbeat once the server listens; the ranking server takes one per 20 s at most
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly DrivingParams _params;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    // Statuses already logged: a refused heartbeat is logged once, not every minute
    private readonly HashSet<int> _warned = new();
    private readonly DistinctProblems _problems = new();
    private bool _listed;

    public OnlineLobby(ACServerConfiguration configuration, EntryCarManager entryCarManager)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _params = configuration.Extra.Driving;
    }

    // Any ACGarage-edition server may be listed; only an official one (driving on, DrivingParams.IsActive) signs
    private bool Enabled => _params.Online.Public && !string.IsNullOrWhiteSpace(_params.Ranking.Url);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        bool official = _params.IsActive;
        Log.Information("Driving: listing the server in the ACGarage Online server browser at {Url}{Official}", _params.Ranking.Url,
            official ? $" as the official server {_params.Ranking.ServerId}" : "");
        var features = Features();

        try
        {
            await Task.Delay(FirstDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SendAsync(features, official, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Every round again: logged once per problem, and never the end of the heartbeats or of the server
                    if (_problems.IsNew(ex)) Log.Warning(ex, "Driving: error in the server browser heartbeat");
                    else Log.Debug("Driving: error in the server browser heartbeat: {Message}", ex.Message);
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    private async Task SendAsync(IReadOnlyList<string> features, bool official, CancellationToken token)
    {
        var cars = _entryCarManager.EntryCars;
        string body = RankingProtocol.Serialize(Heartbeat(_configuration.Server, _params.Online, _entryCarManager.ConnectedCars.Count,
            PlayerSlots(_configuration.Extra, cars.Count(c => c.AiMode != AiMode.Fixed)), features, _configuration.ServerVersion));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _params.Ranking.Url.TrimEnd('/') + "/v1/lobby/heartbeat");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (official) RankingProtocol.SignRequest(request, _params.Ranking.ServerId, _params.Ranking.Key, body);
            using var response = await _http.SendAsync(request, token);
            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                if (!_listed) Log.Information("Driving: listed in the ACGarage Online server browser");
                _listed = true;
                return;
            }

            // Too soon after the last one (a restart): the next round
            if (status == 429 || !_warned.Add(status)) return;
            Log.Warning("Driving: the server browser refused the heartbeat: {Status} {Error}", status, ErrorOf(await response.Content.ReadAsStringAsync(token)));
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !token.IsCancellationRequested))
        {
            Log.Debug("Driving: could not reach the server browser: {Message}", ex.Message);
        }
    }

    /// <summary>The "error" of the ranking server's answer ({"error": "official"}), "" if none</summary>
    private static string ErrorOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()! : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>
    /// The players the server takes of <paramref name="slots"/> (the slots they can take): with AI traffic at most
    /// AiParams.MaxPlayerCount when it is set, like AiSlotFilter
    /// </summary>
    public static int PlayerSlots(ACExtraConfiguration extra, int slots) =>
        extra.EnableAi && extra.AiParams.MaxPlayerCount > 0 ? Math.Min(slots, extra.AiParams.MaxPlayerCount) : slots;

    /// <summary>
    /// The heartbeat (pure, for unit tests): the TCP port players join, the HTTP port, Online.Name or the server's NAME,
    /// the track folder without the CSP options, the players connected of the slots they can take (AI only slots
    /// don't count, nor those beyond AiParams.MaxPlayerCount: <see cref="PlayerSlots"/>)
    /// </summary>
    public static LobbyHeartbeat Heartbeat(ServerConfiguration server, OnlineParams online, int clients, int playerSlots, IReadOnlyList<string> features, string version)
    {
        int maxClients = Math.Max(1, playerSlots);
        return new LobbyHeartbeat
        {
            Port = server.TcpPort,
            HttpPort = server.HttpPort,
            Name = string.IsNullOrWhiteSpace(online.Name) ? server.Name : online.Name.Trim(),
            Track = CSPTrackOptions.Parse(server.Track).Track,
            Layout = server.TrackConfig,
            Kind = online.Kind,
            Clients = Math.Clamp(clients, 0, maxClients),
            MaxClients = maxClients,
            Features = features.ToList(),
            Version = version
        };
    }

    /// <summary>The features of this build (acg-features.json)</summary>
    public static IReadOnlyList<string> Features()
    {
        using var stream = typeof(OnlineLobby).Assembly.GetManifestResourceStream(FeaturesResource);
        if (stream == null) return [];
        using var reader = new StreamReader(stream);
        return ParseFeatures(reader.ReadToEnd());
    }

    /// <summary>The "features" of acg-features.json, empty when it has none</summary>
    public static List<string> ParseFeatures(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("features", out var list) || list.ValueKind != JsonValueKind.Array) return [];
            return list.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!).Distinct().ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
