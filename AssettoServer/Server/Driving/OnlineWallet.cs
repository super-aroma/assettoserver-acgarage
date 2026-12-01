using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>
/// The last central wallet answer of each driver (key: Steam ID), with the money entries the ranking server took since
/// added: an answer from before an entry was sent does not have it yet. Not thread safe: callers hold DrivingService's lock.
/// </summary>
public sealed class EntitlementCache
{
    private readonly Dictionary<string, (Entitlement Value, long At)> _answers = new();

    public void Set(string driver, Entitlement value, long at) => _answers[driver] = (value, at);

    public Entitlement? Get(string driver) => _answers.TryGetValue(driver, out var answer) ? answer.Value : null;

    /// <summary>Answered within <see cref="OnlineWallet.CacheMilliseconds"/>: no need to ask again</summary>
    public bool IsFresh(string driver, long now) =>
        _answers.TryGetValue(driver, out var answer) && now >= answer.At && now - answer.At < OnlineWallet.CacheMilliseconds;

    public void Acknowledged(IEnumerable<(MoneyEntry Entry, long TakenAt)> entries)
    {
        foreach (var (entry, takenAt) in entries)
        {
            if (_answers.TryGetValue(entry.Driver, out var answer) && answer.At < takenAt) answer.Value.Money += entry.Delta;
        }
    }
}

/// <summary>
/// ACGarage Online (official servers): a joining driver's car classes and money from the central wallet, GET
/// {Url}/v1/entitlements signed by this server. Asked at most once a minute per driver, and never for long: when the
/// ranking server can't be reached, the last answer known counts, else the local record as it is.
/// </summary>
public sealed class OnlineWallet : IDisposable
{
    public const long CacheMilliseconds = 60_000;

    private readonly DrivingService _driving;
    private readonly RankingParams _params;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    // Statuses already logged: a misconfigured server would log every join otherwise
    private readonly HashSet<int> _warned = new();

    public OnlineWallet(DrivingService driving, ACServerConfiguration configuration)
    {
        _driving = driving;
        _params = configuration.Extra.Driving.Ranking;
    }

    /// <summary>The local record of the driver gets the classes and money of the central wallet. Never throws</summary>
    public async Task RefreshAsync(ulong guid, string name)
    {
        if (!_driving.Enabled || !_params.IsOfficial) return;
        try
        {
            Entitlement? answer = null;
            if (!_driving.HasFreshEntitlements(guid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                string id = RankingProtocol.DriverId(_params.Salt, guid);
                var answers = await FetchAsync([id]);
                if (answers != null && !answers.TryGetValue(id, out answer))
                    Log.Debug("Driving: the central wallet did not answer for a driver");
            }

            _driving.ApplyEntitlements(guid, name, answer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Driving: could not read the central wallet of {Name}", name);
        }
    }

    /// <summary>Classes and money by driver id, null when the ranking server could not be asked</summary>
    private async Task<Dictionary<string, Entitlement>?> FetchAsync(IReadOnlyList<string> ids)
    {
        try
        {
            var uri = RankingProtocol.EntitlementsUri(_params.Url, ids);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            RankingProtocol.SignRequest(request, _params.ServerId, _params.Key, RankingProtocol.SignedGet(uri));
            using var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                bool first;
                lock (_warned) first = _warned.Add(status);
                if (first) Log.Warning("Driving: the central wallet answered {Status}, using the last known classes and money", status);
                return null;
            }

            var answers = RankingProtocol.ParseEntitlements(await response.Content.ReadAsStringAsync());
            if (answers == null) Log.Warning("Driving: the central wallet's answer is no entitlements list");
            return answers;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            Log.Debug("Driving: could not reach the central wallet: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>The local record from the central wallet: its classes, and its money plus the entries not taken by it yet</summary>
    public static void Apply(DriverRecord r, Entitlement wallet, long pending)
    {
        r.Tiers = wallet.Tiers.ToList();
        r.Money = wallet.Money + pending;
    }

    public void Dispose() => _http.Dispose();
}
