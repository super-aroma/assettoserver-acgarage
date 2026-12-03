using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>What the relay fetches: an owner's station (or test stream) or an address a player added</summary>
public sealed record NaviRadioSource(string Key, Uri Address, string Label, bool Owner);

/// <summary>Whole frames of audio for a listener</summary>
public sealed record NaviRadioChunk(byte[] Data, double Seconds, NaviRadioCodec Codec);

/// <summary>An owner's station or test stream and whether the relay offers it (its id is its place in the list)</summary>
public sealed record NaviRadioOwnerStation(int Id, NaviRadioStation Station, bool TestStream, bool Relayed);

/// <summary>Timing of the relay, shorter in tests</summary>
internal sealed class NaviRadioTiming
{
    /// <summary>How long an upstream keeps running after its last listener left</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Waits between playlist loads are this part of what the playlist asks for</summary>
    public double ReloadScale { get; init; } = 1;
    /// <summary>A new upstream starts this much audio before the live edge (at least two target durations); new listeners get as much at once</summary>
    public double LeadSeconds { get; init; } = 10;
    /// <summary>How long a refusal of a station (encrypted, private address, ...) is answered without asking the station again</summary>
    public TimeSpan RefusalMemory { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// ACGarage (Navi radio relay): the game's media player can't play HLS (an .m3u8 playlist of segments), so the server
/// fetches such a station and hands the players' games one continuous stream: the station's AAC as ADTS frames, or
/// MP3 made by ffmpeg. One upstream per station for all its listeners; it stops a little after the last one left
/// (<see cref="NaviRadioTiming.Linger"/>), and a new listener starts at the live edge. Which addresses it fetches is
/// the owner's choice (<see cref="NaviParams.RadioRelay"/>); the addresses are checked by
/// <see cref="NaviRadioAddressPolicy"/>. Encrypted HLS and DRM are refused, never decrypted.
/// </summary>
public sealed class NaviRadioRelay : IDisposable
{
    /// <summary>Longest address of a player's station the relay takes</summary>
    public const int MaxAddressLength = 2048;

    private readonly NaviParams _params;
    private readonly object _gate = new();
    private readonly Dictionary<string, NaviRadioSession> _sessions = new();
    private readonly List<NaviRadioListener> _listeners = [];
    private readonly Dictionary<string, (NaviRadioException Refusal, long Until)> _refusals = new();
    private readonly Dictionary<string, long> _logged = new();
    private readonly Dictionary<NaviRadioStation, NaviRadioOwnerStation> _byStation = new(ReferenceEqualityComparer.Instance);
    private readonly Lazy<bool> _mp3;
    private long _order;
    private bool _disposed;

    public NaviRadioRelay(NaviParams parameters, Func<IEnumerable<IPAddress>>? ownAddresses = null) : this(parameters, ownAddresses, null)
    {
    }

    /// <param name="treatAsPublic">For tests: addresses taken for public ones (the test servers are on loopback)</param>
    internal NaviRadioRelay(NaviParams parameters, Func<IEnumerable<IPAddress>>? ownAddresses, Func<IPAddress, bool>? treatAsPublic)
    {
        _params = parameters;
        Program = NaviMp3Encoder.Program(parameters.RadioRelayFfmpeg);
        _mp3 = new Lazy<bool>(() => Mode != NaviRadioRelayMode.Off && NaviMp3Encoder.IsAvailable(Program));
        ownAddresses ??= NaviRadioAddressPolicy.InterfaceAddresses;
        OwnerFetcher = new NaviRadioFetcher(new NaviRadioAddressPolicy(parameters.RadioRelayDenyHosts, parameters.RadioRelayLocalStations, ownAddresses) { TreatAsPublic = treatAsPublic });
        PlayerFetcher = new NaviRadioFetcher(new NaviRadioAddressPolicy(parameters.RadioRelayDenyHosts, false, ownAddresses) { TreatAsPublic = treatAsPublic });

        // The list the players get in the info: the owner's stations (or the built-in ones), then the test streams
        var stations = parameters.RadioStations.Exists(s => !string.IsNullOrWhiteSpace(s.Url)) ? parameters.RadioStations : [..NaviJson.DefaultStations];
        var owner = new List<NaviRadioOwnerStation>();
        foreach (var (station, test) in stations.Select(s => (s, false)).Concat(parameters.TestStreams.Select(s => (s, true))))
        {
            if (string.IsNullOrWhiteSpace(station.Url)) continue;
            bool relayed = Mode != NaviRadioRelayMode.Off && (station.Hls || LooksLikeHls(station.Url)) && Uri.TryCreate(station.Url.Trim(), UriKind.Absolute, out var uri)
                           && OwnerFetcher.Policy.Check(uri) == null;
            var entry = new NaviRadioOwnerStation(owner.Count, station, test, relayed);
            owner.Add(entry);
            _byStation.TryAdd(station, entry);
        }

        OwnerStations = owner;
    }

    public NaviRadioRelayMode Mode => _params.Enabled && _params.Radio ? _params.RadioRelay : NaviRadioRelayMode.Off;
    public string Program { get; }
    public IReadOnlyList<NaviRadioOwnerStation> OwnerStations { get; }
    internal NaviRadioFetcher OwnerFetcher { get; }
    internal NaviRadioFetcher PlayerFetcher { get; }
    internal NaviRadioTiming Timing { get; init; } = new();
    /// <summary>Players' own addresses (RadioRelay: Any): a few at once, then one every few seconds</summary>
    public NaviRateLimiter PlayerLimiter { get; } = new(burst: 4, refillMilliseconds: 5000);

    /// <summary>MP3 can be made here (ffmpeg with libmp3lame)</summary>
    public bool CanMp3 => _mp3.Value;

    /// <summary>What this server hands on: "aac" always (with the relay on), "mp3" with ffmpeg</summary>
    public IReadOnlyList<string> Formats => Mode == NaviRadioRelayMode.Off ? [] : CanMp3 ? ["aac", "mp3"] : ["aac"];

    /// <summary>What the script asks for unless told otherwise: the owner's choice, AAC when MP3 can't be made</summary>
    public NaviRadioRelayFormat DefaultFormat => _params.RadioRelayFormat == NaviRadioRelayFormat.Mp3 && CanMp3 ? NaviRadioRelayFormat.Mp3 : NaviRadioRelayFormat.Aac;

    public static string FormatName(NaviRadioRelayFormat format) => format == NaviRadioRelayFormat.Mp3 ? "mp3" : "aac";

    /// <summary>The relay id of an owner's station or test stream, null when it isn't relayed</summary>
    public int? RelayId(NaviRadioStation station) => _byStation.TryGetValue(station, out var entry) && entry.Relayed ? entry.Id : null;

    /// <summary>An address whose path ends in .m3u8 (or .m3u8 then a query)</summary>
    public static bool LooksLikeHls(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    /// <summary>The upstreams running now</summary>
    public int ActiveStations
    {
        get
        {
            lock (_gate) return _sessions.Count;
        }
    }

    /// <summary>How many upstreams were started, for tests</summary>
    public int UpstreamStarts { get; private set; }

    internal NaviRadioSession? Session(string key)
    {
        lock (_gate) return _sessions.GetValueOrDefault(key);
    }

    /// <summary>The source of an owner's station by id, null when there is none or it isn't relayed</summary>
    public NaviRadioSource? OwnerSource(int id)
    {
        if (Mode == NaviRadioRelayMode.Off || id < 0 || id >= OwnerStations.Count || !OwnerStations[id].Relayed) return null;
        var station = OwnerStations[id].Station;
        var uri = new Uri(station.Url.Trim());
        string name = string.IsNullOrWhiteSpace(station.Name) ? uri.IdnHost : station.Name;
        return new NaviRadioSource("o:" + uri.AbsoluteUri, uri, $"'{name}' ({uri.IdnHost})", true);
    }

    /// <summary>The source of an address a player added (RadioRelay: Any); an owner's station when it is one of them</summary>
    public NaviRadioSource PlayerSource(string? url)
    {
        if (Mode != NaviRadioRelayMode.Any) throw new NaviRadioException(NaviRadioProblem.Denied, "this server relays its own stations only (RadioRelay)");
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxAddressLength || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new NaviRadioException(NaviRadioProblem.Denied, "not an address");
        if (PlayerFetcher.Policy.Check(uri) is { } refused) throw refused;
        foreach (var station in OwnerStations)
        {
            if (station.Relayed && Uri.TryCreate(station.Station.Url.Trim(), UriKind.Absolute, out var own) && own.AbsoluteUri == uri.AbsoluteUri) return OwnerSource(station.Id)!;
        }

        return new NaviRadioSource("p:" + uri.AbsoluteUri, uri, $"a player's station ({uri.IdnHost})", false);
    }

    /// <summary>
    /// A listener for <paramref name="player"/>: the upstream of the source is started unless it runs already. A
    /// player's oldest listener ends when the player has as many as allowed.
    /// </summary>
    public NaviRadioListener Join(int player, NaviRadioSource source, NaviRadioRelayFormat format)
    {
        if (format == NaviRadioRelayFormat.Mp3 && !CanMp3) throw new NaviRadioException(NaviRadioProblem.Unsupported, "this server has no ffmpeg for MP3");
        NaviRadioListener listener;
        NaviRadioSession? started = null;
        var ended = new List<NaviRadioListener>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long now = Environment.TickCount64;
            if (_refusals.TryGetValue(source.Key, out var refusal))
            {
                if (refusal.Until > now) throw refusal.Refusal;
                _refusals.Remove(source.Key);
            }

            if (!_sessions.TryGetValue(source.Key, out var session))
            {
                if (_sessions.Count >= _params.RadioRelayMaxStations)
                {
                    LogOnce("busy", "Navi radio relay: {Label} not started, the relay fetches {Max} stations already (RadioRelayMaxStations)", source.Label, _params.RadioRelayMaxStations);
                    throw new NaviRadioException(NaviRadioProblem.Busy, $"the relay fetches {_params.RadioRelayMaxStations} stations already");
                }

                session = new NaviRadioSession(this, source, source.Owner ? OwnerFetcher : PlayerFetcher, _params.RadioRelayMp3Kbps);
                _sessions[source.Key] = session;
                UpstreamStarts++;
                started = session;
            }

            var mine = _listeners.Where(l => l.Player == player).OrderBy(l => l.Order).ToList();
            for (int i = 0; i <= mine.Count - _params.RadioRelayMaxListenersPerPlayer; i++)
            {
                _listeners.Remove(mine[i]);
                ended.Add(mine[i]);
            }

            listener = new NaviRadioListener(this, session, player, format, ++_order);
            _listeners.Add(listener);
            session.LingerGeneration++;
            session.Add(listener);
        }

        foreach (var old in ended) old.End(new NaviRadioException(NaviRadioProblem.Busy, "the player started another stream"));
        if (started != null)
        {
            Log.Information("Navi radio relay: {Label} started", source.Label);
            started.Start();
        }

        return listener;
    }

    internal void Leave(NaviRadioListener listener)
    {
        var session = listener.Session;
        long generation;
        lock (_gate)
        {
            _listeners.Remove(listener);
            if (session.Remove(listener) > 0 || !_sessions.TryGetValue(session.Source.Key, out var current) || current != session) return;
            generation = ++session.LingerGeneration;
        }

        _ = LingerAsync(session, generation);
    }

    private async Task LingerAsync(NaviRadioSession session, long generation)
    {
        await Task.Delay(Timing.Linger);
        lock (_gate)
        {
            if (session.LingerGeneration != generation || session.ListenerCount > 0 || !_sessions.TryGetValue(session.Source.Key, out var current) || current != session) return;
            _sessions.Remove(session.Source.Key);
        }

        Log.Information("Navi radio relay: {Label} stopped, nobody listens", session.Source.Label);
        await session.StopAsync();
    }

    /// <summary>The upstream ended by itself: failed, refused, or the playlist came to its end</summary>
    internal void Ended(NaviRadioSession session, NaviRadioException? failure)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(session.Source.Key, out var current) && current == session) _sessions.Remove(session.Source.Key);
            if (failure is { IsRefusal: true }) _refusals[session.Source.Key] = (failure, Environment.TickCount64 + (long)Timing.RefusalMemory.TotalMilliseconds);
        }

