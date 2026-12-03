using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Shared;
using Serilog;

namespace AssettoServer.Server.Driving;

/// <summary>What a Driving message is about: decides between the chat and the HUD</summary>
public enum DrivingNotice
{
    Welcome,
    Streak,
    Contact,
    LapBest,
    StopRequest,
    MoveOver,
    StopConfirmed,
    Ticket,
    Escaped,
    PoliceSuspended,
    PoliceRequested,
    PoliceTargetStopped,
    PoliceTicketDone,
    PoliceEscaped,
    Flagged,
    /// <summary>The police car can't come (or is gone): the stop is cancelled, no ticket</summary>
    StopCancelled,
    /// <summary>Thank-you hazards: the player thanked a car</summary>
    Courtesy,
    /// <summary>Thank-you hazards: a player (or an AI car) thanked this player</summary>
    CourtesyThanked,
    /// <summary>A lane closure ahead</summary>
    ClosureAhead,
    /// <summary>Passed a lane closure slowly and without a contact</summary>
    ClosurePassed
}

[Flags]
public enum HudRoute
{
    None = 0,
    Chat = 1,
    Hud = 2
}

/// <summary>
/// ACGarage (Driving.Hud): the in-game HUD drawn by acg_driving.lua (CSP online script). A client gets the HUD's
/// online events once its script said hello; until then, without CSP or when the script failed, the chat messages
/// as before. Needs EnableClientMessages.
/// </summary>
public sealed class DrivingHud
{
    public const string ScriptName = "acg_driving.lua";

    private readonly ConcurrentDictionary<ACTcpClient, HudStatusThrottle> _clients = new();

    public DrivingHud(ACServerConfiguration configuration, CSPServerScriptProvider scriptProvider, CSPClientMessageTypeManager messageTypes, EntryCarManager entryCarManager)
    {
        var driving = configuration.Extra.Driving;
        Available = driving.IsActive && driving.Hud && configuration.Extra.EnableClientMessages;
        if (driving.IsActive && driving.Hud && !configuration.Extra.EnableClientMessages)
            Log.Information("Driving: the HUD needs EnableClientMessages, players get chat messages only");
        if (!Available) return;

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AssettoServer.Server.Driving.acg_driving.lua")!;
        scriptProvider.AddScript(stream, ScriptName, ScriptConfiguration(driving, configuration.Extra.AiParams.RightLaneOffsetKph < 0));
        messageTypes.RegisterOnlineEvent<HudHelloPacket>(OnHello);
        entryCarManager.ClientDisconnected += (client, _) => _clients.TryRemove(client, out HudStatusThrottle? _);
    }

    /// <summary>The script is served to the players</summary>
    public bool Available { get; }

    /// <summary>A client's script said hello: it draws the HUD from now on</summary>
    public event Action<ACTcpClient>? Ready;

    /// <summary>A client's HUD failed after its hello: chat messages again</summary>
    public event Action<ACTcpClient>? Failed;

    /// <summary>Values the script reads with ac.configValues (plain words only: the section is INI)</summary>
    public static Dictionary<string, object> ScriptConfiguration(DrivingParams driving, bool slowSideRight) => new()
    {
        ["language"] = driving.Language == "en" ? "en" : "ja",
        ["slowSide"] = slowSideRight ? "right" : "left"
    };

    public bool IsActive(ACTcpClient? client) => client != null && _clients.ContainsKey(client);

    private void OnHello(ACTcpClient client, HudHelloPacket hello)
    {
        if (hello.State == 0)
        {
            if (_clients.TryRemove(client, out _))
            {
                Log.Information("Driving: HUD of {Name} failed, chat messages again", client.Name);
                Failed?.Invoke(client);
            }
            return;
        }

        // A hello handled after the client left would keep it here for good
        if (!client.IsConnected || client.IsDisconnectRequested) return;
        bool added = _clients.TryAdd(client, new HudStatusThrottle());
        // IsConnected turns false before ClientDisconnected: either that handler or this check removes the entry
        if (!client.IsConnected)
        {
            _clients.TryRemove(client, out _);
            return;
        }
        if (added) Log.Debug("Driving: HUD of {Name} ready (script version {Version})", client.Name, hello.Version);
        Ready?.Invoke(client);
    }

