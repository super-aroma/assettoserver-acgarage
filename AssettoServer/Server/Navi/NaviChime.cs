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

    /// <summary>B flat: the note of this tone, and the second note of the start's (<see cref="NaviStartChime"/>)</summary>
    public const double Fundamental = 466.16;
    internal const double Peak = 0.42;
    private const double AttackSeconds = 0.006;
    /// <summary>The last stretch fades to silence (a decay alone would end in a click)</summary>
    internal const double FadeFromSeconds = 0.8;

    // Partials: ratio to the fundamental, level, time constant of the decay (s); the fundamental decays in two stages
    private static readonly (double Ratio, double Level, double Tau)[] Partials =
    [
        (2.0, 0.032, 0.22),
        (4.0, 0.025, 0.15),
        (6.27, 0.010, 0.05)
    ];

    private static readonly Lazy<byte[]> File = new(() => ToWav(Samples()));

    public static byte[] Wav => File.Value;

    /// <summary>Changes when the tone does: the address carries it, so a cached tone is never stale</summary>
    public static string Revision { get; } = Convert.ToHexString(XxHash64.Hash(Wav));

    /// <summary>The samples, -1..1</summary>
    public static double[] Samples()
    {
        int count = Rate * Milliseconds / 1000;
        var samples = new double[count];
        double duration = count / (double)Rate;
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)Rate;
            double fade = Math.Clamp((t - FadeFromSeconds) / (duration - FadeFromSeconds), 0, 1);
            samples[i] = Note(Fundamental, t) * (Attack(t) * (0.5 + 0.5 * Math.Cos(Math.PI * fade)));
        }

        return Normalized(samples);
    }

    /// <summary>A note of the tone t seconds after its strike, before its attack and its fade</summary>
    internal static double Note(double hz, double t)
    {
        double body = 0.7 * Math.Exp(-t / 0.28) + 0.3 * Math.Exp(-t / 0.75);
        double value = body * Math.Sin(2 * Math.PI * hz * t);
        foreach (var (ratio, level, tau) in Partials) value += level * Math.Exp(-t / tau) * Math.Sin(2 * Math.PI * hz * ratio * t);
        return value;
    }

    /// <summary>The soft strike: 0 to 1 over the first milliseconds (a step would click)</summary>
    internal static double Attack(double t) => 0.5 - 0.5 * Math.Cos(Math.PI * Math.Clamp(t / AttackSeconds, 0, 1));

    /// <summary>Scaled to the peak of the tones</summary>
    internal static double[] Normalized(double[] samples)
    {
        double peak = 0;
        foreach (double value in samples) peak = Math.Max(peak, Math.Abs(value));
        for (int i = 0; i < samples.Length; i++) samples[i] *= Peak / peak;
        return samples;
    }

    /// <summary>A mono WAV, <see cref="Rate"/>, 16 bit</summary>
    internal static byte[] ToWav(double[] samples)
    {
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

/// <summary>
/// ACGarage (Navi): the tone when route guidance starts, the "ピンポーン" of a car navi: a short D (587 Hz, "ピン") and
/// then, a major third under it, the B flat of <see cref="NaviChime"/> ("ポーン"), ringing out as that one does. Made
/// from the same formula, with the same partials and the same peak; answered at <see cref="Path"/>. The first note
/// decays faster and is damped when the second one strikes. The voice ("ルート案内を開始します。") starts when the
/// second note has died away. About -19 LUFS: with two notes a little over the chime, as loud as the voice packs.
/// </summary>
public static class NaviStartChime
{
    public const string Path = "/acg/navi/start.wav";
    public const int Milliseconds = 1400;
    /// <summary>The second note is struck this long after the first</summary>
    public const int SecondMilliseconds = 300;
    /// <summary>The voice starts this long after the tone: as long after the second note as after <see cref="NaviChime"/></summary>
    public const int LeadMilliseconds = SecondMilliseconds + NaviChime.LeadMilliseconds;

    /// <summary>The first note: D, a major third over the second (<see cref="NaviChime.Fundamental"/>)</summary>
    public const double High = 587.33;
    /// <summary>The first note against the second</summary>
    private const double HighLevel = 0.9;
    /// <summary>Its faster decay (s), on top of the note's own</summary>
    private const double HighTau = 0.25;
    /// <summary>It is damped over this long from the strike of the second note</summary>
    private const double DampSeconds = 0.12;

    private static readonly Lazy<byte[]> File = new(() => NaviChime.ToWav(Samples()));

    public static byte[] Wav => File.Value;

    /// <summary>Changes when the tone does: the address carries it, so a cached tone is never stale</summary>
    public static string Revision { get; } = Convert.ToHexString(XxHash64.Hash(Wav));

    /// <summary>The samples, -1..1, at <see cref="NaviChime.Rate"/></summary>
    public static double[] Samples()
    {
        int count = NaviChime.Rate * Milliseconds / 1000;
        var samples = new double[count];
        double duration = count / (double)NaviChime.Rate;
        double second = SecondMilliseconds / 1000.0;
        double fadeFrom = second + NaviChime.FadeFromSeconds;
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)NaviChime.Rate;
            double damp = Math.Clamp((t - second) / DampSeconds, 0, 1);
            double value = HighLevel * NaviChime.Note(High, t) * Math.Exp(-t / HighTau) * NaviChime.Attack(t) * (0.5 + 0.5 * Math.Cos(Math.PI * damp));
            if (t >= second) value += NaviChime.Note(NaviChime.Fundamental, t - second) * NaviChime.Attack(t - second);
            double fade = Math.Clamp((t - fadeFrom) / (duration - fadeFrom), 0, 1);
            samples[i] = value * (0.5 + 0.5 * Math.Cos(Math.PI * fade));
        }

        return NaviChime.Normalized(samples);
    }
}
