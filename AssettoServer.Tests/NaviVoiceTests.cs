using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AssettoServer.Network.Http;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Navi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AssettoServer.Tests;

/// <summary>The voice packs of the navi: the folder, the manifest for the script, single clips and sentences joined from them</summary>
public class NaviVoiceTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"acg_navi_voice_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    /// <summary>MPEG-2 layer III frames, 24 kHz mono at 64 kbit/s (192 bytes each): the format of the voice packs. <paramref name="mark"/> fills the frames, to tell clips apart</summary>
    internal static byte[] Mp3(int frames, byte mark = 0)
    {
        byte[] data = new byte[frames * 192];
        for (int f = 0; f < frames; f++)
        {
            data[f * 192] = 0xFF;
            data[f * 192 + 1] = 0xF3;
            data[f * 192 + 2] = 0x84;
            data[f * 192 + 3] = 0xC0;
            // After the side information (9 bytes for mono): never looks like a frame header
            for (int i = 16; i < 192; i++) data[f * 192 + i] = mark;
        }

        return data;
    }

    /// <summary>16 bit mono PCM at 24 kHz, every sample <paramref name="value"/></summary>
    internal static byte[] Wav(int samples, short value = 0, int rate = 24000, bool extraChunk = false)
    {
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        w.Write("RIFF"u8);
        w.Write(0);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        if (extraChunk)
        {
            // An odd-sized chunk before the samples, padded to an even size
            w.Write("LIST"u8);
            w.Write(3);
            w.Write(new byte[] { 1, 2, 3, 0 });
        }

        w.Write("data"u8);
        w.Write(samples * 2);
        for (int i = 0; i < samples; i++) w.Write(value);
        w.Flush();
        byte[] file = memory.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        return file;
    }

    private static byte[] WithTags(byte[] frames, bool infoFrame)
    {
        using var memory = new MemoryStream();
        // ID3v2.3 with 20 bytes of tag
        memory.Write([(byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 20]);
        memory.Write(new byte[20]);
        if (infoFrame)
        {
            byte[] info = Mp3(1);
            "Info"u8.CopyTo(info.AsSpan(4 + 9));
            memory.Write(info);
        }

        memory.Write(frames);
        byte[] tag = new byte[128];
        "TAG"u8.CopyTo(tag);
        memory.Write(tag);
        return memory.ToArray();
    }

    private string Pack(string id, IEnumerable<string> clips, string format = "mp3", string? fallback = null) =>
        NaviScriptFixtureTests.WritePack(_root, id, clips, format, fallback);

    private static NaviService Service(NaviVoice? voice, NaviParams? p = null) =>
        new(p ?? new NaviParams { Enabled = true }, "test_track", false, NaviRoads.Exit().Graph(), null, [], voice);

    private static NaviController Controller(NaviService navi)
    {
        return new NaviController(navi) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    }

    [Test]
    public void Pack_IsAFolderWithAManifestAndClips()
    {
        string folder = Pack("nemo-f1-v1", ["sys.start", "dist.soon", "dir.left"]);
        // Listed without a file, and a file that is not listed: neither is a clip of the pack
        File.Delete(Path.Join(folder, "clips", "dir.left.mp3"));
        File.WriteAllBytes(Path.Join(folder, "clips", "dir.right.mp3"), Mp3(2));
        var pack = NaviVoicePack.Load(folder)!;

        Assert.Multiple(() =>
        {
            Assert.That(pack.Id, Is.EqualTo("nemo-f1-v1"), "the name of the folder");
            Assert.That(pack.Name, Is.EqualTo("標準（合成音声）"));
            Assert.That((pack.Language, pack.Credit, pack.Version, pack.Format), Is.EqualTo(("ja", "VOICEVOX Nemo", 1, "mp3")));
            Assert.That(pack.Clips.Keys, Is.EquivalentTo(new[] { "sys.start", "dist.soon" }));
            Assert.That(pack.Clips["sys.start"], Is.EqualTo(900 + 9 * 40), "milliseconds of the manifest");
            Assert.That(pack.ContentType, Is.EqualTo("audio/mpeg"));
            Assert.That(pack.Revision, Has.Length.EqualTo(16));
            Assert.That(pack.ClipPath("sys.start"), Is.EqualTo(Path.Join(folder, "clips", "sys.start.mp3")));

            Assert.That(NaviVoicePack.Load(Path.Join(_root, "nothing")), Is.Null);
            Assert.That(NaviVoicePack.IsClipId("jct.edobashi"), Is.True);
            Assert.That(NaviVoicePack.IsClipId("rem.km.15"), Is.True);
            Assert.That(NaviVoicePack.IsClipId("../manifest"), Is.False);
            Assert.That(NaviVoicePack.IsClipId("a..b"), Is.False);
            Assert.That(NaviVoicePack.IsClipId("A.b"), Is.False, "lower case only, as the list of the design");
            Assert.That(NaviVoicePack.IsClipId(""), Is.False);
            Assert.That(NaviVoicePack.IsPackId(".."), Is.False);
            Assert.That(NaviVoicePack.IsPackId("nemo-f1-v1"), Is.True);
        });

        // A changed clip is another revision: addresses with the old one are not served from a cache for good
        File.WriteAllBytes(Path.Join(folder, "clips", "sys.start.mp3"), Mp3(9));
        Assert.That(NaviVoicePack.Load(folder)!.Revision, Is.Not.EqualTo(pack.Revision));

        File.WriteAllText(Path.Join(folder, "manifest.json"), "{ not json");
        Assert.That(NaviVoicePack.Load(folder), Is.Null, "a broken manifest is no pack, not an error");
    }

    [Test]
    public void Server_PicksThePackOfItsSettingsOrTheDefault()
    {
        Assert.That(new NaviVoice([_root, Path.Join(_root, "missing")], "").Pack, Is.Null, "no pack: guidance without a voice");

        Pack("zeta", ["sys.start"]);
        Pack("alpha", ["sys.start"]);
        Assert.That(new NaviVoice([_root], "").Pack!.Id, Is.EqualTo("alpha"), "the first by name");
        Pack("default", ["sys.start"]);

        string second = Path.Join(_root, "second");
        NaviScriptFixtureTests.WritePack(second, "default", ["sys.start", "dir.left"]);
        NaviScriptFixtureTests.WritePack(second, "extra", ["sys.start"]);
        var voice = new NaviVoice([_root, second], "");

        Assert.Multiple(() =>
        {
            Assert.That(voice.Pack!.Id, Is.EqualTo("default"));
            Assert.That(voice.Pack.Clips, Has.Count.EqualTo(1), "the owner's folder hides the shipped pack of the same name");
            Assert.That(voice.Packs.Select(p => p.Id), Is.EquivalentTo(new[] { "alpha", "default", "zeta", "extra" }));
            Assert.That(new NaviVoice([_root], "zeta").Pack!.Id, Is.EqualTo("zeta"));
            Assert.That(new NaviVoice([_root], "nothing").Pack, Is.Null, "a pack that is not there is not replaced by another voice");
            Assert.That(voice.Find("../default"), Is.Null);
        });
    }

    [Test]
    public void Sentence_IsItsClipsJoinedWithoutTagsOrInfoFrames()
    {
        string folder = Pack("default", ["dist.soon", "br.fork", "dir.right", "sys.start"]);
        File.WriteAllBytes(Path.Join(folder, "clips", "dist.soon.mp3"), WithTags(Mp3(3, 1), infoFrame: true));
        File.WriteAllBytes(Path.Join(folder, "clips", "br.fork.mp3"), WithTags(Mp3(2, 2), infoFrame: false));
        File.WriteAllBytes(Path.Join(folder, "clips", "dir.right.mp3"), Mp3(4, 3));
        var voice = new NaviVoice([_root], "");
        var pack = voice.Pack!;

        byte[] said = voice.Say(pack, ["dist.soon", "br.fork", "dir.right"])!;

        Assert.Multiple(() =>
        {
            Assert.That(said, Has.Length.EqualTo((3 + 2 + 4) * 192), "the audio frames only");
            Assert.That(said, Is.EqualTo(Mp3(3, 1).Concat(Mp3(2, 2)).Concat(Mp3(4, 3)).ToArray()));
            for (int at = 0; at < said.Length; at += 192) Assert.That(NaviAudio.FrameLength(said.AsSpan(at)), Is.EqualTo(192), $"a frame at {at}");
            Assert.That(voice.Say(pack, ["dist.soon", "br.fork", "dir.right"]), Is.SameAs(said), "kept for the next player");

            Assert.That(voice.Say(pack, ["dist.soon", "dir.left"]), Is.Null, "a clip the pack lacks: the script says the fallback of the sentence");
            Assert.That(voice.Say(pack, []), Is.Null);
            Assert.That(voice.Say(pack, ["dist.soon", "../../secret"]), Is.Null);
            Assert.That(voice.Say(pack, Enumerable.Repeat("dist.soon", NaviVoice.MaxSentenceClips).ToList()), Is.Not.Null);
            Assert.That(voice.Say(pack, Enumerable.Repeat("dist.soon", NaviVoice.MaxSentenceClips + 1).ToList()), Is.Null);

            // What is no MP3 file is passed on as it is rather than cut
            Assert.That(NaviAudio.Mp3Frames("not audio"u8).ToArray(), Is.EqualTo("not audio"u8.ToArray()));
            Assert.That(NaviAudio.FrameLength([0xFF, 0xFB, 0x90, 0x00]), Is.EqualTo(417), "MPEG-1, 128 kbit/s at 44.1 kHz");
            Assert.That(NaviAudio.FrameLength([0xFF, 0xFB, 0xF0, 0x00]), Is.EqualTo(0), "no such bitrate");
        });
    }

    [Test]
    public void WavPack_JoinsTheSamplesUnderOneHeader()
    {
        string folder = Pack("default", ["dist.soon", "dir.right", "sys.start"], "wav");
        File.WriteAllBytes(Path.Join(folder, "clips", "dist.soon.wav"), Wav(100, 11, extraChunk: true));
        File.WriteAllBytes(Path.Join(folder, "clips", "dir.right.wav"), Wav(50, 22));
        File.WriteAllBytes(Path.Join(folder, "clips", "sys.start.wav"), Wav(50, 33, rate: 48000));
        var voice = new NaviVoice([_root], "");
        var pack = voice.Pack!;

        byte[] said = voice.Say(pack, ["dist.soon", "dir.right"])!;

        Assert.Multiple(() =>
        {
            Assert.That(pack.Format, Is.EqualTo("wav"));
            Assert.That(pack.ContentType, Is.EqualTo("audio/wav"));
            Assert.That(said, Has.Length.EqualTo(44 + 150 * 2));
            Assert.That(Encoding.ASCII.GetString(said, 0, 4) + Encoding.ASCII.GetString(said, 8, 8), Is.EqualTo("RIFFWAVEfmt "));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(said.AsSpan(4)), Is.EqualTo(said.Length - 8));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(said.AsSpan(24)), Is.EqualTo(24000));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(said.AsSpan(40)), Is.EqualTo(300), "the samples of both clips");
            Assert.That(BinaryPrimitives.ReadInt16LittleEndian(said.AsSpan(44)), Is.EqualTo(11));
            Assert.That(BinaryPrimitives.ReadInt16LittleEndian(said.AsSpan(44 + 200)), Is.EqualTo(22));
            Assert.That(voice.Say(pack, ["dist.soon", "sys.start"]), Is.Null, "another sample rate can't be joined: no sentence rather than noise");
            Assert.That(NaviAudio.JoinWav([Mp3(1)]), Is.Null);
        });
    }

    [Test]
    public void PartialPack_TakesAWholeSentenceFromItsFallback()
    {
        Pack("recorded", ["sys.start", "dist.soon", "dir.right"], fallback: "default");
        string fallback = Pack("default", ["sys.start", "dist.soon", "dir.right", "jct.edobashi"]);
        File.WriteAllBytes(Path.Join(fallback, "clips", "dist.soon.mp3"), Mp3(1, 9));
        File.WriteAllBytes(Path.Join(fallback, "clips", "jct.edobashi.mp3"), Mp3(1, 9));
        File.WriteAllBytes(Path.Join(fallback, "clips", "dir.right.mp3"), Mp3(1, 9));
        var voice = new NaviVoice([_root], "recorded");
        var pack = voice.Pack!;

        using var manifest = JsonDocument.Parse(voice.Manifest(pack));
        Assert.Multiple(() =>
        {
            Assert.That(pack.Fallback, Is.EqualTo("default"));
            Assert.That(voice.ClipCount(pack), Is.EqualTo(4));
            Assert.That(manifest.RootElement.GetProperty("clips").EnumerateObject().Select(c => c.Name), Is.EquivalentTo(new[] { "sys.start", "dist.soon", "dir.right", "jct.edobashi" }));
            Assert.That(voice.Say(pack, ["dist.soon", "dir.right"])![16], Is.EqualTo(0), "the pack's own voice when it has the whole sentence");
            byte[] named = voice.Say(pack, ["dist.soon", "jct.edobashi", "dir.right"])!;
            Assert.That(new[] { named[16], named[192 + 16], named[384 + 16] }, Is.All.EqualTo(9), "never two voices in one sentence");
            Assert.That(voice.ClipFile(pack, "jct.edobashi"), Is.EqualTo(Path.Join(fallback, "clips", "jct.edobashi.mp3")));
            Assert.That(voice.ClipFile(pack, "sys.start"), Is.EqualTo(Path.Join(pack.Folder, "clips", "sys.start.mp3")));
            Assert.That(voice.ClipFile(pack, "tw.ueno"), Is.Null);
        });
    }

    [Test]
    public void Endpoints_ServeTheManifestClipsAndSentences()
    {
        Pack("default", ["sys.start", "dist.soon", "dir.right"]);
        var voice = new NaviVoice([_root], "");
        var pack = voice.Pack!;
        var navi = Service(voice);

        var controller = Controller(navi);
        var manifest = (FileContentResult)controller.GetVoiceManifest("default", pack.Revision);
        string cacheByRevision = controller.Response.Headers.CacheControl.ToString();
        controller = Controller(navi);
        var lua = (FileContentResult)controller.GetVoiceManifest("default", null, "lua");
        string cacheWithout = controller.Response.Headers.CacheControl.ToString();
        controller = Controller(navi);
        var clip = controller.GetVoiceClip("default", "dist.soon.mp3", pack.Revision);
        controller = Controller(navi);
        var said = controller.GetSentence("default", "dist.soon,dir.right.mp3", pack.Revision);
        string saidCache = controller.Response.Headers.CacheControl.ToString();

        using var json = JsonDocument.Parse(manifest.FileContents);
        Assert.Multiple(() =>
        {
            Assert.That(manifest.ContentType, Is.EqualTo("application/json"));
            Assert.That(json.RootElement.GetProperty("id").GetString(), Is.EqualTo("default"));
            Assert.That(json.RootElement.GetProperty("rev").GetString(), Is.EqualTo(pack.Revision));
            Assert.That(json.RootElement.GetProperty("format").GetString(), Is.EqualTo("mp3"));
            Assert.That(json.RootElement.GetProperty("clips").GetProperty("dist.soon").GetInt32(), Is.EqualTo(900 + 9 * 40));
            Assert.That(cacheByRevision, Does.Contain("immutable"));
            Assert.That(cacheWithout, Is.EqualTo("no-cache"));
            Assert.That(lua.ContentType, Is.EqualTo("text/x-lua"));
            Assert.That(Encoding.UTF8.GetString(lua.FileContents), Does.StartWith("{id=\"default\"").And.Contain("[\"dist.soon\"]=1260"));

            Assert.That(clip, Is.InstanceOf<PhysicalFileResult>());
            Assert.That(((PhysicalFileResult)clip).ContentType, Is.EqualTo("audio/mpeg"));
            Assert.That(((PhysicalFileResult)clip).FileName, Is.EqualTo(Path.GetFullPath(pack.ClipPath("dist.soon"))));
            Assert.That(((PhysicalFileResult)clip).EnableRangeProcessing, Is.True);

            Assert.That(said, Is.InstanceOf<FileContentResult>());
            Assert.That(((FileContentResult)said).ContentType, Is.EqualTo("audio/mpeg"));
            Assert.That(((FileContentResult)said).FileContents, Has.Length.EqualTo(8 * 192));
            Assert.That(saidCache, Does.Contain("max-age=31536000"));
            Assert.That(Controller(navi).GetSentenceByQuery("default", "dist.soon,dir.right"), Is.InstanceOf<FileContentResult>(), "the address of the design");
            Assert.That(Controller(navi).GetSentenceByQuery(null, "sys.start"), Is.InstanceOf<FileContentResult>(), "the server's pack when none is named");
            Assert.That(Controller(navi).GetVoiceCredits("default"), Is.InstanceOf<PhysicalFileResult>());

            // What is not there, or not a clip of the pack
            Assert.That(Controller(navi).GetVoiceClip("default", "dir.left.mp3"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetVoiceClip("default", "dist.soon.wav"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetVoiceClip("default", "dist.soon,dir.right.mp3"), Is.InstanceOf<NotFoundResult>(), "one clip, not a sentence");
            Assert.That(Controller(navi).GetVoiceClip("default", "..%2Fmanifest.json"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetVoiceClip("other", "dist.soon.mp3"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetSentence("default", "dist.soon,dir.left.mp3"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetSentence("default", "dist.soon"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(navi).GetVoiceManifest("other"), Is.InstanceOf<NotFoundResult>());

            // Without a pack, and with the navi off
            var silent = Service(new NaviVoice([Path.Join(_root, "none")], ""));
            Assert.That(Controller(silent).GetVoiceManifest("default"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(silent).GetSentence("default", "sys.start.mp3"), Is.InstanceOf<NotFoundResult>());
            var off = Service(voice, new NaviParams());
            Assert.That(Controller(off).GetVoiceManifest("default"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(off).GetVoiceClip("default", "dist.soon.mp3"), Is.InstanceOf<NotFoundResult>());
            Assert.That(Controller(off).GetSentence("default", "dist.soon.mp3"), Is.InstanceOf<NotFoundResult>());
        });
    }

    [Test]
    public void Info_NamesThePackAndTheRadioStations()
    {
        Pack("default", ["sys.start", "dist.soon"]);
        var voice = new NaviVoice([_root], "");
        using var with = JsonDocument.Parse(Service(voice).Info());
        using var without = JsonDocument.Parse(Service(null).Info());
        using var elsewhere = JsonDocument.Parse(Service(voice, new NaviParams { Enabled = true, VoiceBaseUrl = "https://cdn.example.test/voice/", Radio = false }).Info());
        using var own = JsonDocument.Parse(Service(null, new NaviParams
        {
            Enabled = true, RadioStations = [new NaviRadioStation { Name = "", Url = "https://example.test/live.mp3" }, new NaviRadioStation { Name = "no address" }]
        }).Info());

        Assert.Multiple(() =>
        {
            var v = with.RootElement.GetProperty("voice");
            Assert.That(with.RootElement.GetProperty("features").GetProperty("voice").GetBoolean(), Is.True);
            Assert.That(v.GetProperty("available").GetBoolean(), Is.True);
            Assert.That(v.GetProperty("pack").GetString(), Is.EqualTo("default"));
            Assert.That(v.GetProperty("url").GetString(), Is.Empty, "this server");
            Assert.That(v.GetProperty("format").GetString(), Is.EqualTo("mp3"));
            Assert.That(v.GetProperty("rev").GetString(), Is.EqualTo(voice.Pack!.Revision));
            Assert.That(v.GetProperty("clips").GetInt32(), Is.EqualTo(2));
            Assert.That(v.GetProperty("say").GetBoolean(), Is.True);
            Assert.That(v.GetProperty("maxClips").GetInt32(), Is.EqualTo(12));
            Assert.That(v.GetProperty("credit").GetString(), Is.EqualTo("VOICEVOX Nemo"));
            Assert.That(v.GetProperty("name").GetString(), Is.EqualTo("標準（合成音声）"));

            Assert.That(without.RootElement.GetProperty("features").GetProperty("voice").GetBoolean(), Is.False);
            Assert.That(without.RootElement.GetProperty("voice").GetProperty("available").GetBoolean(), Is.False);
            Assert.That(without.RootElement.GetProperty("voice").TryGetProperty("rev", out _), Is.False);

            Assert.That(elsewhere.RootElement.GetProperty("voice").GetProperty("url").GetString(), Is.EqualTo("https://cdn.example.test/voice"));
            Assert.That(elsewhere.RootElement.GetProperty("voice").GetProperty("say").GetBoolean(), Is.False, "only this server joins sentences");
            Assert.That(elsewhere.RootElement.GetProperty("radio").GetArrayLength(), Is.EqualTo(0), "the radio switched off");

            // J1 Radio unless the owner names stations
            var radio = with.RootElement.GetProperty("radio").EnumerateArray().ToArray();
            Assert.That(radio.Select(s => s.GetProperty("name").GetString()), Is.EqualTo(new[] { "J1 HITS", "J1 GOLD", "J1 XTRA" }));
            Assert.That(radio.Select(s => s.GetProperty("url").GetString()), Is.All.StartsWith("https://jenny.torontocast.com:2000/stream/J1"));
            var ownRadio = own.RootElement.GetProperty("radio").EnumerateArray().ToArray();
            Assert.That(ownRadio, Has.Length.EqualTo(1));
            Assert.That(ownRadio[0].GetProperty("name").GetString(), Is.EqualTo("https://example.test/live.mp3"), "a station without a name shows its address");

            Assert.That(with.RootElement.GetProperty("csp").GetProperty("teleport").GetInt32(), Is.EqualTo(2651));
            Assert.That(with.RootElement.GetProperty("csp").GetProperty("ghost").GetInt32(), Is.EqualTo(3424));
        });
    }

    [Test]
    public void SentenceCache_DropsTheOldestWhenItIsFull()
    {
        Pack("default", ["a", "b", "c"]);
        // Clips of 4 frames (768 bytes): room for two sentences of two clips
        var voice = new NaviVoice([_root], "", cacheBytes: 2 * 2 * 768);
        var pack = voice.Pack!;

        byte[] first = voice.Say(pack, ["a", "b"])!;
        byte[] second = voice.Say(pack, ["b", "c"])!;
        Assert.That(voice.Say(pack, ["a", "b"]), Is.SameAs(first));
        voice.Say(pack, ["c", "a"]);

        Assert.Multiple(() =>
        {
            Assert.That(voice.Say(pack, ["a", "b"]), Is.SameAs(first), "used last: kept");
            Assert.That(voice.Say(pack, ["b", "c"]), Is.Not.SameAs(second), "the oldest made room and is joined again");
        });
    }
}
