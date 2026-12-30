using System.Collections.Generic;
using AssettoServer.Server.Ai;

namespace AssettoServer.Tests;

public class AiLaneSpeedTests
{
    private static readonly Dictionary<int, List<float>> Fractions = new() { { 3, [0.0f, 0.25f, 1.0f] } };

    [Test]
    public void ListedLaneCountUsesItsValues()
    {
        Assert.That(AiLaneSpeed.Fraction(0, 3, Fractions), Is.EqualTo(0));
        Assert.That(AiLaneSpeed.Fraction(1, 3, Fractions), Is.EqualTo(0.25f));
        Assert.That(AiLaneSpeed.Fraction(2, 3, Fractions), Is.EqualTo(1));
    }

    [Test]
    public void OtherLaneCountsGetAnEvenGradient()
    {
        Assert.That(AiLaneSpeed.Fraction(1, 2, Fractions), Is.EqualTo(1));
        Assert.That(AiLaneSpeed.Fraction(1, 5, Fractions), Is.EqualTo(0.25f));
        Assert.That(AiLaneSpeed.Fraction(0, 1, Fractions), Is.EqualTo(0));
        Assert.That(AiLaneSpeed.Fraction(-1, 3, Fractions), Is.EqualTo(0));
    }

    [Test]
    public void HeavyModelsAreFoundByPartOfTheName()
    {
        Assert.That(AiLaneSpeed.IsHeavy("izu_ai_03_hino_profia_fw_a_silver", ["Profia"]), Is.True);
        Assert.That(AiLaneSpeed.IsHeavy("izu_ai_08_mazda2", ["profia", ""]), Is.False);
        Assert.That(AiLaneSpeed.IsHeavy("izu_ai_08_mazda2", []), Is.False);
    }

    [Test]
    public void HeavyVehiclesAreCappedByLane()
    {
        Assert.That(AiLaneSpeed.CapHeavy(35, 0, 25, 29), Is.EqualTo(25));
        Assert.That(AiLaneSpeed.CapHeavy(35, 1, 25, 29), Is.EqualTo(29));
        Assert.That(AiLaneSpeed.CapHeavy(20, 1, 25, 29), Is.EqualTo(20));
    }
}
