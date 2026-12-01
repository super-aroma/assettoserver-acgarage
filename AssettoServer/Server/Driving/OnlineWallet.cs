using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>
/// The last central wallet answer of each driver (key: Steam ID), with the money entries the ranking server took since
/// added: an answer from before an entry first went out does not have it yet. An answer from after that may or may not
/// have it (the request and the report cross on the way): it is asked again at the next join. Kept while the driver is here and
/// <see cref="KeepMilliseconds"/> after they were last seen, at most <see cref="MaxAnswers"/> answers. Not thread safe:
/// callers hold DrivingService's lock.
/// </summary>
public sealed class EntitlementCache
{
    /// <summary>An answer is dropped this long after its driver was last seen (answer, join, on the server or leaving)</summary>
    public const long KeepMilliseconds = 10 * 60_000;
    /// <summary>Beyond this many answers the ones seen longest ago go: many joins in a short time can't grow it without bound</summary>
    public const int MaxAnswers = 4096;

    private sealed class Answer(Entitlement value, long at)
    {
        public Entitlement Value { get; } = value;
        public long At { get; } = at;
        public long SeenAt { get; set; } = at;
        /// <summary>Whether it has an acknowledged entry is not known: ask again</summary>
        public bool Unsure { get; set; }
    }

    private readonly Dictionary<string, Answer> _answers = new();

    public int Count => _answers.Count;

    public void Set(string driver, Entitlement value, long at)
    {
        _answers[driver] = new Answer(value, at);
        if (_answers.Count > MaxAnswers) Evict(at);
    }

    public Entitlement? Get(string driver) => _answers.TryGetValue(driver, out var answer) ? answer.Value : null;

    /// <summary>When the driver's answer came, long.MinValue without one</summary>
    public long AnsweredAt(string driver) => _answers.TryGetValue(driver, out var answer) ? answer.At : long.MinValue;

    /// <summary>Answered within <see cref="OnlineWallet.CacheMilliseconds"/>: no need to ask again</summary>
    public bool IsFresh(string driver, long now) =>
        _answers.TryGetValue(driver, out var answer) && !answer.Unsure && now >= answer.At && now - answer.At < OnlineWallet.CacheMilliseconds;

    /// <summary>The answer may or may not have a money entry of the driver (sent before it, not acknowledged yet): asked again at the next join</summary>
    public void Unsure(string driver)
    {
        if (_answers.TryGetValue(driver, out var answer)) answer.Unsure = true;
    }

    /// <summary>The driver is here (or just left): the answer stays the fallback for another <see cref="KeepMilliseconds"/></summary>
    public void Seen(string driver, long now)
    {
        if (_answers.TryGetValue(driver, out var answer) && now > answer.SeenAt) answer.SeenAt = now;
    }

    /// <summary>Drops the answers of drivers not seen for <see cref="KeepMilliseconds"/>, and beyond <see cref="MaxAnswers"/> the ones seen longest ago</summary>
    public void Evict(long now)
    {
        foreach (var (driver, answer) in _answers)
        {
            if (now - answer.SeenAt >= KeepMilliseconds) _answers.Remove(driver);
        }

        if (_answers.Count <= MaxAnswers) return;
        // Down to three quarters: not a sort at every answer while it is full
        var oldest = _answers.OrderBy(a => a.Value.SeenAt).Take(_answers.Count - MaxAnswers * 3 / 4).Select(a => a.Key).ToList();
        foreach (string driver in oldest) _answers.Remove(driver);
    }

    /// <summary>
    /// Entries the ranking server took: an answer from before an entry first went out gets it added (the pending entries
    /// no longer have it); a later answer may already have it, so it is asked again at the next join
    /// </summary>
    public void Acknowledged(IEnumerable<(MoneyEntry Entry, long FirstSentAt)> entries)
    {
        foreach (var (entry, firstSentAt) in entries)
        {
            if (!_answers.TryGetValue(entry.Driver, out var answer)) continue;
            if (answer.At < firstSentAt) answer.Value.Money += entry.Delta;
            else answer.Unsure = true;
        }
    }
}

/// <summary>
/// Central wallet lookups of joining drivers: one at a time per driver (a second join of the same driver waits for the
/// same answer) and at most a few at once; a lookup that can't start within the wait gets no answer (the last one
/// known counts). Many joins in a short time never make more calls to the ranking server than that.
/// </summary>
public sealed class WalletLookups
{
    private readonly Func<string, Task<Entitlement?>> _fetch;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _wait;
    private readonly Dictionary<string, Task<Entitlement?>> _inFlight = new();

    /// <param name="fetch">The answer for a driver id, null when there is none</param>
    public WalletLookups(Func<string, Task<Entitlement?>> fetch, int maxConcurrent, TimeSpan wait)
    {
        _fetch = fetch;
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _wait = wait;
    }

