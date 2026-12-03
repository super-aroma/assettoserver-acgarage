using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Shared;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server.Driving;

public readonly record struct DriverRow(int Rank, string Name, int Points, string License, double Km);
public readonly record struct LapRow(int Rank, string Name, uint Ms, string Time);
public readonly record struct LapTable(string Track, string Layout, string Car, IReadOnlyList<LapRow> Laps);

/// <summary>
/// ACGarage (Driving): driver points, money and licence colours of the players from the distance they drive without
/// contacts, contacts, police tickets and escapes; best valid laps per track and car. Kept in DataFolder/driving.json.
/// Runs only on official servers the ranking server knows (DrivingParams.IsActive, OfficialCheck): money and car classes
/// are the central wallet's (ACGarage Online), the local ones a cache set at join (OnlineWallet), and every change of
/// money is also a money entry of the reports.
/// </summary>
public sealed class DrivingService : BackgroundService
{
    private const int TickMilliseconds = 500;
    private const int SaveMilliseconds = 30_000;
    private const int ContactMessageMilliseconds = 5_000;
    // A client reports a lasting contact several times: charged once per pair within this time
    private const int ContactDedupeMilliseconds = 3_000;
    // Two players' cars further apart than this by the server's positions didn't touch
    private const float MaxContactDistanceMeters = 12;
    // The welcome goes to the chat if the HUD script didn't say hello by then
    private const int WelcomeWaitMilliseconds = 10_000;

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    // The road's direction at a contact (who moved sideways into whom); null without AI
    private readonly AiSpline? _spline;
    private readonly DrivingParams _params;
    private readonly string _path;
    private readonly object _lock = new();
    private DrivingData _data = new();
    private bool _dirty;
    // Deceleration: m/s^2 between the last two samples (rear-ends after a hard braking are shared)
    private readonly Dictionary<EntryCar, (Vector3 Position, float Speed, long Time, float Deceleration)> _samples = new();
    private readonly Dictionary<ulong, long> _lastContactMessage = new();
    private readonly Dictionary<(ulong Guid, byte Other), long> _lastContact = new();
    private readonly Dictionary<ulong, LicenseColor> _licenses = new();
    // Changed since the last report to the ranking server
    private readonly HashSet<string> _changedDrivers = new();
    private readonly HashSet<(string LapKey, string Id)> _changedLaps = new();
    // Sent, not acknowledged yet: still saved as pending, so a crash during the upload doesn't lose them
    private readonly HashSet<string> _inFlightDrivers = new();
    private readonly HashSet<(string LapKey, string Id)> _inFlightLaps = new();
    // Official servers: money entries for the central wallet, and its last answers
    private MoneyLedger _money;
    private readonly EntitlementCache _entitlements = new();
    // Welcome in the chat at this server time unless the HUD said hello before
    private readonly Dictionary<ACTcpClient, long> _welcomeDue = new();
    // Got the welcome in the chat (a HUD that fails after its hello gets it then)
    private readonly HashSet<ACTcpClient> _welcomed = new();

    private readonly record struct LicenseChange(LicenseColor Before, LicenseColor Now, bool Changed);

