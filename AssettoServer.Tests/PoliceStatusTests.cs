using AssettoServer.Server.Driving;

namespace AssettoServer.Tests;

/// <summary>The start's police lines: a server owner sees why the police stops nobody</summary>
public class PoliceStatusTests
{
    [Test]
    public void Off_SaysSo()
    {
        var lines = PoliceService.StatusLines(false, 180, true, ["crown_police"], 0);
        Assert.That(lines, Has.Count.EqualTo(1));
        Assert.That(lines[0].Warning, Is.False);
        Assert.That(lines[0].Line, Does.Contain("off"));
    }

    [Test]
    public void NoPoliceSlot_Warns()
    {
        var lines = PoliceService.StatusLines(true, 180, true, [], 0);
        Assert.That(lines.Single().Warning, Is.True);
        Assert.That(lines.Single().Line, Does.Contain("nobody is stopped"));
    }

    [Test]
    public void On_ListsTheCapAndTheSlots()
    {
        var lines = PoliceService.StatusLines(true, 160, true, ["crown_s210_police", "threat_crown_POLICE", "crown_s210_police"], 1);
        Assert.That(lines.Single().Warning, Is.False);
        Assert.That(lines.Single().Line, Does.Contain("above 160 km/h"));
        Assert.That(lines.Single().Line, Does.Contain("3 AI police slots (crown_s210_police x2, threat_crown_POLICE)"));
        Assert.That(lines.Single().Line, Does.Contain("1 police player slots"));
    }

    [Test]
    public void DriverTypesOff_WarnsThatTheAiPoliceIsNormalTraffic()
    {
        var lines = PoliceService.StatusLines(true, 180, false, ["crown_s210_police"], 0);
        Assert.That(lines, Has.Count.EqualTo(2));
        Assert.That(lines[1].Warning, Is.True);
        Assert.That(lines[1].Line, Does.Contain("normal traffic"));
    }
}