    /// <summary>
    /// Chat for clients without the HUD; the HUD gets the toast (if any). The stop request and its cancellation also go
    /// to the chat of HUD clients: one line, and the player must not miss them even if the HUD can't be seen
    /// </summary>
    public static HudRoute Route(DrivingNotice notice, bool hudActive)
    {
        if (!hudActive) return HudRoute.Chat;
        return notice is DrivingNotice.StopRequest or DrivingNotice.StopCancelled ? HudRoute.Chat | HudRoute.Hud : HudRoute.Hud;
    }

    public void Notify(EntryCar car, DrivingNotice notice, string? chat, HudToastPacket? toast = null)
    {
        if (car.Client is not { } client) return;
        var route = Route(notice, IsActive(client));
        if ((route & HudRoute.Chat) != 0 && !string.IsNullOrEmpty(chat)) client.SendPacket(new ChatMessage { SessionId = 255, Message = chat });
        if ((route & HudRoute.Hud) != 0 && toast != null) client.SendPacket(toast);
    }

    /// <summary>Sends an online event to a HUD client only</summary>
    public bool SendHud<TPacket>(ACTcpClient? client, TPacket packet) where TPacket : OnlineEvent<TPacket>, new()
    {
        if (client == null || !IsActive(client)) return false;
        client.SendPacket(packet);
        return true;
    }

    /// <summary>The status bar, if it changed since the last one (forced: on hello)</summary>
    public void SendStatus(ACTcpClient client, HudStatusPacket status, long now, bool force = false)
    {
        if (!_clients.TryGetValue(client, out var throttle)) return;
        // The Driving update and a hello (network thread) can meet here
        lock (throttle)
        {
            if (force) throttle.Reset();
            if (!throttle.ShouldSend(now, HudStatusKey.Of(status))) return;
        }

        client.SendPacket(status);
    }
}

/// <summary>The status fields that are worth an update (distances to 0.1 km, the suspension to the minute)</summary>
public readonly record struct HudStatusKey(long Money, int Points, int Km10, int CleanKm10, int BonusKm10, int SuspendedMinutes, byte License, HudStatusFlags Flags, byte TicketsToday, byte TicketsLimit, string Tier)
{
    public static HudStatusKey Of(HudStatusPacket s) => new(s.Money, s.Points, (int)MathF.Floor(s.Km * 10), (int)MathF.Floor(s.CleanKm * 10),
        (int)MathF.Round(s.BonusKm * 10), (s.Suspended + 59) / 60, s.License, s.Flags, s.TicketsToday, s.TicketsLimit, s.Tier);
}

/// <summary>Status updates of one client: only on change, at most every <see cref="MinIntervalMilliseconds"/></summary>
public sealed class HudStatusThrottle
{
    // The Driving update runs every 500 ms: some slack for its timing, still at most 2 a second
    public const long MinIntervalMilliseconds = 450;

    private HudStatusKey? _last;
    private long _lastAt = long.MinValue / 2;

    public bool ShouldSend(long now, HudStatusKey key)
    {
        if (_last == key || now - _lastAt < MinIntervalMilliseconds) return false;
        _last = key;
        _lastAt = now;
        return true;
    }

    /// <summary>The next status goes out whatever changed (still not more often)</summary>
    public void Reset() => _last = null;
}

/// <summary>Packet values: clamped into their fields, never wrapped around</summary>
public static class HudEncode
{
    public static ushort U16(double value) => double.IsNaN(value) ? (ushort)0 : (ushort)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, ushort.MaxValue);
    public static byte U8(double value) => double.IsNaN(value) ? (byte)0 : (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, byte.MaxValue);
    public static int I32(long value) => (int)Math.Clamp(value, int.MinValue, int.MaxValue);

    /// <summary>Milliseconds as tenths of a second</summary>
    public static ushort Tenths(long milliseconds) => U16(milliseconds / 100.0);

    public static byte SessionId(EntryCar? car) => car?.SessionId ?? 255;

    /// <summary>Text for a fixed string field: cut to leave room for the terminator, never inside a character</summary>
    public static string Text(string? value, int capacity)
    {
        if (string.IsNullOrEmpty(value)) return "";
        int bytes = 0, end = 0;
        while (end < value.Length)
        {
            int length = char.IsSurrogatePair(value, end) ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(value.AsSpan(end, length));
            if (bytes + size > capacity - 1) break;
            bytes += size;
            end += length;
        }

        return value[..end];
    }
}

