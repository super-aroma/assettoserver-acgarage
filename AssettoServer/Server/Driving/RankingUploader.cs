using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>ACGarage (Driving.Ranking): reports changed driver points and best laps to the ranking server every UploadMinutes</summary>
public sealed class RankingUploader : BackgroundService
{
    // About 150 bytes an item: well below the 512 KB limit of the ranking server
    private const int ItemsPerReport = 500;
    // The first report to a new ranking server holds every record: at most this many reports in a row
    private const int ReportsPerRound = 40;

    private readonly DrivingService _driving;
    private readonly RankingParams _params;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public RankingUploader(DrivingService driving, ACServerConfiguration configuration)
    {
        _driving = driving;
        _params = configuration.Extra.Driving.Ranking;
    }

    private bool Enabled => _driving.Enabled && !string.IsNullOrWhiteSpace(_params.Url);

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
            long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var request = new HttpRequestMessage(HttpMethod.Post, _params.Url.TrimEnd('/') + "/v1/report");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.Add(RankingProtocol.ServerHeader, _params.ServerId);
            request.Headers.Add(RankingProtocol.TimeHeader, time.ToString());
            request.Headers.Add(RankingProtocol.SignatureHeader, RankingProtocol.Sign(_params.Key, _params.ServerId, time, body));
            using var response = await _http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Driving: the ranking server answered {Status}", (int)response.StatusCode);
                _driving.RestoreRankingChanges(taken.Drivers, taken.Laps);
                return false;
            }

            _driving.AcknowledgeRankingChanges(taken.Drivers, taken.Laps);
            Log.Debug("Driving: reported {Drivers} drivers and {Laps} laps", taken.Report.Drivers.Count, taken.Report.Laps.Count);
            return taken.Drivers.Length + taken.Laps.Length >= ItemsPerReport;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warning("Driving: could not reach the ranking server: {Message}", ex.Message);
            _driving.RestoreRankingChanges(taken.Drivers, taken.Laps);
            return false;
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
