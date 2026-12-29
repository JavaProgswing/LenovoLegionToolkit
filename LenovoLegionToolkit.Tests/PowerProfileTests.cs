using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class BatteryTdpLimiterTests
{
    [Fact]
    public void CapStepper_LowersValueAboveCap_ToStepAlignedLimit()
    {
        var v = new StepperValue(100, 40, 140, 5, [], null);
        var capped = BatteryTdpLimiter.CapStepper(v, 40)!.Value;

        // 40 + 100*0.4 = 80 -> exactly on a step.
        Assert.Equal(80, capped.Value);
        Assert.Equal(40, capped.Min);
        Assert.Equal(140, capped.Max);
    }

    [Fact]
    public void CapStepper_RoundsDown_NeverExceedsCap()
    {
        var v = new StepperValue(100, 0, 100, 7, [], null);
        var capped = BatteryTdpLimiter.CapStepper(v, 50)!.Value;
        Assert.True(capped.Value <= 50);
        Assert.Equal(0, capped.Value % 7);
    }

    [Fact]
    public void CapStepper_NeverRaisesValueBelowCap()
    {
        var v = new StepperValue(45, 40, 140, 5, [], null);
        Assert.Equal(45, BatteryTdpLimiter.CapStepper(v, 40)!.Value.Value);
    }

    [Fact]
    public void CapStepper_DiscreteSteps_PicksLargestAllowed()
    {
        var v = new StepperValue(130, 0, 0, 0, [60, 80, 100, 115, 130], null);
        // range 60..130, 40% -> 88 -> largest step <= 88 is 80
        Assert.Equal(80, BatteryTdpLimiter.CapStepper(v, 40)!.Value.Value);
    }

    [Fact]
    public void Cap_Preset_LeavesTemperatureLimitsAlone()
    {
        var preset = new GodModeSettings.GodModeSettingsStore.Preset
        {
            Name = "P",
            CPULongTermPowerLimit = new StepperValue(120, 20, 120, 1, [], null),
            CPUShortTermPowerLimit = new StepperValue(140, 20, 140, 1, [], null),
            GPUConfigurableTGP = new StepperValue(115, 35, 115, 1, [], null),
            CPUTemperatureLimit = new StepperValue(100, 70, 100, 1, [], null)
        };

        var capped = BatteryTdpLimiter.Cap(preset, 25);

        Assert.Equal(45, capped.CPULongTermPowerLimit!.Value.Value);
        Assert.Equal(50, capped.CPUShortTermPowerLimit!.Value.Value);
        Assert.Equal(55, capped.GPUConfigurableTGP!.Value.Value);
        Assert.Equal(100, capped.CPUTemperatureLimit!.Value.Value);
        Assert.Equal("P", capped.Name);
    }

    [Fact]
    public void Cap_NullSteppersStayNull()
    {
        var capped = BatteryTdpLimiter.Cap(new GodModeSettings.GodModeSettingsStore.Preset { Name = "x" }, 40);
        Assert.Null(capped.CPULongTermPowerLimit);
        Assert.Null(capped.GPUConfigurableTGP);
    }
}

public class PowerProfilePlannerTests
{
    private static PowerProfileContext Ctx(bool onBattery = false, bool godMode = true, bool allowCustom = true,
        HybridModeState? hybrid = HybridModeState.On, bool hybridSupported = true, bool allowAll = false) =>
        new(onBattery, godMode, allowAll, allowCustom, 40, hybrid, hybridSupported);

