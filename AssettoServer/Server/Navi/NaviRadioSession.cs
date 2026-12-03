using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi radio relay): the upstream of one station. Finds the audio in the master playlist, follows the
/// media playlist as it is updated (by media sequence numbers: no segment twice, none left out while the station
/// keeps it listed), takes the audio out of each segment and hands it to every listener. Keeps the latest audio
/// (<see cref="NaviRadioTiming.LeadSeconds"/>) for listeners who join later, and runs one ffmpeg for the listeners
/// who want MP3 of an AAC station.
/// </summary>
internal sealed class NaviRadioSession
{
    public const long MaxPlaylistBytes = 1024 * 1024;
    public const long MaxInitBytes = 1024 * 1024;
    public const long MaxSegmentBytes = 16 * 1024 * 1024;
    /// <summary>Segments in a row that can't be fetched before the upstream is given up</summary>
    public const int MaxSegmentFailures = 5;
    /// <summary>Playlist loads in a row that fail before the upstream is given up</summary>
    public const int MaxPlaylistFailures = 4;
    /// <summary>Segments in a row without audio (a variant of video only, ...) before the upstream is given up</summary>
    public const int MaxSilentSegments = 3;

    private readonly NaviRadioRelay _relay;
    private readonly NaviRadioFetcher _fetcher;
    private readonly int _kbps;
    private readonly object _gate = new();
    private readonly List<NaviRadioListener> _listeners = [];
    private readonly Queue<NaviRadioChunk> _backlog = new();
    private readonly Queue<NaviRadioChunk> _mp3Backlog = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _noted = [];
    private double _backlogSeconds, _mp3BacklogSeconds;
    private NaviMp3Encoder? _encoder;
    private NaviRadioCodec _codec;
    private (int Rate, int Channels) _shape;
    private NaviRadioException? _failure;
    private bool _ended;
    private Task _run = Task.CompletedTask;

    public NaviRadioSession(NaviRadioRelay relay, NaviRadioSource source, NaviRadioFetcher fetcher, int kbps)
    {
        _relay = relay;
        Source = source;
        _fetcher = fetcher;
        _kbps = kbps;
    }

    public NaviRadioSource Source { get; }
    /// <summary>Changed by the relay (under its lock) whenever a listener joins or the last one leaves</summary>
    public long LingerGeneration { get; set; }
    public int PlaylistLoads;
    public int SegmentLoads;
    public NaviRadioCodec Codec => _codec;
    public bool Encoding => _encoder != null;
    /// <summary>What the master playlist was found to offer, for the log and tests</summary>
    public string? Choice { get; private set; }

    public int ListenerCount
    {
        get
        {
            lock (_gate) return _listeners.Count;
        }
    }

    public void Start() => _run = Task.Run(RunAsync);

    public async ValueTask StopAsync()
    {
        _stop.Cancel();
        NaviMp3Encoder? encoder;
        List<NaviRadioListener> listeners;
        lock (_gate)
        {
            _ended = true;
            encoder = _encoder;
            _encoder = null;
            listeners = _listeners.ToList();
        }

        foreach (var listener in listeners) listener.End();
        if (encoder != null) await encoder.DisposeAsync();
        try
        {
            await _run.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
            // The upstream's own failures end in RunAsync; a fetch that hangs ends with its time limit
        }
    }

    public void Add(NaviRadioListener listener)
    {
        lock (_gate)
        {
            if (_failure != null)
            {
                listener.End(_failure);
                return;
            }

            if (_ended)
            {
                listener.End();
                return;
            }

            _listeners.Add(listener);
            if (Wants(listener) == Feed.Source)
            {
                foreach (var chunk in _backlog) listener.Offer(chunk);
            }
            else if (_codec == NaviRadioCodec.Aac)
            {
                if (_encoder != null)
                {
                    foreach (var chunk in _mp3Backlog) listener.Offer(chunk);
                }
                else
                {
                    StartEncoder();
                }
            }
        }
    }

    /// <returns>The listeners left</returns>
    public int Remove(NaviRadioListener listener)
    {
        NaviMp3Encoder? stop = null;
        int left;
        lock (_gate)
        {
            _listeners.Remove(listener);
            left = _listeners.Count;
            if (_encoder != null && !_listeners.Any(l => l.Format == NaviRadioRelayFormat.Mp3))
            {
                stop = _encoder;
                _encoder = null;
                _mp3Backlog.Clear();
                _mp3BacklogSeconds = 0;
            }
        }

        if (stop != null) _ = stop.DisposeAsync().AsTask();
        return left;
    }

