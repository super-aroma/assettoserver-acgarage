using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>
/// ACGarage (Driving.Ranking): official servers report changed driver points, best laps and money entries (central
/// wallet) to the ranking server every UploadMinutes
/// </summary>
public sealed class RankingUploader : BackgroundService
{
    // About 150 bytes an item, this many drivers and laps and as many money entries: well below the 512 KB limit of the ranking server
    private const int ItemsPerReport = 500;
    // The first report to a new ranking server holds every record: at most this many reports in a row
    private const int ReportsPerRound = 40;

    private readonly DrivingService _driving;
    private readonly RankingParams _params;
    private readonly OfficialRecord _official;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly DistinctProblems _problems = new();
    private bool _moneyWarned;

    public RankingUploader(DrivingService driving, ACServerConfiguration configuration, OfficialRecord official)
    {
        _driving = driving;
        _params = configuration.Extra.Driving.Ranking;
        _official = official;
    }

    private bool Enabled => _driving.Enabled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        Log.Information("Driving: reporting to the ranking server {Url} as {ServerId}", _params.Url, _params.ServerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(_params.UploadMinutes), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }

            await UploadAsync(stoppingToken);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (Enabled) await UploadAsync(cancellationToken);
    }

    /// <summary>
    /// Sends the queued changes in reports of ItemsPerReport, until none is left or one fails. Never throws: a problem
    /// ends the round (once per problem in the log), never the uploads or the server
    /// </summary>
    private async Task UploadAsync(CancellationToken token)
    {
        try
        {
            for (int i = 0; i < ReportsPerRound; i++)
            {
                if (!await UploadOneAsync(token)) return;
            }
        }
        catch (Exception ex)
        {
            Problem(ex);
        }
    }

    private void Problem(Exception ex)
    {
        if (_problems.IsNew(ex)) Log.Warning(ex, "Driving: error in the report to the ranking server");
        else Log.Debug("Driving: error in the report to the ranking server: {Message}", ex.Message);
    }

    /// <summary>True when a report went through and more may be queued</summary>
    private async Task<bool> UploadOneAsync(CancellationToken token)
    {
        var changes = _driving.TakeRankingChanges(_params.Salt, ItemsPerReport);
        if (changes is not { } taken) return false;

        // Acknowledged or restored: done with them
        bool settled = false;
        try
        {
            string body = RankingProtocol.Serialize(taken.Report);
            using var request = new HttpRequestMessage(HttpMethod.Post, _params.Url.TrimEnd('/') + "/v1/report");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            RankingProtocol.SignRequest(request, _params.ServerId, _params.Key, body);
            using var response = await _http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                Log.Warning("Driving: the ranking server answered {Status}", status);
                _driving.RestoreRankingChanges(taken.Drivers, taken.Laps, taken.Money);
                settled = true;
                if (status is 401 or 403) _official.Refused(status, RankingProtocol.ErrorOf(await response.Content.ReadAsStringAsync(token)));
                return false;
            }

            _official.Confirmed();

            // A ranking server that doesn't take money entries yet: drivers and laps are done, the money entries stay pending as they were
            bool moneyTaken = taken.Money.Length == 0 || RankingProtocol.ReportTookMoney(await response.Content.ReadAsStringAsync(token));
            _driving.AcknowledgeRankingChanges(taken.Drivers, taken.Laps, taken.Money, moneyTaken);
            settled = true;
            if (!moneyTaken && !_moneyWarned)
            {
                _moneyWarned = true;
                Log.Warning("Driving: the ranking server does not take money entries yet, they stay pending until it does");
            }

            Log.Debug("Driving: reported {Drivers} drivers, {Laps} laps and {Money} money entries", taken.Report.Drivers.Count, taken.Report.Laps.Count, moneyTaken ? taken.Money.Length : 0);
            return taken.Drivers.Length + taken.Laps.Length >= ItemsPerReport || (moneyTaken && taken.Money.Length >= ItemsPerReport);
        }
        catch (Exception ex)
        {
            // Sent again next time, the same (whatever went wrong: an Url HttpClient can't send to throws InvalidOperationException)
            if (!settled) _driving.RestoreRankingChanges(taken.Drivers, taken.Laps, taken.Money);
            if (ex is HttpRequestException or TaskCanceledException) Log.Warning("Driving: could not reach the ranking server: {Message}", ex.Message);
            else Problem(ex);
            return false;
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}

/// <summary>
/// The problems of a loop that runs every round (ranking reports, server browser heartbeats) already logged: a
/// misconfigured server would log the same one every round otherwise. Thread safe
/// </summary>
public sealed class DistinctProblems
{
    // Problems with a new message every time (a time in it) don't grow it without bound
    private const int MaxProblems = 32;
    private readonly HashSet<string> _logged = new();

    /// <summary>True the first time this problem (its type and message) comes up</summary>
    public bool IsNew(Exception ex)
    {
        lock (_logged) return _logged.Count < MaxProblems && _logged.Add($"{ex.GetType().FullName}: {ex.Message}");
    }
}
