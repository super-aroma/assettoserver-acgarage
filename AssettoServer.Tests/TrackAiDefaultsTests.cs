using System.IO;
using AssettoServer.Server.Ai.Configuration;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Tests;

public class TrackAiDefaultsTests
{
    private const string TrackConfig = "Track: test\n#ai: PlayerRadiusMeters: 500\n#ai: MaxSpeedKph: 100\n#ai: DriverTypes:\n#ai:   Normal: { Share: 0.5, LaneBiasMs2: -0.15 }\n# a normal comment\nVersion: 2\n";
    private string _dir = null!;

    [SetUp]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory().FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_dir, true);

    private string Write(string name, string text)
    {
        string path = Path.Join(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Test]
    public void ExtraCfgWinsOverTheTrack()
    {
        var track = TrackAiDefaults.Read(Write("config.yml", TrackConfig));
        var cfg = ACExtraConfiguration.FromFile(Write("extra_cfg.yml", "EnableAi: true\nAiParams:\n  MaxSpeedKph: 90\n  DriverTypes:\n    Normal:\n      Share: 0.4\n---\n!SomePlugin\nA: 1\n"), track);
        Assert.Multiple(() =>
        {
            Assert.That(cfg.EnableAi, Is.True);
            Assert.That(cfg.AiParams.MaxSpeedKph, Is.EqualTo(90));
            Assert.That(cfg.AiParams.PlayerRadiusMeters, Is.EqualTo(500));
            Assert.That(cfg.AiParams.DriverTypes.Normal.Share, Is.EqualTo(0.4f));
            Assert.That(cfg.AiParams.DriverTypes.Normal.LaneBiasMs2, Is.EqualTo(-0.15f));
        });
    }

    [Test]
    public void TrackValuesApplyWithoutAiParams()
    {
        var track = TrackAiDefaults.Read(Write("config.yml", TrackConfig));
        var cfg = ACExtraConfiguration.FromFile(Write("extra_cfg.yml", "EnableAi: true\n"), track);
        Assert.That(cfg.AiParams.PlayerRadiusMeters, Is.EqualTo(500));
    }

    [Test]
    public void TracksWithoutValuesChangeNothing()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TrackAiDefaults.Read(Write("config.yml", "Track: test\n# comment\n")), Is.Null);
            Assert.That(TrackAiDefaults.Read(Path.Join(_dir, "missing.yml")), Is.Null);
        });
    }

    [Test]
    public void BrokenTrackValuesAreIgnored()
    {
        var cfg = ACExtraConfiguration.FromFile(Write("extra_cfg.yml", "AiParams:\n  MaxSpeedKph: 90\n"), "A: [1");
        Assert.That(cfg.AiParams.MaxSpeedKph, Is.EqualTo(90));
    }
}