        if (failure == null)
            Log.Information("Navi radio relay: {Label} came to its end", session.Source.Label);
        else if (failure.IsRefusal)
            LogOnce(session.Source.Key + failure.Problem, "Navi radio relay: {Label} refused: {Reason}", session.Source.Label, failure.Message);
        else
            LogOnce(session.Source.Key + failure.Problem, "Navi radio relay: {Label} failed: {Reason}", session.Source.Label, failure.Message);
    }

    /// <summary>A refusal before anything was fetched (a host of the deny list, a mode that doesn't allow the address, ...)</summary>
    public void LogRefusal(string label, NaviRadioException refusal) =>
        LogOnce(label + refusal.Problem, "Navi radio relay: {Label} refused: {Reason}", label, refusal.Message);

    /// <summary>A warning once in 10 minutes for the same thing: the game may ask again and again</summary>
    private void LogOnce(string key, string template, params object[] values)
    {
        long now = Environment.TickCount64;
        lock (_logged)
        {
            if (_logged.TryGetValue(key, out long at) && now - at < 600_000) return;
            if (_logged.Count > 1000) _logged.Clear();
            _logged[key] = now;
        }

        Log.Warning(template, values);
    }

    /// <summary>A player who left: their streams end</summary>
    public void Forget(int player)
    {
        PlayerLimiter.Forget(player);
        List<NaviRadioListener> theirs;
        lock (_gate) theirs = _listeners.Where(l => l.Player == player).ToList();
        foreach (var listener in theirs) listener.End(new NaviRadioException(NaviRadioProblem.Denied, "the player left the server"));
    }

    public void Dispose()
    {
        List<NaviRadioSession> sessions;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }

        foreach (var session in sessions) session.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        OwnerFetcher.Dispose();
        PlayerFetcher.Dispose();
    }
}