    [Fact]
    public void Performance_OnBattery_DowngradesToBalance()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Performance), Ctx(onBattery: true));
        Assert.Equal(PowerModeState.Balance, plan.PowerMode);
        Assert.NotEmpty(plan.Notes);
    }

    [Fact]
    public void Performance_OnBattery_AllowedWithFlag()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Performance), Ctx(onBattery: true, allowAll: true));
        Assert.Equal(PowerModeState.Performance, plan.PowerMode);
    }

    [Fact]
    public void Custom_OnBattery_IsCapped()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Custom), Ctx(onBattery: true));
        Assert.Equal(PowerModeState.GodMode, plan.PowerMode);
        Assert.Equal(40, plan.BatteryTdpCapPercent);
    }

    [Fact]
    public void Custom_OnAc_IsNotCapped()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Custom), Ctx());
        Assert.Equal(PowerModeState.GodMode, plan.PowerMode);
        Assert.Null(plan.BatteryTdpCapPercent);
    }

    [Fact]
    public void Custom_OnBattery_WhenDisallowed_FallsBackToBalance()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Custom), Ctx(onBattery: true, allowCustom: false));
        Assert.Equal(PowerModeState.Balance, plan.PowerMode);
        Assert.Null(plan.BatteryTdpCapPercent);
    }

    [Fact]
    public void Cool_WithoutCustomModeSupport_TurnsCoolingOff()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Cool), Ctx(godMode: false));
        Assert.Equal(PowerModeState.Balance, plan.PowerMode);
        Assert.Equal(CoolingLevel.Off, plan.Cooling);
    }

    [Fact]
    public void Cool_OnBattery_KeepsCoolingAndCapsPower()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Cool), Ctx(onBattery: true));
        Assert.Equal(CoolingLevel.Cool, plan.Cooling);
        Assert.Equal(PowerModeState.GodMode, plan.PowerMode);
        Assert.Equal(40, plan.BatteryTdpCapPercent);
    }

    [Fact]
    public void BatterySaver_RequestsIgpuOnly()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.BatterySaver), Ctx());
        Assert.Equal(HybridModeState.OnIGPUOnly, plan.Hybrid);
        Assert.Equal(PowerModeState.Quiet, plan.PowerMode);
    }

    [Fact]
    public void Hybrid_FromDgpuOnly_IsSkipped_NoReboot()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.BatterySaver), Ctx(hybrid: HybridModeState.Off));
        Assert.Null(plan.Hybrid);
        Assert.Contains(plan.Notes, n => n.Contains("restart"));
    }

    [Fact]
    public void Hybrid_AlreadyInTarget_NoChange()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.BatterySaver), Ctx(hybrid: HybridModeState.OnIGPUOnly));
        Assert.Null(plan.Hybrid);
    }

    [Fact]
    public void Defaults_CoverEveryKind_WithStableUniqueIds()
    {
        var all = PowerProfileDefaults.All();
        Assert.Equal(Enum.GetValues<PowerProfileKind>().Length, all.Count);
        Assert.Equal(all.Count, all.Select(p => p.Id).Distinct().Count());
        Assert.Equal(PowerProfileDefaults.CoolId, PowerProfileDefaults.For(PowerProfileKind.Cool).Id);
    }
}

public class PowerHistoryTests
{
    [Fact]
    public void Average_UsesOnlyWindow()
    {
        var h = new PowerHistory(TimeSpan.FromMinutes(10));
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0);
        h.Add(t0, -30);
        h.Add(t0.AddMinutes(4), -10);
        h.Add(t0.AddMinutes(5), -20);

        Assert.Equal(-15, h.Average(TimeSpan.FromMinutes(2), t0.AddMinutes(5)));
        Assert.Equal(-20, h.Average(TimeSpan.FromMinutes(10), t0.AddMinutes(5)));
    }

    [Fact]
    public void SignFlip_ClearsHistory()
    {
        var h = new PowerHistory(TimeSpan.FromMinutes(10));
        var t0 = DateTime.Now;
        h.Add(t0, -20);
        h.Add(t0.AddSeconds(2), 45);
        Assert.Equal(1, h.Count);
    }

    [Fact]
    public void Retention_DropsOldSamples()
    {
        var h = new PowerHistory(TimeSpan.FromMinutes(1));
        var t0 = DateTime.Now;
        h.Add(t0, -10);
        h.Add(t0.AddMinutes(2), -12);
        Assert.Equal(1, h.Count);
    }

    [Fact]
    public void EstimateRuntime_FromAverage()
    {
        Assert.Equal(TimeSpan.FromHours(2), PowerHistory.EstimateRuntime(40, -20));
        Assert.Null(PowerHistory.EstimateRuntime(40, 0.1));
        Assert.Null(PowerHistory.EstimateRuntime(40, null));
    }
}

public class PowerCfgParseTests
{
    [Fact]
    public void Parse_TakesLastTwoHexValues()
    {
        const string output = """
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
              Subgroup GUID: 54533251-82be-4824-96c1-47b60b740d00  (Processor power management)
                Power Setting GUID: be337238-0d82-4146-a960-4f3749d470c7  (Processor performance boost mode)
                  Possible Setting Index: 000
                  Possible Setting Friendly Name: Disabled
                Current AC Power Setting Index: 0x00000002
                Current DC Power Setting Index: 0x00000000
            """;
        Assert.Equal((2, 0), PowerCfg.ParseCurrentIndexes(output));
    }

    [Fact]
    public void Parse_LocalizedLabels_StillWork()
    {
        const string output = """
                  Mindestwert: 0x00000000
                  Höchstwert: 0x00000064
                Aktueller Wechselstromindex: 0x00000000
                Aktueller Gleichstromindex: 0x00000032
            """;
        Assert.Equal((0, 50), PowerCfg.ParseCurrentIndexes(output));
    }

    [Fact]
    public void Parse_Garbage_ReturnsNull() => Assert.Null(PowerCfg.ParseCurrentIndexes("Invalid Parameters"));
}
