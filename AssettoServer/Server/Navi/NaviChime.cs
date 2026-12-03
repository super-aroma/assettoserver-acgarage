using System;
using System.Buffers.Binary;
using System.IO.Hashing;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi): the tone before a guidance sentence (the "ポーン" of a car navi), made here from a formula, no
/// recording: a soft B flat (466 Hz) with a faint octave and double octave and a short shimmer at the strike, dying
/// away over a second. The server makes it once and answers it at <see cref="Path"/>, so it plays with any voice
/// pack and with none. A mono WAV, 24 kHz, 16 bit; about -20 LUFS, a little under the voice packs' -19.
/// </summary>
public static class NaviChime
{
    public const string Path = "/acg/navi/chime.wav";
    public const int Rate = 24_000;
    public const int Milliseconds = 1100;
    /// <summary>The voice starts this long after the tone: when the tone has died away (a navi's voice never talks over it)</summary>
    public const int LeadMilliseconds = 1000;

    private const double Fundamental = 466.16;
    private const double Peak = 0.42;
    private const double AttackSeconds = 0.006;
    /// <summary>The last stretch fades to silence (a decay alone would end in a click)</summary>
    private const double FadeFromSeconds = 0.8;

    // Partials: ratio to the fundamental, level, time constant of the decay (s); the fundamental decays in two stages
    private static readonly (double Ratio, double Level, double Tau)[] Partials =
    [
        (2.0, 0.032, 0.22),
        (4.0, 0.025, 0.15),
        (6.27, 0.010, 0.05)
    ];

    private static readonly Lazy<byte[]> File = new(Make);

    public static byte[] Wav => File.Value;

    /// <summary>Changes when the tone does: the address carries it, so a cached tone is never stale</summary>
    public static string Revision { get; } = Convert.ToHexString(XxHash64.Hash(Wav));

    /// <summary>The samples, -1..1</summary>
    public static double[] Samples()
    {
        int count = Rate * Milliseconds / 1000;
        var samples = new double[count];
        double duration = count / (double)Rate;
        double peak = 0;
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)Rate;
            double body = 0.7 * Math.Exp(-t / 0.28) + 0.3 * Math.Exp(-t / 0.75);
            double value = body * Math.Sin(2 * Math.PI * Fundamental * t);
            foreach (var (ratio, level, tau) in Partials) value += level * Math.Exp(-t / tau) * Math.Sin(2 * Math.PI * Fundamental * ratio * t);

            double attack = Math.Clamp(t / AttackSeconds, 0, 1);
            double fade = Math.Clamp((t - FadeFromSeconds) / (duration - FadeFromSeconds), 0, 1);
            value *= (0.5 - 0.5 * Math.Cos(Math.PI * attack)) * (0.5 + 0.5 * Math.Cos(Math.PI * fade));
            samples[i] = value;
            peak = Math.Max(peak, Math.Abs(value));
        }

        for (int i = 0; i < count; i++) samples[i] *= Peak / peak;
        return samples;
    }

    private static byte[] Make()
    {
        var samples = Samples();
        var file = new byte[44 + samples.Length * 2];
        var span = file.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], file.Length - 8);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], Rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], Rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], samples.Length * 2);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..], (short)Math.Round(Math.Clamp(samples[i], -1, 1) * short.MaxValue));
        return file;
    }
}