    private enum Feed { Source, Mp3, Nothing }

    /// <summary>The station's own frames, or the MP3 of them (Nothing: not known yet)</summary>
    private Feed Wants(NaviRadioListener listener) =>
        listener.Format == NaviRadioRelayFormat.Aac || _codec == NaviRadioCodec.Mpeg ? Feed.Source : _codec == NaviRadioCodec.Aac ? Feed.Mp3 : Feed.Nothing;

    /// <summary>Under the lock: ffmpeg, fed with the AAC kept so far</summary>
    private void StartEncoder()
    {
        try
        {
            _encoder = new NaviMp3Encoder(_relay.Program, _kbps, OnMp3, OnEncoderEnded);
            foreach (var chunk in _backlog) _encoder.Feed(chunk.Data);
        }
        catch (Exception ex)
        {
            _encoder = null;
            var failure = new NaviRadioException(NaviRadioProblem.Unsupported, $"ffmpeg can't be started: {ex.Message}");
            Log.Warning("Navi radio relay: {Label}: {Reason}", Source.Label, failure.Message);
            foreach (var listener in _listeners.Where(l => Wants(l) == Feed.Mp3)) listener.End(failure);
        }
    }

    private void OnMp3(NaviMp3Encoder encoder, NaviAudioBuffer frames)
    {
        lock (_gate)
        {
            if (_encoder != encoder) return;
            var chunk = new NaviRadioChunk(frames.ToArray(), frames.Seconds, NaviRadioCodec.Mpeg);
            Keep(_mp3Backlog, chunk, ref _mp3BacklogSeconds);
            foreach (var listener in _listeners.Where(l => Wants(l) == Feed.Mp3)) listener.Offer(chunk);
        }
    }

    private void OnEncoderEnded(NaviMp3Encoder encoder, string reason)
    {
        lock (_gate)
        {
            if (_encoder != encoder) return;
            _encoder = null;
            _mp3Backlog.Clear();
            _mp3BacklogSeconds = 0;
            var failure = new NaviRadioException(NaviRadioProblem.Upstream, reason);
            foreach (var listener in _listeners.Where(l => Wants(l) == Feed.Mp3)) listener.End(failure);
        }

        Log.Warning("Navi radio relay: {Label}: the MP3 stopped: {Reason}", Source.Label, reason);
        _ = encoder.DisposeAsync().AsTask();
    }

    /// <summary>The latest audio, as much as a new listener gets at once</summary>
    private void Keep(Queue<NaviRadioChunk> backlog, NaviRadioChunk chunk, ref double seconds)
    {
        backlog.Enqueue(chunk);
        seconds += chunk.Seconds;
        while (backlog.Count > 1 && seconds - backlog.Peek().Seconds >= _lead) seconds -= backlog.Dequeue().Seconds;
    }

    private double _lead = 10;

    private void Publish(NaviAudioBuffer audio)
    {
        lock (_gate)
        {
            if (_codec == NaviRadioCodec.Unknown)
            {
                _codec = audio.Codec;
                _shape = (audio.SampleRate, audio.Channels);
                Log.Information("Navi radio relay: {Label}: {Codec}, {Rate} Hz, {Channels} channels", Source.Label, audio.Codec == NaviRadioCodec.Aac ? "AAC" : "MPEG audio",
                    audio.SampleRate, audio.Channels);
            }
            else if (audio.Codec != _codec)
            {
                Note("codec", "segments of another codec are left out");
                return;
            }
            else if ((audio.SampleRate, audio.Channels) != _shape)
            {
                Note("shape", $"the audio changed to {audio.SampleRate} Hz, {audio.Channels} channels (the MP3 keeps its own)");
            }

            var chunk = new NaviRadioChunk(audio.ToArray(), audio.Seconds, audio.Codec);
            Keep(_backlog, chunk, ref _backlogSeconds);
            bool mp3 = false;
            foreach (var listener in _listeners)
            {
                var wants = Wants(listener);
                if (wants == Feed.Source) listener.Offer(chunk);
                else if (wants == Feed.Mp3) mp3 = true;
            }

            if (_encoder != null) _encoder.Feed(chunk.Data);
            else if (mp3) StartEncoder();
        }
    }

    /// <summary>Something about the stream worth one line in the log</summary>
    private void Note(string key, string message)
    {
        if (!_noted.Add(key)) return;
        Log.Information("Navi radio relay: {Label}: {Message}", Source.Label, message);
    }

