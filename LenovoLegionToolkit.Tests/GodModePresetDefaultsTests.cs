using System.Linq;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class GodModePresetDefaultsTests
{
    private static GodModePreset SampleDefault() => new()
    {
        Name = "Default",
        CPULongTermPowerLimit = new StepperValue(45, 30, 90, 5, [], 45),
        CPUTemperatureLimit = new StepperValue(90, 70, 100, 1, [], 90),
        GPUConfigurableTGP = new StepperValue(80, 60, 130, 5, [], 80),
        GPUToCPUDynamicBoost = new StepperValue(2, 0, 0, 0, [0, 1, 2, 3, 4], 2)
    };

    [Fact]
    public void Build_CreatesThreePresets_ActiveIsBalanced()
    {
        var (activeId, presets) = GodModePresetDefaults.Build(SampleDefault());

        Assert.Equal(3, presets.Count);
        Assert.Equal("Balanced", presets[activeId].Name);
        Assert.Contains(presets.Values, p => p.Name == "Quiet");
        Assert.Contains(presets.Values, p => p.Name == "Performance");
    }

    [Fact]
    public void Build_QuietIsLowerThanBalanced_LowerThanPerformance()
    {
        var (_, presets) = GodModePresetDefaults.Build(SampleDefault());

        var quiet = presets.Values.Single(p => p.Name == "Quiet");
        var balanced = presets.Values.Single(p => p.Name == "Balanced");
        var perf = presets.Values.Single(p => p.Name == "Performance");

        Assert.True(quiet.CPULongTermPowerLimit!.Value.Value < balanced.CPULongTermPowerLimit!.Value.Value);
        Assert.True(balanced.CPULongTermPowerLimit!.Value.Value <= perf.CPULongTermPowerLimit!.Value.Value);
        Assert.True(quiet.GPUConfigurableTGP!.Value.Value < perf.GPUConfigurableTGP!.Value.Value);
    }

    [Fact]
    public void Build_AllValuesWithinHardwareBounds()
    {
        var (_, presets) = GodModePresetDefaults.Build(SampleDefault());

        foreach (var p in presets.Values)
        {
            AssertInBounds(p.CPULongTermPowerLimit);
            AssertInBounds(p.CPUTemperatureLimit);
            AssertInBounds(p.GPUConfigurableTGP);
        }
    }

    [Fact]
    public void Build_PerformanceUsesMax_QuietNearMin()
    {
        var (_, presets) = GodModePresetDefaults.Build(SampleDefault());

        var perf = presets.Values.Single(p => p.Name == "Performance");
        var quiet = presets.Values.Single(p => p.Name == "Quiet");

        Assert.Equal(90, perf.CPULongTermPowerLimit!.Value.Value);   // max
        Assert.Equal(40, quiet.CPULongTermPowerLimit!.Value.Value);  // 30 + round(0.2*60 -> /5) = 40
    }

    [Theory]
    [InlineData(0.0, 30)]
    [InlineData(1.0, 90)]
    [InlineData(0.5, 60)]
    public void ScaleStepper_RangeValue_MapsFactor(double factor, int expected)
    {
        var v = GodModePresetDefaults.ScaleStepper(new StepperValue(45, 30, 90, 5, [], 45), factor);
        Assert.Equal(expected, v!.Value.Value);
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(1.0, 4)]
    public void ScaleStepper_DiscreteSteps_PicksByIndex(double factor, int expected)
    {
        var v = GodModePresetDefaults.ScaleStepper(new StepperValue(2, 0, 0, 0, [0, 1, 2, 3, 4], 2), factor);
        Assert.Equal(expected, v!.Value.Value);
    }

    [Fact]
    public void ScaleStepper_Null_ReturnsNull()
    {
        Assert.Null(GodModePresetDefaults.ScaleStepper(null, 0.5));
    }

    private static void AssertInBounds(StepperValue? value)
    {
        if (value is not { } v)
            return;
        if (v.Steps.Length > 0)
            Assert.Contains(v.Value, v.Steps);
        else
            Assert.InRange(v.Value, v.Min, v.Max);
    }
}
