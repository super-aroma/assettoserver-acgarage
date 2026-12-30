using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Ai;

namespace AssettoServer.Tests;

public class AiTunnelsTests
{
    // 400 m along x, then a bend
    private static readonly List<List<float>> Tunnels = [[0, 10, 0, 400, 14, 0, 600, 16, 100]];

    [TestCase(200, 12, 5, true)]
    [TestCase(200, 12, -12, false)]
    [TestCase(-5, 10, 0, false)]
    [TestCase(3, 10, 0, true)]
    [TestCase(200, 30, 0, false)]
    [TestCase(500, 15, 50, true)]
    [TestCase(610, 16, 105, false)]
    public void PositionsInsideAreFound(float x, float y, float z, bool inside)
        => Assert.That(AiTunnels.IsInside(new Vector3(x, y, z), Tunnels, 9), Is.EqualTo(inside));

    [Test]
    public void LightsFollowTheTunnelWithADelay()
    {
        var lights = new TunnelLights();
        lights.Reset(false);
        lights.Update(true, 1000, 0.5f, 2);
        Assert.That(lights.On, Is.False);
        lights.Update(true, 1500, 0.5f, 2);
        Assert.That(lights.On, Is.True);
        lights.Update(false, 9000, 0.5f, 2);
        Assert.That(lights.On, Is.True);
        // the next tunnel comes before the lights were switched off
        lights.Update(true, 10000, 0.5f, 2);
        lights.Update(false, 11000, 0.5f, 2);
        lights.Update(false, 12900, 0.5f, 2);
        Assert.That(lights.On, Is.True);
        lights.Update(false, 13000, 0.5f, 2);
        Assert.That(lights.On, Is.False);
    }

    [Test]
    public void CarsSpawnedInsideHaveTheirLightsOn()
    {
        var lights = new TunnelLights();
        lights.Reset(true);
        Assert.That(lights.On, Is.True);
    }
}
