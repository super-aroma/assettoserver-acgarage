using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Serilog;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi radio relay): one ffmpeg that turns a station's ADTS AAC into MP3 at a constant bitrate, for all
/// listeners of that station who asked for MP3. AAC goes in on stdin, MP3 frames come out on stdout and are handed
/// on as whole frames.
/// </summary>
public sealed class NaviMp3Encoder : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, Lazy<bool>> Probes = new();

    private readonly Process _process;
    private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<NaviMp3Encoder, NaviAudioBuffer> _frames;
    private readonly Action<NaviMp3Encoder, string> _ended;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _writer, _reader, _errors;
    private string _lastError = "";
    private int _disposed;
    private volatile bool _finishing;

    /// <summary>The program to start: the owner's path, else ffmpeg on PATH</summary>
    public static string Program(string? configured) => string.IsNullOrWhiteSpace(configured) ? "ffmpeg" : configured.Trim();

    /// <summary>Whether <paramref name="program"/> runs and can make MP3 (libmp3lame). Asked once per program</summary>
    public static bool IsAvailable(string program) => Probes.GetOrAdd(program, p => new Lazy<bool>(() => Probe(p))).Value;

    private static bool Probe(string program)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program)
            {
                ArgumentList = { "-hide_banner", "-encoders" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process == null) return false;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill(true);
                return false;
            }

            return process.ExitCode == 0 && output.Wait(1000) && output.Result.Contains("libmp3lame", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            // Not there, not a program, no rights: no MP3
            return false;
        }
    }

    public NaviMp3Encoder(string program, int kbps, Action<NaviMp3Encoder, NaviAudioBuffer> frames, Action<NaviMp3Encoder, string> ended)
    {
        _frames = frames;
        _ended = ended;
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // The resampler keeps the output as it is when a discontinuity brings another rate or layout
        foreach (string argument in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-probesize", "32768", "-analyzeduration", "500000", "-f", "aac", "-i", "pipe:0", "-vn",
                     "-ac", "2", "-ar", "44100", "-c:a", "libmp3lame", "-b:a", $"{kbps.ToString(CultureInfo.InvariantCulture)}k",
                     "-f", "mp3", "-write_xing", "0", "-id3v2_version", "0", "-flush_packets", "1", "pipe:1"
                 })
            start.ArgumentList.Add(argument);
        _process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        _writer = Task.Run(WriteAsync);
        _reader = Task.Run(ReadAsync);
        _errors = Task.Run(ErrorsAsync);
    }

    /// <summary>ADTS AAC to encode; never blocks</summary>
    public void Feed(byte[] adts) => _input.Writer.TryWrite(adts);

    /// <summary>
    /// No more AAC (the playlist ended): ffmpeg encodes what it still holds and ends. Waits at most
    /// <paramref name="timeout"/> for its last frames; its end is then not reported as a failure
    /// </summary>
    public async Task FinishAsync(TimeSpan timeout)
    {
        _finishing = true;
        _input.Writer.TryComplete();
        try
        {
            await _reader.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // ffmpeg doesn't end: what came out so far is all there is
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            var stdin = _process.StandardInput.BaseStream;
            await foreach (var data in _input.Reader.ReadAllAsync(_stop.Token))
            {
                await stdin.WriteAsync(data, _stop.Token);
                await stdin.FlushAsync(_stop.Token);
            }
        }
        catch (Exception)
        {
            // ffmpeg went away; the reader reports it
        }
        finally
        {
            try
            {
                _process.StandardInput.Close();
            }
            catch (Exception)
            {
                // Already closed
            }
        }
    }

    private async Task ReadAsync()
    {
        var stdout = _process.StandardOutput.BaseStream;
        byte[] buffer = new byte[64 * 1024];
        int filled = 0;
        try
        {
            while (true)
            {
                if (filled == buffer.Length) filled = 0; // no frame in 64 KB: start over
                int read = await stdout.ReadAsync(buffer.AsMemory(filled), _stop.Token);
                if (read == 0) break;
                filled += read;

                var frames = new NaviAudioBuffer();
                int at = 0;
                while (at + 4 <= filled)
                {
                    int length = NaviRadioAudio.MpegFrame(buffer.AsSpan(at, filled - at), out int samples, out int rate, out int channels);
                    if (length == 0)
                    {
                        at++;
                        continue;
                    }

                    if (at + length > filled) break;
                    frames.Add(NaviRadioCodec.Mpeg, buffer.AsSpan(at, length), samples, rate, channels);
                    at += length;
                }

                Buffer.BlockCopy(buffer, at, buffer, 0, filled - at);
                filled -= at;
                if (frames.Frames > 0) _frames(this, frames);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
        }

        if (!_stop.IsCancellationRequested && !_finishing)
        {
            await _errors.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
            _ended(this, string.IsNullOrEmpty(_lastError) ? "ffmpeg ended" : $"ffmpeg ended: {_lastError}");
        }
    }

    private async Task ErrorsAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                _lastError = line.Length > 200 ? line[..200] : line;
                Log.Debug("Navi radio relay: ffmpeg: {Line}", _lastError);
            }
        }
        catch (Exception)
        {
            // Gone
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stop.Cancel();
        _input.Writer.TryComplete();
        try
        {
            if (!_process.HasExited)
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    _process.Kill(true);
                    await _process.WaitForExitAsync(wait.Token);
                }
                catch (Exception)
                {
                    // Exited meanwhile, or doesn't go: nothing more to do
                }
            }

            try
            {
                await Task.WhenAll(_writer, _reader, _errors).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                // A pipe that doesn't close: the process is gone all the same
            }
        }
        finally
        {
            _process.Dispose();
        }
    }
}
