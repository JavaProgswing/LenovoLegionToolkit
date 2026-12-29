using System;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class BatteryUsageLearnerTests
{
    private static readonly Guid Quiet = Guid.NewGuid();
    private static readonly Guid Cool = Guid.NewGuid();
    private static readonly DateTime Start = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    private static BatteryUsage? Run(BatteryUsageLearner learner, Guid id, int fromMinute, int minutes, double watts, BatteryUsage? known = null)
    {
        for (var i = 0; i <= minutes; i++)
            known = learner.Observe(id, true, -watts, Start.AddMinutes(fromMinute + i), known) ?? known;
        return known;
    }

    [Fact]
    public void SteadyDraw_IsLearned_AndGivesRuntime()
    {
        var usage = Run(new(), Quiet, 0, 40, 10);

        Assert.NotNull(usage);
        Assert.Equal(10, usage!.Watts, 3);
        Assert.Equal(5.5, BatteryUsageLearner.FullChargeRuntime(usage, 55)!.Value.TotalHours, 3);
    }

    [Fact]
    public void ShortObservation_IsNotShown() =>
        Assert.Null(BatteryUsageLearner.FullChargeRuntime(Run(new(), Quiet, 0, 10, 10), 55));

    [Fact]
    public void FirstMinutesAfterSwitch_DoNotCount()
    {
        var learner = new BatteryUsageLearner();
        Run(learner, Quiet, 0, 5, 8);

        Assert.Null(learner.Observe(Cool, true, -60, Start.AddMinutes(6), null));
        Assert.Null(learner.Observe(Cool, true, -60, Start.AddMinutes(7), null));
        Assert.NotNull(learner.Observe(Cool, true, -20, Start.AddMinutes(8), null));
    }

    [Fact]
    public void Sleep_ChargerAndMissingReadings_DoNotCount()
    {
        var learner = new BatteryUsageLearner();
        var known = Run(learner, Quiet, 0, 30, 10);

        Assert.Null(learner.Observe(Quiet, true, -10, Start.AddHours(9), known));
        Assert.Null(learner.Observe(Quiet, false, 45, Start.AddHours(9).AddMinutes(1), known));
        Assert.Null(Run(new(), Quiet, 0, 30, 0));
    }

    [Fact]
    public void ChangedHabits_AreFollowed()
    {
        var learner = new BatteryUsageLearner();
        var usage = Run(learner, Quiet, 0, 600, 10);
        usage = Run(learner, Quiet, 601, 900, 20, usage);
        Assert.InRange(usage!.Watts, 18, 20);
    }
}

public class GpuPollingTests
{
    [Theory]
    [InlineData(GPUState.Inactive, true, false)] // let it power off
    [InlineData(GPUState.Inactive, false, true)]
    [InlineData(GPUState.Active, true, true)]
    [InlineData(GPUState.MonitorConnected, true, true)]
    [InlineData(GPUState.PoweredOff, false, false)]
    [InlineData(GPUState.Unknown, false, false)]
    public void ShouldReadGpu(GPUState state, bool onBattery, bool expected) =>
        Assert.Equal(expected, AbstractSensorsController.ShouldReadGpu(state, onBattery));
}

public class ReleaseTagTests
{
    [Theory]
    [InlineData("2.34.0", true, "2.34.0")]
    [InlineData("v2.27.0", true, "2.27.0")]
    [InlineData("nightly", false, "0.0")]
    [InlineData(null, false, "0.0")]
    public void TryParseVersion(string? tag, bool ok, string version)
    {
        Assert.Equal(ok, Update.TryParseVersion(tag, out var parsed));
        Assert.Equal(Version.Parse(version), parsed);
    }
}

public class ShortcutKeyTests
{
    [Theory]
    [InlineData(0x41, KeybindModifiers.None, false)]  // A
    [InlineData(0x41, KeybindModifiers.Shift, false)] // capital A
    [InlineData(0x1B, KeybindModifiers.None, false)]  // Esc
    [InlineData(0x41, KeybindModifiers.Ctrl | KeybindModifiers.Alt, true)]
    [InlineData(0x77, KeybindModifiers.None, true)]   // F8
    public void CanBind(uint key, KeybindModifiers modifiers, bool expected) =>
        Assert.Equal(expected, KeybindMatcher.CanBind(key, modifiers));
}
