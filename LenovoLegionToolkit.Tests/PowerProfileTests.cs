using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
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
    public void Cool_WithoutGodModeSupport_DisablesCoolMode()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Cool), Ctx(godMode: false));
        Assert.Equal(PowerModeState.Balance, plan.PowerMode);
        Assert.False(plan.CoolMode);
    }

    [Fact]
    public void Cool_OnBattery_RunsCappedCoolMode()
    {
        var plan = PowerProfilePlanner.Plan(PowerProfileDefaults.For(PowerProfileKind.Cool), Ctx(onBattery: true));
        Assert.True(plan.CoolMode);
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

public class CoolModeSignalFilterTests
{
    private static CoolModeReadings R(int cpu, int gpu) => new(cpu, gpu, 50, 50);

    [Fact]
    public void Effective_IsNeverBelowRaw()
    {
        var f = new CoolModeSignalFilter();
        var seq = new[] { 70, 90, 60, 85, 50, 95, 40 };
        foreach (var t in seq)
        {
            var e = f.Update(R(t, t), 4, 12);
            Assert.True(e.CpuTemperature >= t);
            Assert.True(e.GpuTemperature >= t);
        }
    }

    [Fact]
    public void Rising_Temperature_IsAnticipated_WithinBound()
    {
        var f = new CoolModeSignalFilter();
        CoolModeReadings e = default;
        for (var t = 60; t <= 80; t += 4)
            e = f.Update(R(t, 50), 4, 12, maxLookaheadC: 6);

        Assert.True(f.CpuSlope > 0);
        Assert.True(e.CpuTemperature > 80);
        Assert.True(e.CpuTemperature <= 86);
    }

    [Fact]
    public void Falling_Temperature_UsesRaw()
    {
        var f = new CoolModeSignalFilter();
        f.Update(R(90, 90), 4, 12);
        f.Update(R(85, 85), 4, 12);
        var e = f.Update(R(80, 80), 4, 12);
        Assert.Equal(80, e.CpuTemperature);
    }

    [Fact]
    public void InvalidReading_PassesThrough()
    {
        var f = new CoolModeSignalFilter();
        var e = f.Update(R(-1, 70), 4, 12);
        Assert.Equal(-1, e.CpuTemperature);
    }
}

public class CoolModeCeilingTests
{
    private static SensorsData Sensors(int cpuTemp, int gpuTemp) => new(
        new SensorData(40, 100, 3000, 5000, -1, -1, cpuTemp, 100, 3000, 5000),
        new SensorData(40, 100, 1800, 2500, 8000, 12000, gpuTemp, 100, 3000, 5000));

    private static CoolModeSettings Settings()
    {
        var s = new CoolModeSettings();
        s.Store.Enabled = true;
        s.Store.Mode = new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Performance);
        s.Store.Config = new CoolModeConfig();
        return s;
    }

    [Fact]
    public void Clamp_RespectsMaxPowerPercent()
    {
        var c = new CoolModeConfig { MaxPowerPercent = 40, MinPowerPercent = 50 };
        var a = CoolModeMath.Clamp(new CoolModeActuators(3, 100, 100), c);
        Assert.Equal(40, a.CpuPowerLimitPercent);
        Assert.Equal(40, a.GpuPowerLimitPercent);
    }

    [Fact]
    public void DemandCeiling_NeverExceedsMaxPower()
    {
        var c = new CoolModeConfig { MaxPowerPercent = 60, ModerateLoadPowerLimitPercent = 85 };
        Assert.Equal(60, CoolModeMath.DemandPowerCeiling(100, c));
        Assert.Equal(60, CoolModeMath.DemandPowerCeiling(10, c));
    }

    [Fact]
    public async Task DryRun_OnBattery_StaysUnderBatteryCap_EvenWhenCool()
    {
        var godMode = new FakeGodModeController();
        // Cool readings: the heuristic wants to restore power - it must stop at the battery cap.
        var sensors = new FakeSensorsController([Sensors(55, 50)]);
        var controller = new CoolModeController(sensors, godMode, Settings(), new HeuristicCoolModePolicy(),
            new CoolModeDataLogger(Path.GetTempFileName()), FanQuantizer.Default, new StaticCoolModeEnvironment(true, 40));

        var trace = await controller.DryRunAsync(20);

        Assert.All(trace, a =>
        {
            Assert.True(a.CpuPowerLimitPercent <= 40);
            Assert.True(a.GpuPowerLimitPercent <= 40);
        });
    }

    [Fact]
    public async Task DryRun_FanRampDown_IsHeldByHysteresis()
    {
        var godMode = new FakeGodModeController();
        // Hot first (fans up), then cold for a long time (fans should come down, but not every tick).
        var hot = Enumerable.Repeat(Sensors(95, 90), 6);
        var cold = Enumerable.Repeat(Sensors(45, 45), 30);
        var sensors = new FakeSensorsController(hot.Concat(cold).ToArray());
        var controller = new CoolModeController(sensors, godMode, Settings(), new HeuristicCoolModePolicy(),
            new CoolModeDataLogger(Path.GetTempFileName()), FanQuantizer.Default);

        var trace = await controller.DryRunAsync(36);
        var coldTrace = trace.Skip(6).ToList();

        var decreases = coldTrace.Zip(coldTrace.Skip(1), (a, b) => b.FanLevel < a.FanLevel).Count(x => x);
        var peak = trace.Take(6).Max(a => a.FanLevel);

        Assert.True(coldTrace.Last().FanLevel < peak, "fans eventually ramp down");
        // At most one step per FanDownHoldTicks (3) ticks.
        Assert.True(decreases <= coldTrace.Count / 3 + 1);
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
