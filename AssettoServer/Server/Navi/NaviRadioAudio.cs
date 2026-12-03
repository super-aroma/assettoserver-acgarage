using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace AssettoServer.Server.Navi;

/// <summary>The audio of a stream as the relay hands it on</summary>
public enum NaviRadioCodec
{
    Unknown,
    /// <summary>AAC in ADTS frames</summary>
    Aac,
    /// <summary>MPEG audio (MP3, or MP2) frames</summary>
    Mpeg
}

/// <summary>Whole audio frames of one codec, with their playing time</summary>
public sealed class NaviAudioBuffer
{
    private readonly ArrayBufferWriter<byte> _data = new();

    public NaviRadioCodec Codec { get; private set; }
    public int Frames { get; private set; }
    public double Seconds { get; private set; }
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public int Length => _data.WrittenCount;
    public ReadOnlySpan<byte> Span => _data.WrittenSpan;

    /// <summary>Adds a frame; one of another codec than the first is left out (false)</summary>
    public bool Add(NaviRadioCodec codec, ReadOnlySpan<byte> frame, int samples, int sampleRate, int channels)
    {
        if (Codec == NaviRadioCodec.Unknown)
        {
            Codec = codec;
            SampleRate = sampleRate;
            Channels = channels;
        }
        else if (Codec != codec)
        {
            return false;
        }

        _data.Write(frame);
        Frames++;
        if (sampleRate > 0) Seconds += (double)samples / sampleRate;
        return true;
    }

    /// <summary>An AAC access unit without a header (MP4), as an ADTS frame</summary>
    public void AddRawAac(ReadOnlySpan<byte> payload, in NaviAacConfig config)
    {
        if (payload.Length == 0 || payload.Length + 7 > 0x1FFF) return;
        if (Codec == NaviRadioCodec.Unknown)
        {
            Codec = NaviRadioCodec.Aac;
            SampleRate = config.SampleRate;
            Channels = config.Channels;
        }
        else if (Codec != NaviRadioCodec.Aac)
        {
            return;
        }

        var header = _data.GetSpan(7);
        NaviRadioAudio.WriteAdtsHeader(header, config, payload.Length);
        _data.Advance(7);
        _data.Write(payload);
        Frames++;
        Seconds += 1024.0 / config.SampleRate;
    }

    public byte[] ToArray() => _data.WrittenSpan.ToArray();
}

/// <summary>What an ADTS header needs: the AAC profile (object type - 1), the sampling frequency index and the channels</summary>
public readonly record struct NaviAacConfig(int Profile, int FrequencyIndex, int Channels)
{
    public int SampleRate => NaviRadioAudio.AacRates[FrequencyIndex];
}