    /// <summary>Drivers being looked up now</summary>
    public int InFlight
    {
        get { lock (_inFlight) return _inFlight.Count; }
    }

    public async Task<Entitlement?> LookupAsync(string id)
    {
        Task<Entitlement?> task;
        lock (_inFlight)
        {
            if (!_inFlight.TryGetValue(id, out task!))
            {
                task = Task.Run(() => RunAsync(id));
                _inFlight[id] = task;
            }
        }

        try
        {
            return await task;
        }
        finally
        {
            lock (_inFlight)
            {
                if (_inFlight.TryGetValue(id, out var current) && current == task) _inFlight.Remove(id);
            }
        }
    }

    private async Task<Entitlement?> RunAsync(string id)
    {
        if (!await _slots.WaitAsync(_wait))
        {
            Log.Debug("Driving: too many central wallet lookups at once, using the last known classes and money");
            return null;
        }

        try
        {
            return await _fetch(id);
        }
        finally
        {
            _slots.Release();
        }
    }
}

/// <summary>
/// ACGarage Online (official servers): a joining driver's car classes and money from the central wallet, GET
/// {Url}/v1/entitlements signed by this server. Asked at most once a minute per driver (and again before a class is
/// refused: DrivingSlotFilter), and never for long: when the ranking server can't be reached, the last answer known
/// counts, else the local record as it is.
/// </summary>
public sealed class OnlineWallet : IDisposable
{
    public const long CacheMilliseconds = 60_000;
    // Lookups to the ranking server at once, and how long a join waits for one to start
    private const int MaxLookups = 4;
    private static readonly TimeSpan LookupWait = TimeSpan.FromSeconds(3);

    private readonly DrivingService _driving;
    private readonly RankingParams _params;
    private readonly OfficialRecord? _official;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly WalletLookups _lookups;
    // Statuses already logged: a misconfigured server would log every join otherwise
    private readonly HashSet<int> _warned = new();

    public OnlineWallet(DrivingService driving, ACServerConfiguration configuration, OfficialRecord official) : this(driving, configuration, null, official)
    {
    }

    /// <param name="fetch">Tests: the answer for a driver id instead of the ranking server's</param>
    internal OnlineWallet(DrivingService driving, ACServerConfiguration configuration, Func<string, Task<Entitlement?>>? fetch, OfficialRecord? official = null)
    {
        _driving = driving;
        _params = configuration.Extra.Driving.Ranking;
        _official = official;
        _lookups = new WalletLookups(fetch ?? FetchOneAsync, MaxLookups, LookupWait);
    }

    /// <summary>
    /// The local record of the driver gets the classes and money of the central wallet. Never throws. Only for a Steam ID
    /// Steam has verified (DrivingSlotFilter). True when the central wallet was asked now (whatever it answered), false
    /// when an answer of the last minute counted. <paramref name="force"/>: asked even then
    /// </summary>
    public async Task<bool> RefreshAsync(ulong guid, string name, bool force = false)
    {
        if (!_driving.Enabled) return false;
        bool asked = false;
        try
        {
            Entitlement? answer = null;
            if (force || !_driving.HasFreshEntitlements(guid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                asked = true;
                answer = await _lookups.LookupAsync(RankingProtocol.DriverId(_params.Salt, guid));
            }

            _driving.ApplyEntitlements(guid, name, answer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Driving: could not read the central wallet of {Name}", name);
        }

        return asked;
    }

    /// <summary>One driver's classes and money, null when the ranking server could not be asked or did not answer for them</summary>
    private async Task<Entitlement?> FetchOneAsync(string id)
    {
        var answers = await FetchAsync([id]);
        if (answers == null) return null;
        if (!answers.TryGetValue(id, out var answer)) Log.Debug("Driving: the central wallet did not answer for a driver");
        return answer;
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
                if (status is 401 or 403) _official?.Refused(status, RankingProtocol.ErrorOf(await response.Content.ReadAsStringAsync()));
                return null;
            }

            var answers = RankingProtocol.ParseEntitlements(await response.Content.ReadAsStringAsync());
            if (answers == null) Log.Warning("Driving: the central wallet's answer is no entitlements list");
            else _official?.Confirmed();
            return answers;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            Log.Debug("Driving: could not reach the central wallet: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>The local record from the central wallet: its classes, and its money plus the entries it can't have (MoneyLedger.NotIn)</summary>
    public static void Apply(DriverRecord r, Entitlement wallet, long notIn)
    {
        r.Tiers = wallet.Tiers.ToList();
        r.Money = wallet.Money + notIn;
    }

    public void Dispose() => _http.Dispose();
}