    private void Fail(NaviRadioException failure)
    {
        List<NaviRadioListener> listeners;
        NaviMp3Encoder? encoder;
        lock (_gate)
        {
            _failure = failure;
            listeners = _listeners.ToList();
            encoder = _encoder;
            _encoder = null;
        }

        foreach (var listener in listeners) listener.End(failure);
        if (encoder != null) _ = encoder.DisposeAsync().AsTask();
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        NaviRadioException? failure = null;
        try
        {
            await FollowAsync(token);
            // The playlist ended: the MP3 listeners first get what ffmpeg still holds (its last frames come out only
            // once its input ends)
            NaviMp3Encoder? draining;
            lock (_gate) draining = _encoder;
            if (draining != null) await draining.FinishAsync(TimeSpan.FromSeconds(5)).WaitAsync(token);
            List<NaviRadioListener> listeners;
            NaviMp3Encoder? encoder;
            lock (_gate)
            {
                _ended = true;
                listeners = _listeners.ToList();
                encoder = _encoder;
                _encoder = null;
            }

            foreach (var listener in listeners) listener.End();
            if (encoder != null) _ = encoder.DisposeAsync().AsTask();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (NaviRadioException ex)
        {
            failure = ex;
        }
        catch (Exception ex)
        {
            failure = new NaviRadioException(NaviRadioProblem.Upstream, ex.Message, ex);
        }

        if (failure != null) Fail(failure);
        _relay.Ended(this, failure);
    }

    private TimeSpan Scaled(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds * _relay.Timing.ReloadScale));

    private async Task<(HlsPlaylist Playlist, Uri Address)> LoadAsync(Uri address, CancellationToken token)
    {
        var body = await _fetcher.GetAsync(address, MaxPlaylistBytes, TimeSpan.FromSeconds(15), null, token);
        Interlocked.Increment(ref PlaylistLoads);
        string text = System.Text.Encoding.UTF8.GetString(body.Bytes);
        var playlist = HlsPlaylist.Parse(text, body.Address);
        if (playlist.Encryption is { } method) throw new NaviRadioException(NaviRadioProblem.Encrypted, $"encrypted HLS (METHOD={method}), not relayed");
        if (!playlist.IsMaster && !text.Contains("#EXT-X-TARGETDURATION", StringComparison.Ordinal))
            throw new NaviRadioException(NaviRadioProblem.NotHls, "an M3U list, not an HLS playlist (no #EXT-X-TARGETDURATION)");
        return (playlist, body.Address);
    }

    /// <summary>The media playlist of the station's audio: the address itself, or what its master playlist offers</summary>
    private async Task<(HlsPlaylist Playlist, Uri Address)> ResolveAsync(CancellationToken token)
    {
        var (playlist, address) = await LoadAsync(Source.Address, token);
        for (int depth = 0; playlist.IsMaster; depth++)
        {
            if (depth >= 3) throw new NaviRadioException(NaviRadioProblem.NotHls, "master playlists nested too deep");
            if (playlist.ChooseAudio() is not { } choice)
                throw new NaviRadioException(NaviRadioProblem.Unsupported, "no AAC or MP3 audio among the variants (" + string.Join(", ", playlist.Variants.Select(v => v.Codecs ?? "?").Distinct()) + ")");
            Choice = choice.What;
            Log.Information("Navi radio relay: {Label}: {Choice}", Source.Label, choice.What);
            (playlist, address) = await LoadAsync(choice.Uri, token);
        }

        return (playlist, address);
    }

    private async Task<(HlsPlaylist Playlist, Uri Address)> ReloadAsync(Uri address, CancellationToken token)
    {
        for (int failures = 1; ; failures++)
        {
            try
            {
                var (playlist, final) = await LoadAsync(address, token);
                if (playlist.IsMaster) throw new NaviRadioException(NaviRadioProblem.NotHls, "the media playlist became a master playlist");
                return (playlist, final);
            }
            catch (NaviRadioException ex) when (!ex.IsRefusal && failures < MaxPlaylistFailures)
            {
                Log.Debug("Navi radio relay: {Label}: playlist not loaded ({Reason}), trying again", Source.Label, ex.Message);
                await Task.Delay(Scaled(failures * 2), token);
            }
        }
    }