/// <summary>
/// ACGarage (Navi radio relay): the audio out of HLS segments, as whole frames. MPEG-TS (ADTS AAC or MPEG audio),
/// packed audio (ADTS or MPEG audio after ID3 tags) and fragmented MP4 / CMAF (AAC, wrapped in ADTS headers here;
/// MPEG audio). Video and other streams are left out. Encrypted content (SAMPLE-AES, scrambled packets, enca, senc,
/// pssh) is refused, never decrypted.
/// </summary>
public static class NaviRadioAudio
{
    public static readonly int[] AacRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private static readonly int[,] MpegBitrates =
    {
        // MPEG-1 layer 1, 2, 3; MPEG-2/2.5 layer 1, 2 and 3
        { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 },
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },
        { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 },
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }
    };

    private static readonly int[] MpegRates = [44100, 48000, 32000];

    /// <summary>The length of the ADTS frame at the start of <paramref name="s"/>, 0 when there is none</summary>
    public static int AdtsFrame(ReadOnlySpan<byte> s, out int samples, out int sampleRate, out int channels)
    {
        samples = sampleRate = channels = 0;
        if (s.Length < 7 || s[0] != 0xFF || (s[1] & 0xF6) != 0xF0) return 0;
        int frequency = (s[2] >> 2) & 0xF;
        if (frequency >= AacRates.Length) return 0;
        int length = ((s[3] & 3) << 11) | (s[4] << 3) | (s[5] >> 5);
        int header = (s[1] & 1) == 1 ? 7 : 9;
        if (length <= header) return 0;
        sampleRate = AacRates[frequency];
        channels = ((s[2] & 1) << 2) | (s[3] >> 6);
        samples = 1024 * ((s[6] & 3) + 1);
        return length;
    }

    /// <summary>The length of the MPEG audio frame at the start of <paramref name="s"/>, 0 when there is none</summary>
    public static int MpegFrame(ReadOnlySpan<byte> s, out int samples, out int sampleRate, out int channels)
    {
        samples = sampleRate = channels = 0;
        if (s.Length < 4 || s[0] != 0xFF || (s[1] & 0xE0) != 0xE0) return 0;
        int version = (s[1] >> 3) & 3; // 0: 2.5, 2: 2, 3: 1
        int layer = (s[1] >> 1) & 3; // 1: III, 2: II, 3: I
        int bitrateIndex = s[2] >> 4;
        int rateIndex = (s[2] >> 2) & 3;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3) return 0;
        int padding = (s[2] >> 1) & 1;
        bool mpeg1 = version == 3;
        int row = mpeg1 ? 3 - layer : (layer == 3 ? 3 : 4);
        int bitrate = MpegBitrates[row, bitrateIndex] * 1000;
        sampleRate = MpegRates[rateIndex] >> (mpeg1 ? 0 : version == 2 ? 1 : 2);
        channels = (s[3] >> 6) == 3 ? 1 : 2;
        switch (layer)
        {
            case 3:
                samples = 384;
                return (12 * bitrate / sampleRate + padding) * 4;
            case 2:
                samples = 1152;
                return 144 * bitrate / sampleRate + padding;
            default:
                samples = mpeg1 ? 1152 : 576;
                return (mpeg1 ? 144 : 72) * bitrate / sampleRate + padding;
        }
    }

    private static int Frame(NaviRadioCodec codec, ReadOnlySpan<byte> s, out int samples, out int sampleRate, out int channels) =>
        codec == NaviRadioCodec.Aac ? AdtsFrame(s, out samples, out sampleRate, out channels) : MpegFrame(s, out samples, out sampleRate, out channels);

    /// <summary>The size of the ID3v2 tag at the start of <paramref name="s"/>, 0 when there is none</summary>
    public static int Id3Size(ReadOnlySpan<byte> s)
    {
        if (s.Length < 10 || s[0] != 'I' || s[1] != 'D' || s[2] != '3') return 0;
        if ((s[6] | s[7] | s[8] | s[9]) >= 0x80) return 0;
        int size = (s[6] << 21) | (s[7] << 14) | (s[8] << 7) | s[9];
        return 10 + size + ((s[5] & 0x10) != 0 ? 10 : 0);
    }

    /// <summary>Which codec the first frame found in <paramref name="s"/> is of</summary>
    private static NaviRadioCodec Sniff(ReadOnlySpan<byte> s)
    {
        for (int i = 0; i + 4 <= s.Length; i++)
        {
            if (s[i] != 0xFF) continue;
            var rest = s[i..];
            if (Confirmed(NaviRadioCodec.Aac, rest)) return NaviRadioCodec.Aac;
            if (Confirmed(NaviRadioCodec.Mpeg, rest)) return NaviRadioCodec.Mpeg;
        }

        return NaviRadioCodec.Unknown;
    }

    /// <summary>A frame that fits and is followed by another frame, or by the end</summary>
    private static bool Confirmed(NaviRadioCodec codec, ReadOnlySpan<byte> s)
    {
        int length = Frame(codec, s, out _, out _, out _);
        if (length == 0 || length > s.Length) return false;
        if (length == s.Length) return true;
        var next = s[length..];
        return next.Length < 4 || Frame(codec, next, out _, out _, out _) > 0 || Id3Size(next) > 0;
    }

    /// <summary>
    /// The frames of an elementary stream (or packed audio): ID3 tags and bytes that are no frame are skipped, a
    /// frame cut off at the end is left out.
    /// </summary>
    public static void Frames(ReadOnlySpan<byte> s, NaviRadioCodec codec, NaviAudioBuffer output)
    {
        if (codec == NaviRadioCodec.Unknown) codec = Sniff(s);
        if (codec == NaviRadioCodec.Unknown) return;
        int i = 0;
        while (i + 4 <= s.Length)
        {
            var rest = s[i..];
            int tag = Id3Size(rest);
            if (tag > 0)
            {
                i += tag;
                continue;
            }

            int length = Frame(codec, rest, out int samples, out int rate, out int channels);
            if (length == 0 || length > rest.Length || !Confirmed(codec, rest))
            {
                i++;
                continue;
            }

            output.Add(codec, rest[..length], samples, rate, channels);
            i += length;
        }
    }

    /// <summary>The 7 bytes of an ADTS header without CRC for a payload</summary>
    public static void WriteAdtsHeader(Span<byte> h, in NaviAacConfig config, int payloadLength)
    {
        int length = payloadLength + 7;
        h[0] = 0xFF;
        h[1] = 0xF1;
        h[2] = (byte)((config.Profile << 6) | (config.FrequencyIndex << 2) | (config.Channels >> 2));
        h[3] = (byte)(((config.Channels & 3) << 6) | (length >> 11));
        h[4] = (byte)((length >> 3) & 0xFF);
        h[5] = (byte)(((length & 7) << 5) | 0x1F);
        h[6] = 0xFC;
    }

    /// <summary>What kind of segment the bytes are</summary>
    public static bool IsTransportStream(ReadOnlySpan<byte> s) =>
        s.Length >= 188 && s[0] == 0x47 && (s.Length < 376 || s[188] == 0x47);

    public static bool IsIsoMedia(ReadOnlySpan<byte> s)
    {
        if (s.Length < 8) return false;
        uint type = BinaryPrimitives.ReadUInt32BigEndian(s[4..]);
        return type is Box.Ftyp or Box.Styp or Box.Moof or Box.Moov or Box.Sidx or Box.Emsg or Box.Prft or Box.Mdat;
    }

    /// <summary>
    /// The audio of one segment. <paramref name="init"/> is the track of the init segment (fMP4), read with
    /// <see cref="ReadInit"/>; a segment of fMP4 that brings its own moov is read without one.
    /// </summary>
    public static void Segment(ReadOnlySpan<byte> data, Fmp4Track? init, NaviAudioBuffer output, long rangeOffset = 0)
    {
        if (IsTransportStream(data))
        {
            Ts(data, output);
            return;
        }

        if (IsIsoMedia(data))
        {
            var track = init;
            if (ContainsBox(data, Box.Moov)) track = ReadInit(data);
            if (track == null) throw new NaviRadioException(NaviRadioProblem.Unsupported, "fragmented MP4 without an init segment");
            Fragments(data, track, output, rangeOffset);
            return;
        }

        int skip = 0;
        for (int tag = Id3Size(data); tag > 0 && skip + tag <= data.Length; tag = Id3Size(data[skip..])) skip += tag;
        var codec = Sniff(data[skip..]);
        if (codec == NaviRadioCodec.Unknown) throw new NaviRadioException(NaviRadioProblem.Unsupported, "a segment of no known kind (not MPEG-TS, fMP4, AAC or MP3)");
        Frames(data[skip..], codec, output);
    }

    // MPEG-TS -----------------------------------------------------------------------------------------------------------

    /// <summary>The audio stream of a transport stream: ADTS AAC first, else MPEG audio</summary>
    public static void Ts(ReadOnlySpan<byte> data, NaviAudioBuffer output)
    {
        int start = 0;
        while (start + 188 <= data.Length && !(data[start] == 0x47 && (start + 188 >= data.Length || data[start + 188] == 0x47))) start++;

        int pmtPid = -1;
        int audioPid = -1;
        var codec = NaviRadioCodec.Unknown;
        string? refused = null;
        bool encrypted = false;
        var es = new ArrayBufferWriter<byte>();
        var pes = new ArrayBufferWriter<byte>();
        // Without a PAT and PMT: the first PES of an audio stream id
        var guessed = new Dictionary<int, bool>();

        void FlushPes()
        {
            if (pes.WrittenCount > 0) AppendPes(pes.WrittenSpan, es);
            pes.Clear();
        }

        for (int p = start; p + 188 <= data.Length; p += 188)
        {
            var packet = data.Slice(p, 188);
            if (packet[0] != 0x47) continue;
            int pid = ((packet[1] & 0x1F) << 8) | packet[2];
            bool unitStart = (packet[1] & 0x40) != 0;
            int scrambling = packet[3] >> 6;
            int adaptation = (packet[3] >> 4) & 3;
            int offset = 4;
            if (adaptation is 2 or 3) offset += 1 + packet[4];
            if (adaptation is 0 or 2 || offset >= 188) continue;
            var payload = packet[offset..];

            if (pid == 0 && unitStart)
            {
                int pmt = PatProgramMap(payload);
                if (pmt >= 0) pmtPid = pmt;
            }
            else if (pid == pmtPid && unitStart && audioPid < 0)
            {
                (audioPid, codec, refused, encrypted) = PmtAudio(payload);
                if (audioPid < 0 && encrypted) throw new NaviRadioException(NaviRadioProblem.Encrypted, "encrypted audio (SAMPLE-AES) in the segments, not relayed");
                if (audioPid < 0 && refused != null) throw new NaviRadioException(NaviRadioProblem.Unsupported, $"audio the relay can't hand on ({refused})");
            }
            else if (pid == audioPid)
            {
                if (scrambling != 0) throw new NaviRadioException(NaviRadioProblem.Encrypted, "scrambled audio packets, not relayed");
                if (unitStart) FlushPes();
                pes.Write(payload);
            }
            else if (pmtPid < 0 && audioPid < 0 && unitStart && payload.Length > 4 && payload[0] == 0 && payload[1] == 0 && payload[2] == 1 && payload[3] is >= 0xC0 and <= 0xDF)
            {
                // No PAT seen (yet): take the first stream that looks like MPEG audio or ADTS
                if (!guessed.TryAdd(pid, true)) continue;
                audioPid = pid;
                codec = NaviRadioCodec.Unknown;
                pes.Write(payload);
            }
        }

        FlushPes();
        Frames(es.WrittenSpan, codec, output);
    }

    private static int PatProgramMap(ReadOnlySpan<byte> payload)
    {
        int pointer = payload[0];
        var section = payload[Math.Min(payload.Length, 1 + pointer)..];
        if (section.Length < 8 || section[0] != 0x00) return -1;
        int length = ((section[1] & 0x0F) << 8) | section[2];
        int end = Math.Min(section.Length, 3 + length - 4);
        for (int i = 8; i + 4 <= end; i += 4)
        {
            int program = (section[i] << 8) | section[i + 1];
            if (program != 0) return ((section[i + 2] & 0x1F) << 8) | section[i + 3];
        }

        return -1;
    }

    private static (int Pid, NaviRadioCodec Codec, string? Refused, bool Encrypted) PmtAudio(ReadOnlySpan<byte> payload)
    {
        int pointer = payload[0];
        var section = payload[Math.Min(payload.Length, 1 + pointer)..];
        if (section.Length < 12 || section[0] != 0x02) return (-1, NaviRadioCodec.Unknown, null, false);
        int length = ((section[1] & 0x0F) << 8) | section[2];
        int end = Math.Min(section.Length, 3 + length - 4);
        int infoLength = ((section[10] & 0x0F) << 8) | section[11];
        int aac = -1, mpeg = -1;
        string? refused = null;
        bool encrypted = false;
        for (int i = 12 + infoLength; i + 5 <= end;)
        {
            int type = section[i];
            int pid = ((section[i + 1] & 0x1F) << 8) | section[i + 2];
            int esLength = ((section[i + 3] & 0x0F) << 8) | section[i + 4];
            var descriptors = section.Slice(i + 5, Math.Min(esLength, Math.Max(0, end - i - 5)));
            switch (type)
            {
                case 0x0F:
                    if (aac < 0) aac = pid;
                    break;
                case 0x03 or 0x04:
                    if (mpeg < 0) mpeg = pid;
                    break;
                case 0xCF or 0xC1 or 0xC2:
                    encrypted = true;
                    break;
                case 0x11:
                    refused ??= "AAC in LATM";
                    break;
                case 0x81 or 0x87:
                    refused ??= "AC-3";
                    break;
                case 0x06:
                    if (Registration(descriptors) is { } format && format is "AC-3" or "EAC3" or "Opus") refused ??= format;
                    break;
            }

            i += 5 + esLength;
        }

        if (aac >= 0) return (aac, NaviRadioCodec.Aac, null, false);
        if (mpeg >= 0) return (mpeg, NaviRadioCodec.Mpeg, null, false);
        return (-1, NaviRadioCodec.Unknown, refused, encrypted);
    }

    private static string? Registration(ReadOnlySpan<byte> descriptors)
    {
        for (int i = 0; i + 2 <= descriptors.Length;)
        {
            int tag = descriptors[i];
            int length = descriptors[i + 1];
            if (tag == 0x05 && length >= 4 && i + 6 <= descriptors.Length) return System.Text.Encoding.ASCII.GetString(descriptors.Slice(i + 2, 4));
            if (tag == 0x6A) return "AC-3";
            if (tag == 0x7A) return "EAC3";
            i += 2 + length;
        }

        return null;
    }

    /// <summary>The elementary stream bytes of a PES packet</summary>
    private static void AppendPes(ReadOnlySpan<byte> pes, ArrayBufferWriter<byte> es)
    {
        if (pes.Length < 9 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1) return;
        int streamId = pes[3];
        int header = 6;
        // Stream ids without the optional header (padding, private_stream_2, ...)
        if (streamId is not (0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xFF or 0xF2 or 0xF8)) header = 9 + pes[8];
        if (header >= pes.Length) return;
        int length = (pes[4] << 8) | pes[5];
        var body = pes[header..];
        if (length > 0) body = body[..Math.Min(body.Length, Math.Max(0, length + 6 - header))];
        es.Write(body);
    }

    // Fragmented MP4 ------------------------------------------------------------------------------------------------------

    private static class Box
    {
        public const uint Ftyp = 0x66747970, Styp = 0x73747970, Moof = 0x6D6F6F66, Moov = 0x6D6F6F76, Sidx = 0x73696478, Emsg = 0x656D7367, Prft = 0x70726674,
            Mdat = 0x6D646174, Trak = 0x7472616B, Mvex = 0x6D766578, Trex = 0x74726578, Pssh = 0x70737368, Tkhd = 0x746B6864, Mdia = 0x6D646961,
            Hdlr = 0x68646C72, Minf = 0x6D696E66, Stbl = 0x7374626C, Stsd = 0x73747364, Mp4a = 0x6D703461, Enca = 0x656E6361, Esds = 0x65736473,
            Sinf = 0x73696E66, Traf = 0x74726166, Tfhd = 0x74666864, Trun = 0x7472756E, Senc = 0x73656E63, Soun = 0x736F756E, DotMp3 = 0x2E6D7033;
    }

    /// <summary>The boxes in <paramref name="s"/>: type, start of the box, start and length of its content</summary>
    private static IEnumerable<(uint Type, int Start, int Content, int Length)> Boxes(byte[] s, int from, int to)
    {
        int i = from;
        while (i + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(i));
            uint type = BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(i + 4));
            int header = 8;
            if (size == 1)
            {
                if (i + 16 > to) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(s.AsSpan(i + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = to - i;
            }

            if (size < header || i + size > to) yield break;
            yield return (type, i, i + header, (int)size - header);
            i += (int)size;
        }
    }

    private static bool ContainsBox(ReadOnlySpan<byte> s, uint type)
    {
        var bytes = s.ToArray();
        foreach (var box in Boxes(bytes, 0, bytes.Length))
            if (box.Type == type)
                return true;
        return false;
    }

    /// <summary>The audio track of an init segment (moov), with its defaults (trex)</summary>
    public static Fmp4Track ReadInit(ReadOnlySpan<byte> span)
    {
        var s = span.ToArray();
        Fmp4Track? found = null;
        bool encrypted = false;
        string? refused = null;
        var trex = new Dictionary<uint, (uint Duration, uint Size)>();
        foreach (var moov in Boxes(s, 0, s.Length))
        {
            if (moov.Type != Box.Moov) continue;
            foreach (var box in Boxes(s, moov.Content, moov.Content + moov.Length))
            {
                if (box.Type == Box.Pssh) encrypted = true;
                else if (box.Type == Box.Mvex)
                {
                    foreach (var t in Boxes(s, box.Content, box.Content + box.Length))
                    {
                        if (t.Type != Box.Trex || t.Length < 24) continue;
                        var c = s.AsSpan(t.Content);
                        trex[BinaryPrimitives.ReadUInt32BigEndian(c[4..])] = (BinaryPrimitives.ReadUInt32BigEndian(c[12..]), BinaryPrimitives.ReadUInt32BigEndian(c[16..]));
                    }
                }
                else if (box.Type == Box.Trak && found == null)
                {
                    var track = ReadTrak(s, box.Content, box.Content + box.Length, ref encrypted, ref refused);
                    if (track != null) found = track;
                }
            }
        }

        if (encrypted) throw new NaviRadioException(NaviRadioProblem.Encrypted, "encrypted fMP4 (DRM), not relayed");
        if (found == null) throw new NaviRadioException(NaviRadioProblem.Unsupported, refused != null ? $"audio the relay can't hand on ({refused})" : "fMP4 without an AAC or MP3 track");
        if (trex.TryGetValue(found.TrackId, out var defaults))
        {
            found.DefaultDuration = defaults.Duration;
            found.DefaultSize = defaults.Size;
        }

        return found;
    }

    private static Fmp4Track? ReadTrak(byte[] s, int from, int to, ref bool encrypted, ref string? refused)
    {
        uint trackId = 0;
        bool sound = false;
        Fmp4Track? track = null;
        foreach (var box in Boxes(s, from, to))
        {
            if (box.Type == Box.Tkhd && box.Length >= 24)
            {
                int version = s[box.Content];
                trackId = BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(box.Content + (version == 1 ? 20 : 12)));
            }
            else if (box.Type == Box.Mdia)
            {
                foreach (var m in Boxes(s, box.Content, box.Content + box.Length))
                {
                    if (m.Type == Box.Hdlr && m.Length >= 12) sound = BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(m.Content + 8)) == Box.Soun;
                    if (m.Type != Box.Minf) continue;
                    foreach (var stbl in Boxes(s, m.Content, m.Content + m.Length))
                    {
                        if (stbl.Type != Box.Stbl) continue;
                        foreach (var stsd in Boxes(s, stbl.Content, stbl.Content + stbl.Length))
                        {
                            if (stsd.Type != Box.Stsd || stsd.Length < 8) continue;
                            foreach (var entry in Boxes(s, stsd.Content + 8, stsd.Content + stsd.Length))
                            {
                                track ??= SampleEntry(s, entry.Type, entry.Content, entry.Length, ref encrypted, ref refused);
                            }
                        }
                    }
                }
            }
        }

        if (!sound || track == null) return null;
        track.TrackId = trackId;
        return track;
    }

    private static Fmp4Track? SampleEntry(byte[] s, uint type, int content, int length, ref bool encrypted, ref string? refused)
    {
        if (type == Box.Enca)
        {
            encrypted = true;
            return null;
        }

        if (type == Box.DotMp3) return new Fmp4Track { Codec = NaviRadioCodec.Mpeg };
        if (type != Box.Mp4a)
        {
            refused ??= System.Text.Encoding.ASCII.GetString(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(type)));
            return null;
        }

        if (length < 28) return null;
        int version = BinaryPrimitives.ReadUInt16BigEndian(s.AsSpan(content + 8));
        int children = content + 28 + (version == 1 ? 16 : version == 2 ? 36 : 0);
        foreach (var box in Boxes(s, children, content + length))
        {
            if (box.Type == Box.Sinf) encrypted = true;
            if (box.Type != Box.Esds || box.Length < 4) continue;
            var track = Esds(s.AsSpan(box.Content + 4, box.Length - 4), ref refused);
            if (track != null) return track;
        }

        return null;
    }

    private static int DescriptorLength(ReadOnlySpan<byte> s, ref int i)
    {
        int length = 0;
        for (int n = 0; n < 4 && i < s.Length; n++)
        {
            byte b = s[i++];
            length = (length << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) break;
        }

        return length;
    }

    private static Fmp4Track? Esds(ReadOnlySpan<byte> s, ref string? refused)
    {
        int i = 0;
        if (i >= s.Length || s[i++] != 0x03) return null;
        DescriptorLength(s, ref i);
        if (i + 3 > s.Length) return null;
        int flags = s[i + 2];
        i += 3;
        if ((flags & 0x80) != 0) i += 2;
        if ((flags & 0x40) != 0 && i < s.Length) i += 1 + s[i];
        if ((flags & 0x20) != 0) i += 2;
        if (i >= s.Length || s[i++] != 0x04) return null;
        int configLength = DescriptorLength(s, ref i);
        int configEnd = Math.Min(s.Length, i + configLength);
        if (i + 13 > configEnd) return null;
        int objectType = s[i];
        i += 13;
        ReadOnlySpan<byte> specific = default;
        if (i < configEnd && s[i] == 0x05)
        {
            i++;
            int specificLength = DescriptorLength(s, ref i);
            specific = s.Slice(i, Math.Max(0, Math.Min(specificLength, configEnd - i)));
        }

        switch (objectType)
        {
            case 0x69 or 0x6B:
                return new Fmp4Track { Codec = NaviRadioCodec.Mpeg };
            case 0x40 or 0x66 or 0x67 or 0x68:
                if (specific.Length < 2)
                {
                    refused ??= "AAC without its configuration";
                    return null;
                }

                if (AudioSpecificConfig(specific, out var config, out string? problem)) return new Fmp4Track { Codec = NaviRadioCodec.Aac, Aac = config };
                refused ??= problem;
                return null;
            default:
                refused ??= $"object type 0x{objectType:X2}";
                return null;
        }
    }

    /// <summary>
    /// The ADTS configuration of an AudioSpecificConfig. HE-AAC (SBR, PS) signalled explicitly goes into ADTS as its
    /// AAC-LC core, as ADTS streams of HE-AAC are made.
    /// </summary>
    public static bool AudioSpecificConfig(ReadOnlySpan<byte> asc, out NaviAacConfig config, out string? problem)
    {
        config = default;
        problem = null;
        int bit = 0;

        int Bits(ReadOnlySpan<byte> s, int count)
        {
            int value = 0;
            for (int n = 0; n < count; n++, bit++)
            {
                int index = bit >> 3;
                int b = index < s.Length ? (s[index] >> (7 - (bit & 7))) & 1 : 0;
                value = (value << 1) | b;
            }

            return value;
        }

        int ObjectType(ReadOnlySpan<byte> s)
        {
            int type = Bits(s, 5);
            return type == 31 ? 32 + Bits(s, 6) : type;
        }

        int FrequencyIndex(ReadOnlySpan<byte> s)
        {
            int index = Bits(s, 4);
            if (index != 15) return index;
            int frequency = Bits(s, 24);
            return Array.IndexOf(AacRates, frequency);
        }

        int objectType = ObjectType(asc);
        int frequencyIndex = FrequencyIndex(asc);
        int channels = Bits(asc, 4);
        if (objectType is 5 or 29)
        {
            FrequencyIndex(asc);
            objectType = ObjectType(asc);
        }

        if (objectType is < 1 or > 4)
        {
            problem = objectType == 42 ? "xHE-AAC (USAC)" : $"AAC object type {objectType}";
            return false;
        }

        if (frequencyIndex is < 0 or >= 13)
        {
            problem = "AAC at an unusual sampling rate";
            return false;
        }

        if (channels is < 1 or > 7)
        {
            problem = "AAC with a channel layout of its own";
            return false;
        }

        config = new NaviAacConfig(objectType - 1, frequencyIndex, channels);
        return true;
    }

    /// <summary>The samples of the audio track in the fragments (moof + mdat) of a segment</summary>
    public static void Fragments(ReadOnlySpan<byte> span, Fmp4Track track, NaviAudioBuffer output, long rangeOffset = 0)
    {
        var s = span.ToArray();
        foreach (var moof in Boxes(s, 0, s.Length))
        {
            if (moof.Type != Box.Moof) continue;
            foreach (var traf in Boxes(s, moof.Content, moof.Content + moof.Length))
            {
                if (traf.Type != Box.Traf) continue;
                uint trackId = 0;
                long baseOffset = moof.Start;
                uint defaultSize = track.DefaultSize;
                bool ours = false;
                long next = -1;
                foreach (var box in Boxes(s, traf.Content, traf.Content + traf.Length))
                {
                    var c = s.AsSpan(box.Content, box.Length);
                    if (box.Type == Box.Senc) throw new NaviRadioException(NaviRadioProblem.Encrypted, "encrypted fMP4 samples (senc), not relayed");
                    if (box.Type == Box.Tfhd && c.Length >= 8)
                    {
                        int flags = (c[1] << 16) | (c[2] << 8) | c[3];
                        trackId = BinaryPrimitives.ReadUInt32BigEndian(c[4..]);
                        ours = trackId == track.TrackId || track.TrackId == 0;
                        int at = 8;
                        if ((flags & 0x01) != 0 && at + 8 <= c.Length)
                        {
                            baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(c[at..]) - rangeOffset;
                            at += 8;
                        }

                        if ((flags & 0x02) != 0) at += 4;
                        if ((flags & 0x08) != 0) at += 4;
                        if ((flags & 0x10) != 0 && at + 4 <= c.Length) defaultSize = BinaryPrimitives.ReadUInt32BigEndian(c[at..]);
                    }
                    else if (box.Type == Box.Trun && ours && c.Length >= 8)
                    {
                        int flags = (c[1] << 16) | (c[2] << 8) | c[3];
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(c[4..]);
                        int at = 8;
                        long position = next >= 0 ? next : baseOffset;
                        if ((flags & 0x01) != 0 && at + 4 <= c.Length)
                        {
                            position = baseOffset + BinaryPrimitives.ReadInt32BigEndian(c[at..]);
                            at += 4;
                        }

                        if ((flags & 0x04) != 0) at += 4;
                        int perSample = ((flags & 0x100) != 0 ? 4 : 0) + ((flags & 0x200) != 0 ? 4 : 0) + ((flags & 0x400) != 0 ? 4 : 0) + ((flags & 0x800) != 0 ? 4 : 0);
                        for (uint n = 0; n < count && at + perSample <= c.Length; n++)
                        {
                            int field = at + ((flags & 0x100) != 0 ? 4 : 0);
                            uint size = (flags & 0x200) != 0 ? BinaryPrimitives.ReadUInt32BigEndian(c[field..]) : defaultSize;
                            at += perSample;
                            if (size == 0 || position < 0 || position + size > s.Length) break;
                            var sample = s.AsSpan((int)position, (int)size);
                            if (track.Codec == NaviRadioCodec.Aac) output.AddRawAac(sample, track.Aac);
                            else Frames(sample, NaviRadioCodec.Mpeg, output);
                            position += size;
                        }

                        next = position;
                    }
                }
            }
        }
    }
}

/// <summary>The audio track of fragmented MP4</summary>
public sealed class Fmp4Track
{
    public uint TrackId { get; set; }
    public NaviRadioCodec Codec { get; init; }
    public NaviAacConfig Aac { get; init; }
    public uint DefaultDuration { get; set; }
    public uint DefaultSize { get; set; }
}