    public DrivingService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, IEnumerable<AiSpline> splines, DrivingHud hud)
    {
        Hud = hud;
        _spline = splines.FirstOrDefault();
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _params = configuration.Extra.Driving;
        _path = Path.Join(_params.DataFolder, "driving.json");
        Messages = new DrivingMessages(_params.Language, configuration.Extra.AiParams.RightLaneOffsetKph >= 0);
        _money = new MoneyLedger(_data.PendingMoney);
    }

    public bool Enabled => _params.IsActive;
    /// <summary>Money and car classes are the central wallet's (ACGarage Online)</summary>
    public bool Official => _params.Ranking.IsOfficial;
    public DrivingParams Params => _params;
    public DrivingMessages Messages { get; }
    /// <summary>
    /// The driving commands where driving doesn't run: that it is for official servers where the operator turned
    /// Driving on, null (no reply, as before ACGarage Online) on a server that never did
    /// </summary>
    public string? NotOfficialReply() => _params.Enabled && !Enabled ? Messages.OfficialOnly() : null;
    public DrivingHud Hud { get; }

    private static long UnixNow => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            // A complete Driving.Ranking the ranking server did not confirm: OfficialCheck said why at the start
            if (_params.Enabled && !_params.ClaimsOfficial)
                Log.Warning("Driving: points, money, car classes and the police are for official ACGarage servers only (Driving.Ranking with the Url {Url}, a ServerId, Key and Salt); they stay off here",
                    RankingParams.OfficialRankingUrl);
            return Task.CompletedTask;
        }

        _data = DrivingStore.Load(_path);
        _money = new MoneyLedger(_data.PendingMoney);
        LoadPendingRankingChanges();
        Log.Information("Driving: {Drivers} drivers in {Path}", _data.Drivers.Count, Path.GetFullPath(_path));
        _entryCarManager.ClientConnected += OnClientConnected;
        _entryCarManager.ClientDisconnected += OnClientDisconnected;
        Hud.Ready += OnHudReady;
        Hud.Failed += OnHudFailed;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (Enabled) Save();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastSave = Environment.TickCount64;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
                if (Environment.TickCount64 - lastSave >= SaveMilliseconds)
                {
                    lastSave = Environment.TickCount64;
                    EvictEntitlements();
                    Save();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Driving: error in the update");
            }

            try
            {
                await Task.Delay(TickMilliseconds, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Changes not reported before the last stop are reported now (money entries sent before go again as they were).
    /// A new ranking server (ServerId) gets every driver and lap once, also the records from before ranking was set up;
    /// the money entries the old one had not acknowledged are dropped (DrivingStore.ForRankingServer)
    /// </summary>
    private void LoadPendingRankingChanges()
    {
        _changedDrivers.UnionWith(_data.PendingDrivers);
        foreach (string pending in _data.PendingLaps)
        {
            int tab = pending.IndexOf('\t');
            if (tab > 0) _changedLaps.Add((pending[..tab], pending[(tab + 1)..]));
        }

        var ranking = _params.Ranking;
        string before = _data.RankingServerId;
        if (!ranking.IsOfficial || !DrivingStore.ForRankingServer(_data, ranking.ServerId, out var dropped)) return;

        if (dropped.Count > 0)
        {
            Log.Warning("Driving: Driving.Ranking.ServerId changed from {Before} to {ServerId}: dropped {Count} money entries ({Total} yen in all) not acknowledged yet, the ranking server would apply them again under the new ServerId",
                before, ranking.ServerId, dropped.Count, dropped.Sum(m => m.Delta));
        }

        _changedDrivers.UnionWith(_data.Drivers.Keys);
        foreach (var (lapKey, laps) in _data.Laps)
        {
            foreach (string id in laps.Keys) _changedLaps.Add((lapKey, id));
        }
        _dirty = true;
    }

    private void Save()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            _data.PendingDrivers = _changedDrivers.Union(_inFlightDrivers).ToList();
            _data.PendingLaps = _changedLaps.Union(_inFlightLaps).Select(l => $"{l.LapKey}\t{l.Id}").ToList();
            try
            {
                DrivingStore.Save(_path, _data);
                _dirty = false;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Driving: could not write {Path}", _path);
            }
        }
    }

    private void OnClientConnected(ACTcpClient client, EventArgs args)
    {
        client.FirstUpdateSent += OnFirstUpdateSent;
        client.Collision += OnCollision;
        client.LapCompleted += OnLapCompleted;
    }

    private void OnClientDisconnected(ACTcpClient client, EventArgs args)
    {
        client.FirstUpdateSent -= OnFirstUpdateSent;
        client.Collision -= OnCollision;
        client.LapCompleted -= OnLapCompleted;
        lock (_lock)
        {
            _samples.Remove(client.EntryCar);
            _welcomeDue.Remove(client);
            _welcomed.Remove(client);
            foreach (var key in _lastContact.Keys)
            {
                if (key.Guid == client.Guid) _lastContact.Remove(key);
            }
            if (_data.Drivers.TryGetValue(Key(client.Guid), out var r))
            {
                r.LastSeenAt = UnixNow;
                _dirty = true;
            }
            _entitlements.Seen(Key(client.Guid), UnixNow);
        }
    }

    /// <summary>The central wallet's answers stay while their drivers are here and EntitlementCache.KeepMilliseconds after they left</summary>
    private void EvictEntitlements()
    {
        long now = UnixNow;
        lock (_lock)
        {
            foreach (var car in _entryCarManager.EntryCars)
            {
                if (car.Client is { } client) _entitlements.Seen(Key(client.Guid), now);
            }
            _entitlements.Evict(now);
        }
    }

    private static string Key(ulong guid) => guid.ToString();

    /// <summary>Official servers: a change of the driver's money also goes to the central wallet with the next report. Call with the lock held</summary>
    private void ToWallet(string key, long delta, string reason)
    {
        if (!Official || delta == 0) return;
        _money.Add(key, delta, reason);
        _dirty = true;
    }

    /// <summary>The player's record, made on the first visit; the name follows the last one used. Call with the lock held</summary>
    private DriverRecord Record(ACTcpClient client)
    {
        string key = Key(client.Guid);
        if (!_data.Drivers.TryGetValue(key, out var r))
        {
            r = new DriverRecord { FirstSeenAt = UnixNow };
            _data.Drivers.Add(key, r);
        }

        if (!string.IsNullOrEmpty(client.Name) && r.Name != client.Name) r.Name = client.Name;
        r.LastSeenAt = UnixNow;
        _dirty = true;
        _changedDrivers.Add(key);
        return r;
    }

    private void OnFirstUpdateSent(ACTcpClient client, EventArgs args)
    {
        lock (_lock)
        {
            var r = Record(client);
            _licenses[client.Guid] = DrivingRules.License(r, UnixNow, _params);
            // The HUD shows the same: wait for its hello before writing to the chat (not without CSP: no script there)
            if (Hud.Available && !Hud.IsActive(client) && client.CSPVersion != null)
            {
                _welcomeDue[client] = _sessionManager.ServerTimeMilliseconds + WelcomeWaitMilliseconds;
                return;
            }
        }

        if (!Hud.IsActive(client)) SendWelcome(client);
        else SendStatus(client, true);
    }

    private void SendWelcome(ACTcpClient client)
    {
        string message;
        lock (_lock)
        {
            if (!client.IsConnected || !_welcomed.Add(client)) return;
            _welcomeDue.Remove(client);
            var r = Record(client);
            message = Messages.Welcome(r, DrivingRules.License(r, UnixNow, _params));
            if (client.EntryCar.IsPoliceSlot) message += " / " + Messages.PoliceWelcome();
        }

        Send(client.EntryCar, message);
    }

    private void OnHudReady(ACTcpClient client)
    {
        lock (_lock) _welcomeDue.Remove(client);
        SendStatus(client, true);
    }

    /// <summary>The HUD said hello and then failed: the welcome it took over goes to the chat after all</summary>
    private void OnHudFailed(ACTcpClient client)
    {
        if (client.HasSentFirstUpdate) SendWelcome(client);
    }

    /// <summary>The HUD's status bar of the player, if it changed (at most twice a second)</summary>
    private void SendStatus(ACTcpClient client, bool force = false)
    {
        if (!Hud.IsActive(client)) return;
        HudStatusPacket status;
        lock (_lock)
        {
            long now = UnixNow;
            var r = _data.Drivers.TryGetValue(Key(client.Guid), out var found) ? found : new DriverRecord();
            status = HudPackets.Status(r, DrivingRules.License(r, now, _params), _params, client.EntryCar.IsPoliceSlot, now,
                TierRules.Name(_params.Tiers, client.EntryCar.Tier));
        }

        Hud.SendStatus(client, status, _sessionManager.ServerTimeMilliseconds, force);
    }

    /// <summary>
    /// A contact with a car (walls are touched too often on a highway and don't count). Only the car that caused it
    /// is charged (DrivingRules.Fault): the striker in full, both halves when it can't be told, nobody for being hit.
    /// A report only ever charges the player who sent it: a made-up report can't cost anyone else anything. Between
    /// two players, both clients report the contact and each one is charged from its own report.
    /// </summary>
    private void OnCollision(ACTcpClient client, CollisionEventArgs args)
    {
        if (args.TargetCar is not { } target || args.Speed < _params.ContactMinSpeedKph) return;

        var car = client.EntryCar;
        Vector3 otherPosition, otherVelocity;
        bool otherIsPolice;
        Braking otherBraking;
        ACTcpClient? otherClient = null;
        if (target.AiControlled)
        {
            var (ai, distanceSquared) = target.GetClosestAiState(car.Status.Position);
            if (ai == null || distanceSquared > 25 * 25) return;
            otherPosition = ai.Status.Position;
            otherVelocity = ai.Status.Velocity;
            otherIsPolice = ai.DriverType == AiDriverType.Police;
            otherBraking = ai.IsBrakeChecking ? Braking.BrakeCheck : -ai.Acceleration >= _params.HardBrakingMs2 ? Braking.Hard : Braking.None;
        }
        else
        {
            if (target.Client is not { HasSentFirstUpdate: true } targetClient) return;
            // The cars must be close by the server's positions too (a lagging or made-up report is ignored)
            if (Vector3.DistanceSquared(car.Status.Position, target.Status.Position) > MaxContactDistanceMeters * MaxContactDistanceMeters) return;
            otherClient = targetClient;
            otherPosition = target.Status.Position;
            otherVelocity = target.Status.Velocity;
            otherIsPolice = target.IsPoliceSlot;
            otherBraking = PlayerBraking(target);
        }

        var fault = DrivingRules.Fault(car.Status.Position, car.Status.Velocity, otherPosition, otherVelocity, RoadForward(car.Status.Position),
            braking: PlayerBraking(car), otherBraking: otherBraking);
        Charge(client, target.SessionId, fault, args.Speed, otherClient != null, otherIsPolice);
    }

    /// <summary>A player braking harder than HardBrakingMs2 in the last samples (a brake check can't be told from an emergency)</summary>
    private Braking PlayerBraking(EntryCar car)
    {
        lock (_lock)
        {
            return _samples.TryGetValue(car, out var sample) && sample.Deceleration >= _params.HardBrakingMs2 ? Braking.Hard : Braking.None;
        }
    }

    /// <summary>Direction of the AI spline nearest to the position, null without AI or off the road</summary>
    private Vector2? RoadForward(Vector3 position)
    {
        if (_spline == null) return null;
        var (pointId, distanceSquared) = _spline.WorldToSpline(position);
        if (pointId < 0 || distanceSquared > 15 * 15) return null;
        var forward = _spline.Operations.GetForwardVector(pointId);
        return new Vector2(forward.X, forward.Z);
    }

    private void Charge(ACTcpClient client, byte otherSessionId, ContactFault fault, float speedKph, bool withPlayer, bool otherIsPolice)
    {
        long now = UnixNow;
        lock (_lock)
        {
            var key = (client.Guid, otherSessionId);
            if (_lastContact.TryGetValue(key, out long charged) && now - charged < ContactDedupeMilliseconds) return;
            _lastContact[key] = now;
        }

        if (fault == ContactFault.Struck) return;

        // Police players lose their powers only for hitting someone themselves
        if (client.EntryCar.IsPoliceSlot)
        {
            if (fault == ContactFault.Striker) PoliceContact(client);
            return;
        }

        bool ram = otherIsPolice && fault == ContactFault.Striker;
        int penalty = ram ? _params.Police.RamPolicePoints : DrivingRules.ContactPoints(fault, DrivingRules.ContactPenalty(withPlayer, speedKph, _params));
        if (penalty <= 0) return;

        string? message = null;
        HudToastPacket toast;
        LicenseChange change;
        lock (_lock)
        {
            var r = Record(client);
            r.Contacts++;
            // Hitting a player or a police car is a violation (no gold licence for a while); a shared scrape is not
            DrivingRules.Penalize(r, penalty, 0, now, fault == ContactFault.Striker && (withPlayer || otherIsPolice), _params);
            if (ram || !_lastContactMessage.TryGetValue(client.Guid, out long last) || now - last >= ContactMessageMilliseconds)
            {
                _lastContactMessage[client.Guid] = now;
                message = ram ? Messages.RamPolice(penalty, r.Points) : Messages.Contact(penalty, r.Points);
            }
            change = UpdateLicense(client.Guid, r);
            message = WithLicenseChange(message, change);

            var flags = (withPlayer ? HudToastFlags.Player : HudToastFlags.None) | (otherIsPolice ? HudToastFlags.Police : HudToastFlags.None)
                        | (fault == ContactFault.Shared ? HudToastFlags.Shared : HudToastFlags.None);
            // Every contact charged is shown on the HUD; the chat stays at one message per ContactMessageMilliseconds
            toast = HudPackets.Toast(ram ? HudToastKind.RamPolice : HudToastKind.Contact, penalty, value: r.Points, speedKph: speedKph, other: otherSessionId, flags: flags);
        }

        Notify(client.EntryCar, DrivingNotice.Contact, message, toast, change);
    }

    private void OnLapCompleted(ACTcpClient client, LapCompletedEventArgs args)
    {
        var lap = args.Packet;
        if (lap.Cuts > 0 || lap.LapTime == 0) return;

        string? message = null;
        HudToastPacket? toast = null;
        lock (_lock)
        {
            var r = Record(client);
            string key = DrivingStore.LapKey(_configuration.Server.Track, _configuration.Server.TrackConfig, client.EntryCar.Model);
            if (!_data.Laps.TryGetValue(key, out var laps))
            {
                laps = new Dictionary<string, LapRecord>();
                _data.Laps.Add(key, laps);
            }

            string id = Key(client.Guid);
            if (!laps.TryGetValue(id, out var best) || lap.LapTime < best.Ms)
            {
                laps[id] = new LapRecord { Name = r.Name, Ms = lap.LapTime, At = UnixNow };
                _changedLaps.Add((key, id));
                int rank = 1 + laps.Values.Count(l => l.Ms < lap.LapTime);
                message = Messages.LapBest(lap.LapTime, client.EntryCar.Model, rank);
                toast = HudPackets.Toast(HudToastKind.LapBest, value: lap.LapTime, rank: rank);
            }
        }

        if (message != null) Notify(client.EntryCar, DrivingNotice.LapBest, message, toast);
    }

    private void Tick()
    {
        long now = _sessionManager.ServerTimeMilliseconds;
        foreach (var car in _entryCarManager.EntryCars)
        {
            var client = car.Client;
            if (car.AiControlled || client is not { HasSentFirstUpdate: true }) continue;

            var position = car.Status.Position;
            float speed = car.Status.Velocity.Length();
            string? message = null;
            HudToastPacket? toast = null;
            LicenseChange change = default;
            bool welcome = false;
            lock (_lock)
            {
                if (_samples.TryGetValue(car, out var last))
                {
                    float dt = (now - last.Time) / 1000.0f;
                    float meters = Vector3.Distance(position, last.Position);
                    if (speed * 3.6f >= _params.MinSpeedKph && DrivingRules.IsPlausibleStep(meters, MathF.Max(speed, last.Speed), dt))
                    {
                        var r = Record(client);
                        var earned = DrivingRules.AddDistance(r, meters, _params);
                        long money = (long)earned.Streaks * _params.CleanStreakMoney;
                        ToWallet(Key(client.Guid), earned.Money - money, MoneyReasons.Distance);
                        ToWallet(Key(client.Guid), money, MoneyReasons.Streak);
                        if (earned.Streaks > 0)
                        {
                            int points = earned.Streaks * _params.CleanStreakPoints;
                            float km = _params.CleanStreakKm * earned.Streaks;
                            message = Messages.Streak(km, points, money, r.Points);
                            toast = HudPackets.Toast(HudToastKind.Streak, points, money, value: (long)MathF.Round(km * 10));
                        }
                        change = UpdateLicense(client.Guid, r);
                        message = WithLicenseChange(message, change);
                    }
                }

                float deceleration = 0;
                if (_samples.TryGetValue(car, out var previous) && now - previous.Time is > 200 and < 1500)
                    deceleration = (previous.Speed - speed) / ((now - previous.Time) / 1000.0f);
                _samples[car] = (position, speed, now, deceleration);

                if (_welcomeDue.TryGetValue(client, out long due) && now >= due)
                {
                    _welcomeDue.Remove(client);
                    welcome = !Hud.IsActive(client);
                }
            }

            if (welcome) SendWelcome(client);
            if (message != null) Notify(car, DrivingNotice.Streak, message, toast, change);
            SendStatus(client);
        }
    }

    /// <summary>The player's licence colour now, and whether it changed since the last time. Call with the lock held</summary>
    private LicenseChange UpdateLicense(ulong guid, DriverRecord r)
    {
        var license = DrivingRules.License(r, UnixNow, _params);
        bool known = _licenses.TryGetValue(guid, out var previous);
        _licenses[guid] = license;
        return new LicenseChange(known ? previous : license, license, known && previous != license);
    }

    /// <summary>Adds the licence change to a chat message, if the colour changed</summary>
    private string? WithLicenseChange(string? message, LicenseChange change)
    {
        if (!change.Changed) return message;
        string text = Messages.LicenseChanged(change.Now);
        return message == null ? text : $"{message} / {text}";
    }

    /// <summary>Chat or HUD (DrivingHud.Route); a licence change gets its own toast, except on the ticket card that shows it</summary>
    private void Notify(EntryCar car, DrivingNotice notice, string? chat, HudToastPacket? toast, LicenseChange license)
    {
        Hud.Notify(car, notice, chat, toast);
        if (license.Changed && toast?.Kind is not (HudToastKind.Ticket or HudToastKind.Escaped))
            Hud.Notify(car, notice, null, HudPackets.Toast(HudToastKind.License, license: license.Now, licenseBefore: license.Before));
    }

    public void Notify(EntryCar car, DrivingNotice notice, string? chat, HudToastPacket? toast = null) => Hud.Notify(car, notice, chat, toast);

    /// <summary>Player police hit a car: points taken and no police powers for a while (longer when already suspended)</summary>
    private void PoliceContact(ACTcpClient client)
    {
        float minutes;
        lock (_lock)
        {
            var r = Record(client);
            r.Contacts++;
            minutes = DrivingRules.PoliceContact(r, UnixNow, _params);
        }

        Log.Information("Driving: police player {Name} suspended for {Minutes} min after a contact", client.Name, minutes);
        int points = _params.Police.PoliceContactPoints;
        Notify(client.EntryCar, DrivingNotice.PoliceSuspended, Messages.PoliceSuspended(points, minutes),
            HudPackets.Toast(HudToastKind.PoliceSuspended, points, value: (long)MathF.Round(minutes * 10)));
    }

    public bool IsPoliceSuspended(ulong guid)
    {
        lock (_lock)
        {
            return _data.Drivers.TryGetValue(Key(guid), out var r) && UnixNow < r.PoliceSuspendedUntil;
        }
    }

    /// <summary>The slot is open to this player: police slots need a gold licence, classes need to be bought</summary>
    public bool IsSlotOpenFor(EntryCar car, ulong guid) => RefusalReason(car, guid) == null;

    /// <summary>Why the slot is closed to this player, null if it is open</summary>
    public string? RefusalReason(EntryCar car, ulong guid)
    {
        if (!Enabled) return null;
        lock (_lock)
        {
            _data.Drivers.TryGetValue(Key(guid), out var r);
            if (car.IsPoliceSlot)
            {
                var license = r == null ? LicenseColor.Green : DrivingRules.License(r, UnixNow, _params);
                if (license != LicenseColor.Gold) return Messages.PoliceLocked(license, r?.Points ?? 0);
            }

            if (!TierRules.HasAccess(r, _params.Tiers, car.Tier))
            {
                var tier = _params.Tiers[TierRules.Index(_params.Tiers, car.Tier)];
                return Messages.TierLocked(tier.Id, tier.Price, r?.Money ?? 0, inApp: Official);
            }
        }

        return null;
    }

    private string TierListText(DriverRecord? r) =>
        string.Join(" / ", _params.Tiers.Select(t => Messages.TierItem(t.Id, t.Price, TierRules.HasAccess(r, _params.Tiers, t.Id))));

    public string Tiers(ACTcpClient client)
    {
        lock (_lock)
        {
            _data.Drivers.TryGetValue(Key(client.Guid), out var r);
            return Messages.TierList(TierListText(r));
        }
    }

    public string Buy(ACTcpClient client, string id)
    {
        // Official servers: classes are bought with the central wallet, in the app
        if (Official) return Messages.BuyInApp();
        lock (_lock)
        {
            var r = Record(client);
            var result = TierRules.Buy(r, _params.Tiers, id, out var tier);
            if (result == BuyResult.Bought) Log.Information("Driving: {Name} bought class {Tier} for {Price}", client.Name, tier!.Id, tier.Price);
            return result switch
            {
                BuyResult.Bought => Messages.Bought(tier!.Id, tier.Price, r.Money),
                BuyResult.AlreadyOwned => Messages.AlreadyOwned(tier!.Id),
                BuyResult.NotEnoughMoney => Messages.NotEnoughMoney(tier!.Id, tier.Price, r.Money),
                _ => Messages.UnknownTier(TierListText(r))
            };
        }
    }

    public string Stats(ACTcpClient client)
    {
        lock (_lock)
        {
            var r = Record(client);
            return Messages.Stats(r, DrivingRules.License(r, UnixNow, _params));
        }
    }

    /// <summary>Player police gave a ticket: its reward, with the message. <paramref name="driver"/>: session ID, 255 if gone</summary>
    public void RewardPolice(EntryCar police, string driverName, byte driver, bool sameDriverRecently)
    {
        if (police.Client is not { } client) return;
        (int Points, long Money) reward;
        lock (_lock)
        {
            reward = DrivingRules.RewardPolice(Record(client), UnixNow, sameDriverRecently, _params.Police);
            ToWallet(Key(client.Guid), reward.Money, MoneyReasons.Reward);
        }

        Notify(police, DrivingNotice.PoliceTicketDone, Messages.PoliceTicketDone(driverName, reward.Points, reward.Money),
            HudPackets.Toast(HudToastKind.PoliceTicketDone, reward.Points, reward.Money, other: driver));
    }

    /// <summary>
    /// Points and money (Cr) for good manners (thank-you hazards, passing a lane closure slowly), with the toast or the
    /// chat message; <paramref name="chat"/> gets the points the player has then
    /// </summary>
    public void Reward(EntryCar car, int points, long money, DrivingNotice notice, Func<int, string> chat, HudToastPacket toast)
    {
        if (car.Client is not { HasSentFirstUpdate: true } client || (points == 0 && money == 0)) return;
        string? message;
        LicenseChange change;
        lock (_lock)
        {
            var r = Record(client);
            r.Points += points;
            r.Money += money;
            ToWallet(Key(client.Guid), money, MoneyReasons.Reward);
            change = UpdateLicense(client.Guid, r);
            message = WithLicenseChange(chat(r.Points), change);
        }

        Notify(car, notice, message, toast, change);
    }

    public void Send(EntryCar car, string message)
    {
        car.Client?.SendPacket(new ChatMessage { SessionId = 255, Message = message });
    }

    public LicenseColor LicenseOf(ulong guid)
    {
        lock (_lock)
        {
            return _data.Drivers.TryGetValue(Key(guid), out var r) ? DrivingRules.License(r, UnixNow, _params) : LicenseColor.Green;
        }
    }

    /// <summary>Police: the ticket the player can expect now for this speed: points, fine and the licence before and after</summary>
    public (int Points, long Fine, LicenseColor Now, LicenseColor After) PreviewTicket(ulong guid, float speedKph)
    {
        var (points, fine) = DrivingRules.SpeedingTicket(speedKph, _params.Police);
        lock (_lock)
        {
            long now = UnixNow;
            var r = _data.Drivers.TryGetValue(Key(guid), out var found) ? found : new DriverRecord();
            return (points, fine, DrivingRules.License(r, now, _params), DrivingRules.LicenseAfterViolation(r, points, now, _params));
        }
    }

    /// <summary>Police: a speeding ticket, with the chat message or the ticket card</summary>
    public void Ticket(EntryCar car, float speedKph)
    {
        if (car.Client is not { } client) return;
        var (points, fine) = DrivingRules.SpeedingTicket(speedKph, _params.Police);
        string message;
        LicenseChange change;
        lock (_lock)
        {
            var r = Record(client);
            r.Tickets++;
            DrivingRules.Penalize(r, points, fine, UnixNow, true, _params);
            ToWallet(Key(client.Guid), -fine, MoneyReasons.Ticket);
            change = UpdateLicense(client.Guid, r);
            message = WithLicenseChange(Messages.Ticket(speedKph, _params.Police.SpeedCapKph, points, fine, r.Points), change)!;
        }

        Notify(car, DrivingNotice.Ticket, message, HudPackets.Toast(HudToastKind.Ticket, points, fine, value: (long)MathF.Round(_params.Police.SpeedCapKph),
            speedKph: speedKph, license: change.Now, licenseBefore: change.Before), change);
    }

    /// <summary>Police: the player left the server after the stop request; the ticket counts all the same (no message)</summary>
    public void TicketOffline(ulong guid, float speedKph)
    {
        var (points, fine) = DrivingRules.SpeedingTicket(speedKph, _params.Police);
        lock (_lock)
        {
            if (!_data.Drivers.TryGetValue(Key(guid), out var r)) return;
            r.Tickets++;
            DrivingRules.Penalize(r, points, fine, UnixNow, true, _params);
            ToWallet(Key(guid), -fine, MoneyReasons.Ticket);
            _dirty = true;
            _changedDrivers.Add(Key(guid));
        }
    }

    /// <summary>Police: the player did not stop</summary>
    public void Escape(EntryCar car)
    {
        if (car.Client is not { } client) return;
        var p = _params.Police;
        string message;
        LicenseChange change;
        lock (_lock)
        {
            var r = Record(client);
            r.Escapes++;
            DrivingRules.Penalize(r, p.EscapePoints, p.EscapeFine, UnixNow, true, _params);
            ToWallet(Key(client.Guid), -p.EscapeFine, MoneyReasons.Escape);
            change = UpdateLicense(client.Guid, r);
            message = WithLicenseChange(Messages.Escaped(p.EscapePoints, p.EscapeFine, r.Points), change)!;
        }

        Notify(car, DrivingNotice.Escaped, message, HudPackets.Toast(HudToastKind.Escaped, p.EscapePoints, p.EscapeFine,
            license: change.Now, licenseBefore: change.Before), change);
    }

    /// <summary>
    /// Drivers and best laps changed since the last call, at most <paramref name="maxItems"/> of them, and money entries
    /// not sent, at most <paramref name="maxItems"/> too (the ranking server takes reports up to 512 KB; the rest stays
    /// queued for the next report). Null if nothing changed
    /// </summary>
    public (RankingReport Report, string[] Drivers, (string, string)[] Laps, string[] Money)? TakeRankingChanges(string salt, int maxItems = int.MaxValue)
    {
        lock (_lock)
        {
            long now = UnixNow;
            // A licence also turns gold with time alone (GoldCleanDays), without any change to the record
            foreach (var (key, r) in _data.Drivers)
            {
                if (r.ReportedLicense.Length > 0 && r.ReportedLicense != LicenseName(r, now)) _changedDrivers.Add(key);
            }

            if (_changedDrivers.Count == 0 && _changedLaps.Count == 0 && _money.Queued == 0) return null;

            var drivers = _changedDrivers.Take(maxItems).ToArray();
            var laps = _changedLaps.Take(Math.Max(0, maxItems - drivers.Length)).ToArray();
            var report = new RankingReport();
            foreach (string key in drivers)
            {
                if (!_data.Drivers.TryGetValue(key, out var r) || !ulong.TryParse(key, out ulong guid)) continue;
                string license = LicenseName(r, now);
                r.ReportedLicense = license;
                report.Drivers.Add(new RankingDriver
                {
                    Id = RankingProtocol.DriverId(salt, guid), Name = r.Name, Points = r.Points, Km = Math.Round(r.Km, 2),
                    License = license, Tickets = r.Tickets, Escapes = r.Escapes, LastSeenAt = r.LastSeenAt
                });
            }

            foreach (var (lapKey, id) in laps)
            {
                if (!_data.Laps.TryGetValue(lapKey, out var best) || !best.TryGetValue(id, out var lap) || !ulong.TryParse(id, out ulong guid)) continue;
                var parts = lapKey.Split('|');
                report.Laps.Add(new RankingLap
                {
                    Id = RankingProtocol.DriverId(salt, guid), Name = lap.Name, Track = parts[0], Layout = parts.Length > 1 ? parts[1] : "",
                    Car = parts.Length > 2 ? parts[2] : "", Ms = lap.Ms, At = lap.At
                });
            }

            // Sent from now on: never changed again, so a resend (also after a restart) is the same entry
            var money = _money.Take(maxItems, now);
            if (money.Length > 0)
            {
                report.Money = new List<RankingMoney>();
                foreach (var m in money)
                {
                    if (!ulong.TryParse(m.Driver, out ulong guid)) continue;
                    report.Money.Add(new RankingMoney { Id = RankingProtocol.DriverId(salt, guid), Delta = m.Delta, Reason = m.Reason, Tx = m.Tx });
                }
            }

            _inFlightDrivers.UnionWith(drivers);
            _inFlightLaps.UnionWith(laps);
            _changedDrivers.ExceptWith(drivers);
            _changedLaps.ExceptWith(laps);
            return (report, drivers, laps, money.Select(m => m.Tx).ToArray());
        }
    }

    private string LicenseName(DriverRecord r, long now) => DrivingRules.License(r, now, _params).ToString().ToLowerInvariant();

    /// <summary>The report did not reach the ranking server: send these again next time (money entries as they were)</summary>
    public void RestoreRankingChanges(string[] drivers, (string, string)[] laps, string[] money)
    {
        lock (_lock)
        {
            _changedDrivers.UnionWith(drivers);
            _changedLaps.UnionWith(laps);
            _inFlightDrivers.ExceptWith(drivers);
            _inFlightLaps.ExceptWith(laps);
            _money.Restore(money);
            _dirty = true;
        }
    }

    /// <summary>
    /// The ranking server took the report: these are no longer pending (changes made since stay queued).
    /// <paramref name="moneyTaken"/> false: a ranking server that does not take money entries yet, they stay pending as they were
    /// </summary>
    public void AcknowledgeRankingChanges(string[] drivers, (string, string)[] laps, string[] money, bool moneyTaken = true)
    {
        lock (_lock)
        {
            _inFlightDrivers.ExceptWith(drivers);
            _inFlightLaps.ExceptWith(laps);
            if (moneyTaken) _entitlements.Acknowledged(_money.Acknowledge(money));
            else _money.Restore(money);
            _dirty = true;
        }
    }

    /// <summary>The central wallet answered for this driver within the last minute</summary>
    public bool HasFreshEntitlements(ulong guid, long now)
    {
        lock (_lock) return _entitlements.IsFresh(Key(guid), now);
    }

    /// <summary>
    /// Official servers, at join: the driver's classes and money from the central wallet; money is the wallet's plus the
    /// money entries its answer can't have (never sent, or sent after it). An entry sent before the answer and not
    /// acknowledged yet may already be in it: left out (the money shown may miss it until the next answer), and the
    /// answer is asked again at the next join. <paramref name="answer"/> null (not asked again, or no answer): the last
    /// answer known, else the local record stays as it is
    /// </summary>
    public void ApplyEntitlements(ulong guid, string name, Entitlement? answer, long now)
    {
        lock (_lock)
        {
            string key = Key(guid);
            if (answer != null) _entitlements.Set(key, answer, now);
            else _entitlements.Seen(key, now);
            var wallet = _entitlements.Get(key);
            if (wallet == null) return;

            long notIn = _money.NotIn(key, _entitlements.AnsweredAt(key), out bool unsure);
            if (unsure) _entitlements.Unsure(key);
            if (!_data.Drivers.TryGetValue(key, out var r))
            {
                // A first visit with nothing in the wallet needs no record (none means no classes and no money)
                if (wallet.Tiers.Count == 0 && wallet.Money + notIn == 0) return;
                r = new DriverRecord { Name = name, FirstSeenAt = now, LastSeenAt = now };
                _data.Drivers.Add(key, r);
            }

            OnlineWallet.Apply(r, wallet, notIn);
            _dirty = true;
        }
    }

    /// <summary>The slot's class is not bought by this player (official servers: the classes of the central wallet's last answer)</summary>
    public bool IsClassLocked(EntryCar car, ulong guid)
    {
        if (!Enabled) return false;
        lock (_lock)
        {
            _data.Drivers.TryGetValue(Key(guid), out var r);
            return !TierRules.HasAccess(r, _params.Tiers, car.Tier);
        }
    }

    public IReadOnlyList<DriverRow> TopDrivers(int limit)
    {
        lock (_lock)
        {
            long now = UnixNow;
            return _data.Drivers.Values
                .Where(r => r.Km > 0)
                .OrderByDescending(r => r.Points).ThenByDescending(r => r.Km)
                .Take(Math.Clamp(limit, 1, 500))
                .Select((r, i) => new DriverRow(i + 1, r.Name, r.Points, DrivingRules.License(r, now, _params).ToString().ToLowerInvariant(), Math.Round(r.Km, 1)))
                .ToList();
        }
    }

    public IReadOnlyList<LapTable> Laps(int limit)
    {
        lock (_lock)
        {
            return _data.Laps
                .OrderBy(t => t.Key, StringComparer.Ordinal)
                .Select(t =>
                {
                    var parts = t.Key.Split('|');
                    var rows = t.Value.Values.OrderBy(l => l.Ms).Take(Math.Clamp(limit, 1, 500))
                        .Select((l, i) => new LapRow(i + 1, l.Name, l.Ms, DrivingRules.FormatLap(l.Ms))).ToList();
                    return new LapTable(parts[0], parts.Length > 1 ? parts[1] : "", parts.Length > 2 ? parts[2] : "", rows);
                })
                .ToList();
        }
    }
}