    private async Task FollowAsync(CancellationToken token)
    {
        var (playlist, address) = await ResolveAsync(token);
        var clock = Stopwatch.StartNew();
        long loadStarted = 0;
        long next = -1;
        double delivered = 0;
        double? firstAt = null;
        int segmentFailures = 0;
        int silent = 0;
        HlsMap? mapOf = null;
        Fmp4Track? track = null;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            double target = Math.Clamp(playlist.TargetDuration, 1, 60);
            double lead = Math.Max(2 * target, _relay.Timing.LeadSeconds);
            lock (_gate) _lead = lead;
            bool added = false;

            if (playlist.Segments.Count > 0)
            {
                if (next < 0)
                {
                    next = playlist.StartSequence(lead);
                }
                else if (playlist.LastSequence < next - 1 - Math.Max(3, playlist.Segments.Count))
                {
                    // The numbers started again (the station's encoder restarted): from the live edge again
                    Log.Information("Navi radio relay: {Label}: the playlist's numbering started again, playing on from its live edge", Source.Label);
                    next = playlist.StartSequence(lead);
                }
                else if (playlist.Segments[0].Sequence > next)
                {
                    Log.Debug("Navi radio relay: {Label}: {Count} segments were gone before they were fetched", Source.Label, playlist.Segments[0].Sequence - next);
                    next = playlist.Segments[0].Sequence;
                }

                foreach (var segment in playlist.Segments)
                {
                    if (segment.Sequence < next) continue;
                    token.ThrowIfCancellationRequested();

                    // Never far ahead of the time it takes to play (a playlist with an end lists everything at once)
                    if (firstAt is { } first)
                    {
                        double ahead = delivered - (clock.Elapsed.TotalSeconds - first) / Math.Max(_relay.Timing.ReloadScale, 1e-6);
                        if (ahead > lead + target) await Task.Delay(Scaled(ahead - lead - target), token);
                    }

                    if (segment.Gap)
                    {
                        next = segment.Sequence + 1;
                        continue;
                    }

                    if (segment.Discontinuity) Log.Debug("Navi radio relay: {Label}: discontinuity at segment {Sequence}", Source.Label, segment.Sequence);
                    if (segment.Map != null && segment.Map != mapOf)
                    {
                        var init = await _fetcher.GetAsync(segment.Map.Uri, MaxInitBytes, TimeSpan.FromSeconds(15), segment.Map.Range, token);
                        track = NaviRadioAudio.IsIsoMedia(init.Bytes) ? NaviRadioAudio.ReadInit(init.Bytes) : null;
                        mapOf = segment.Map;
                    }

                    var audio = await SegmentAsync(segment, track, target, token);
                    next = segment.Sequence + 1;
                    added = true;
                    if (audio == null)
                    {
                        if (++segmentFailures >= MaxSegmentFailures) throw new NaviRadioException(NaviRadioProblem.Upstream, $"{segmentFailures} segments in a row could not be fetched");
                        continue;
                    }

                    segmentFailures = 0;
                    if (audio.Frames == 0)
                    {
                        if (++silent >= MaxSilentSegments) throw new NaviRadioException(NaviRadioProblem.Unsupported, "the segments have no AAC or MP3 audio");
                        continue;
                    }

                    silent = 0;
                    Publish(audio);
                    firstAt ??= clock.Elapsed.TotalSeconds;
                    delivered += audio.Seconds;
                }
            }

            if (playlist.EndList && (playlist.Segments.Count == 0 || next > playlist.LastSequence)) return;

            // RFC 8216 6.3.4: the target duration after a load that brought something new, half of it after one that didn't
            double wait = (added ? target : target / 2) - (clock.ElapsedMilliseconds - loadStarted) / 1000.0 / Math.Max(_relay.Timing.ReloadScale, 1e-6);
            if (wait > 0) await Task.Delay(Scaled(wait), token);
            loadStarted = clock.ElapsedMilliseconds;
            (playlist, address) = await ReloadAsync(address, token);
        }
    }

    /// <summary>The audio of a segment, null when it could not be fetched (tried twice). Refusals end the upstream</summary>
    private async Task<NaviAudioBuffer?> SegmentAsync(HlsSegment segment, Fmp4Track? track, double target, CancellationToken token)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(15, 3 * target));
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var body = await _fetcher.GetAsync(segment.Uri, MaxSegmentBytes, timeout, segment.Range, token);
                Interlocked.Increment(ref SegmentLoads);
                var audio = new NaviAudioBuffer();
                NaviRadioAudio.Segment(body.Bytes, track, audio, segment.Range?.Offset ?? 0);
                return audio;
            }
            catch (NaviRadioException ex) when (!ex.IsRefusal && ex.Problem != NaviRadioProblem.TooLarge)
            {
                if (attempt >= 1)
                {
                    Log.Debug("Navi radio relay: {Label}: segment {Sequence} left out ({Reason})", Source.Label, segment.Sequence, ex.Message);
                    return null;
                }

                await Task.Delay(Scaled(0.5), token);
            }
        }
    }
}
