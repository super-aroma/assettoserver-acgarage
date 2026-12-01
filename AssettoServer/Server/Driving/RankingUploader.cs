using System;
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
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private bool _moneyWarned;

    public RankingUploader(DrivingService driving, ACServerConfiguration configuration)
    {
        _driving = driving;
        _params = configuration.Extra.Driving.Ranking;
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

    /// <summary>Sends the queued changes in reports of ItemsPerReport, until none is left or one fails</summary>
    private async Task UploadAsync(CancellationToken token)
    {
        for (int i = 0; i < ReportsPerRound; i++)
        {
            if (!await UploadOneAsync(token)) return;
        }
    }

    /// <summary>True when a report went through and more may be queued</summary>
    private async Task<bool> UploadOneAsync(CancellationToken token)
    {
        var changes = _driving.TakeRankingChanges(_params.Salt, ItemsPerReport);
        if (changes is not { } taken) return false;

        try
        {
            string body = RankingProtocol.Serialize(taken.Report);
            using var request = new HttpRequestMessage(HttpMethod.Post, _params.Url.TrimEnd('/') + "/v1/report");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            RankingProtocol.SignRequest(request, _params.ServerId, _params.Key, body);
            using var response = await _http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Driving: the ranking server answered {Status}", (int)response.StatusCode);
                _driving.RestoreRankingChanges(taken.Drivers, taken.Laps, taken.Money);
                return false;
            }

            // A ranking server that doesn't take money entries yet: drivers and laps are done, the money entries stay pending as they were
            bool moneyTaken = taken.Money.Length == 0 || RankingProtocol.ReportTookMoney(await response.Content.ReadAsStringAsync(token));
            _driving.AcknowledgeRankingChanges(taken.Drivers, taken.Laps, taken.Money, moneyTaken);
            if (!moneyTaken && !_moneyWarned)
            {
                _moneyWarned = true;
                Log.Warning("Driving: the ranking server does not take money entries yet, they stay pending until it does");
            }

            Log.Debug("Driving: reported {Drivers} drivers, {Laps} laps and {Money} money entries", taken.Report.Drivers.Count, taken.Report.Laps.Count, moneyTaken ? taken.Money.Length : 0);
            return taken.Drivers.Length + taken.Laps.Length >= ItemsPerReport || (moneyTaken && taken.Money.Length >= ItemsPerReport);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warning("Driving: could not reach the ranking server: {Message}", ex.Message);
            _driving.RestoreRankingChanges(taken.Drivers, taken.Laps, taken.Money);
            return false;
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