/// <summary>
/// One player's stream of a station. The chunks queue up here; a listener more than <see cref="MaxQueuedSeconds"/>
/// behind is ended (its game no longer reads).
/// </summary>
public sealed class NaviRadioListener : IDisposable
{
    public const double MaxQueuedSeconds = 90;

    private readonly NaviRadioRelay _relay;
    private readonly Channel<NaviRadioChunk> _chunks = Channel.CreateUnbounded<NaviRadioChunk>(new UnboundedChannelOptions { SingleReader = true });
    private double _queued;
    private int _left;

    internal NaviRadioListener(NaviRadioRelay relay, NaviRadioSession session, int player, NaviRadioRelayFormat format, long order)
    {
        _relay = relay;
        Session = session;
        Player = player;
        Format = format;
        Order = order;
    }

    internal NaviRadioSession Session { get; }
    public int Player { get; }
    public NaviRadioRelayFormat Format { get; }
    internal long Order { get; }

    /// <summary>Hands a chunk on; false (and the listener ends) when it is too far behind</summary>
    internal bool Offer(NaviRadioChunk chunk)
    {
        double queued;
        lock (_chunks) queued = _queued += chunk.Seconds;
        if (queued > MaxQueuedSeconds)
        {
            End(new NaviRadioException(NaviRadioProblem.Upstream, "the listener doesn't read"));
            return false;
        }

        return _chunks.Writer.TryWrite(chunk);
    }

    internal void End(Exception? reason = null) => _chunks.Writer.TryComplete(reason);

    /// <summary>
    /// The next chunk, null at the end of the stream; the station's failure as a <see cref="NaviRadioException"/>.
    /// With <paramref name="timeout"/>: an <see cref="NaviRadioProblem.Upstream"/> failure when nothing comes in time.
    /// </summary>
    public async ValueTask<NaviRadioChunk?> NextAsync(TimeSpan? timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout is { } t) deadline.CancelAfter(t);
        try
        {
            if (!await _chunks.Reader.WaitToReadAsync(deadline.Token)) return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NaviRadioException(NaviRadioProblem.Upstream, $"no audio from the station within {timeout?.TotalSeconds:0} s");
        }
        catch (ChannelClosedException ex) when (ex.InnerException is NaviRadioException inner)
        {
            throw inner;
        }

        if (!_chunks.Reader.TryRead(out var chunk)) return await NextAsync(timeout, token);
        lock (_chunks) _queued -= chunk.Seconds;
        return chunk;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _left, 1) == 1) return;
        End();
        _relay.Leave(this);
    }
}