/// <summary>Builds the HUD packets from the Driving state (pure, for unit tests)</summary>
public static class HudPackets
{
    /// <param name="tier">Class of the car the player drives (<see cref="TierRules.Name"/>), null if none</param>
    public static HudStatusPacket Status(DriverRecord r, LicenseColor license, DrivingParams p, bool policeSlot, long now, string? tier = null)
    {
        var flags = policeSlot ? HudStatusFlags.PoliceSlot : HudStatusFlags.None;
        if (p.Language == "en") flags |= HudStatusFlags.English;
        if (p.Ranking.IsOfficial) flags |= HudStatusFlags.Official;
        bool today = r.PoliceDay == now / DrivingRules.DayMs;
        return new HudStatusPacket
        {
            Money = r.Money,
            Points = r.Points,
            Km = (float)r.Km,
            CleanKm = (float)Math.Max(0, r.CleanKm),
            BonusKm = Math.Max(0, p.CleanStreakKm),
            Suspended = HudEncode.U16((r.PoliceSuspendedUntil - now) / 1000.0),
            License = (byte)license,
            Flags = flags,
            TicketsToday = HudEncode.U8(today ? r.PoliceDayTickets : 0),
            TicketsLimit = HudEncode.U8(p.Police.PlayerTicketsPerDay),
            Tier = HudEncode.Text(tier, HudStatusPacket.TierCapacity)
        };
    }

    public static HudToastPacket Toast(HudToastKind kind, int points = 0, long money = 0, long value = 0, float speedKph = 0, int rank = 0, byte other = 255,
        HudToastFlags flags = HudToastFlags.None, LicenseColor? license = null, LicenseColor? licenseBefore = null) => new()
    {
        Kind = kind,
        Points = points,
        Money = HudEncode.I32(money),
        Value = HudEncode.I32(value),
        Speed = HudEncode.U16(speedKph),
        Rank = HudEncode.U16(rank),
        Other = other,
        Flags = flags,
        License = (byte)(license ?? LicenseColor.Green),
        LicenseBefore = (byte)(licenseBefore ?? license ?? LicenseColor.Green)
    };

    /// <param name="violationKph">The measured speed (AI police) or the radar's (police players)</param>
    /// <param name="ticket">The ticket to expect: points, fine and the licence before and after</param>
    public static HudStopPacket Stop(PursuitTimeline timeline, long now, PoliceParams p, float violationKph, float distanceMeters, bool slowSideRight, bool policeAhead,
        bool inPlace, bool standing, bool policePlayer, (int Points, long Fine, LicenseColor Now, LicenseColor After) ticket)
    {
        var phase = timeline.Phase switch
        {
            PursuitPhase.Requested => HudStopPhase.Requested,
            PursuitPhase.Stopped => HudStopPhase.Stopped,
            _ => HudStopPhase.None
        };

        var (left, total) = timeline.TimeLeft(now, p);
        var flags = HudStopFlags.None;
        if (slowSideRight) flags |= HudStopFlags.SlowSideRight;
        if (policeAhead) flags |= HudStopFlags.PoliceAhead;
        if (policePlayer) flags |= HudStopFlags.PolicePlayer;
        if (phase == HudStopPhase.Requested && standing) flags |= inPlace ? HudStopFlags.InPlace : HudStopFlags.MoveOver;

        return new HudStopPacket
        {
            Phase = phase,
            Flags = flags,
            TimeLeft = HudEncode.Tenths(left),
            TimeTotal = HudEncode.Tenths(total),
            Hold = phase == HudStopPhase.Stopped ? HudEncode.U8(p.StopConfirmSeconds * 10) : HudEncode.U8(timeline.HoldMilliseconds(now) / 100.0),
            HoldTotal = HudEncode.U8(p.StopConfirmSeconds * 10),
            Speed = HudEncode.U16(violationKph),
            Cap = HudEncode.U16(p.SpeedCapKph),
            Distance = HudEncode.U16(distanceMeters),
            TicketPoints = HudEncode.U16(ticket.Points),
            Fine = HudEncode.I32(ticket.Fine),
            License = (byte)ticket.Now,
            LicenseAfter = (byte)ticket.After
        };
    }

    /// <summary>Hides the banner (the stop ended)</summary>
    public static HudStopPacket StopEnded() => new() { Phase = HudStopPhase.None };
}
