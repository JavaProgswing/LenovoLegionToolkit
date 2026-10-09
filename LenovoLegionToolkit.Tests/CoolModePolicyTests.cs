using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CoolModePolicyTests
{
    private static readonly HeuristicCoolModePolicy Policy = new();
    // These tests cover the base temperature policy; adaptive demand caps have dedicated cases below.
    private static readonly CoolModeConfig Config = new() { AdaptivePowerLimits = false };

    [Fact]
    public void OverTarget_RampsFanUpFirst_NotPower()
    {
        var current = new CoolModeActuators(FanLevel: 4, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
        var readings = new CoolModeReadings(CpuTemperature: 90, GpuTemperature: 90, CpuUtilization: 80, GpuUtilization: 80);

        var next = Policy.Decide(readings, current, Config);

        Assert.True(next.FanLevel > current.FanLevel);
        Assert.Equal(100, next.CpuPowerLimitPercent);
        Assert.Equal(100, next.GpuPowerLimitPercent);
    }

    [Fact]
    public void FansMaxed_AndHot_CutsCpuPowerBeforeGpu_GpuPriority()
    {
        var current = new CoolModeActuators(FanLevel: 10, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
        // Hot but below CriticalTemperature so the GPU-priority path runs, not the emergency cut.
        var readings = new CoolModeReadings(CpuTemperature: 90, GpuTemperature: 85, CpuUtilization: 90, GpuUtilization: 90);

        var next = Policy.Decide(readings, current, Config);

        Assert.True(next.CpuPowerLimitPercent < 100); // CPU cut
        Assert.Equal(100, next.GpuPowerLimitPercent);  // GPU protected
    }

    [Fact]
    public void FansMaxed_CpuAtFloor_GpuHotter_ThenCutsGpu()
    {
        var current = new CoolModeActuators(FanLevel: 10, CpuPowerLimitPercent: Config.MinPowerPercent, GpuPowerLimitPercent: 100);
        // GPU hotter, CPU power already at floor, below critical => last-resort GPU cut.
        var readings = new CoolModeReadings(CpuTemperature: 78, GpuTemperature: 90, CpuUtilization: 50, GpuUtilization: 99);

        var next = Policy.Decide(readings, current, Config);

        Assert.Equal(Config.MinPowerPercent, next.CpuPowerLimitPercent); // already at floor
        Assert.True(next.GpuPowerLimitPercent < 100);                    // GPU cut as last resort
    }

    [Fact]
    public void UnderTarget_RestoresGpuPowerFirst_GpuPriority()
    {
        var gpuConfig = Config with { Focus = ThermalFocus.Gpu };
        var current = new CoolModeActuators(FanLevel: 10, CpuPowerLimitPercent: 70, GpuPowerLimitPercent: 70);
        var readings = new CoolModeReadings(CpuTemperature: 60, GpuTemperature: 60, CpuUtilization: 20, GpuUtilization: 20);

        var next = Policy.Decide(readings, current, gpuConfig);

        Assert.True(next.GpuPowerLimitPercent > 70);  // GPU restored first
        Assert.Equal(70, next.CpuPowerLimitPercent);
    }

    [Fact]
    public void AdaptiveBalanced_ModerateLoad_DoesNotRequestMaximumPower()
    {
        var config = PerformanceModeMap.ToConfig(PerformanceMode.Default, new CoolModeConfig
        {
            ModerateLoadPowerLimitPercent = 85,
            FullPowerUtilizationPercent = 85
        });
        var current = new CoolModeActuators(4, 100, 100);
        var readings = new CoolModeReadings(70, 65, 50, 45);

        var next = Policy.Decide(readings, current, config);

        Assert.Equal(85, next.CpuPowerLimitPercent);
        Assert.Equal(85, next.GpuPowerLimitPercent);
    }

    [Fact]
    public void AdaptiveBalanced_HighLoad_ReleasesFullPowerRange()
    {
        var config = PerformanceModeMap.ToConfig(PerformanceMode.Default, new CoolModeConfig
        {
            ModerateLoadPowerLimitPercent = 85,
            FullPowerUtilizationPercent = 85
        });

        Assert.Equal(100, CoolModeMath.DemandPowerCeiling(85, config));
        Assert.Equal(85, CoolModeMath.DemandPowerCeiling(50, config));
        Assert.InRange(CoolModeMath.DemandPowerCeiling(75, config), 86, 99);
    }

    [Fact]
    public void WithinDeadband_HoldsSteady()
    {
        var current = new CoolModeActuators(FanLevel: 6, CpuPowerLimitPercent: 80, GpuPowerLimitPercent: 80);
        var readings = new CoolModeReadings(
            CpuTemperature: Config.TargetTemperature,
            GpuTemperature: Config.TargetTemperature,
            CpuUtilization: 50,
            GpuUtilization: 50);

        var next = Policy.Decide(readings, current, Config);

        Assert.Equal(current, next);
    }

    [Fact]
    public void Critical_MaxesFans_AndCutsBothPowers()
    {
        var current = new CoolModeActuators(FanLevel: 5, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
        var readings = new CoolModeReadings(
            CpuTemperature: Config.CriticalTemperature + 1,
            GpuTemperature: Config.CriticalTemperature + 1,
            CpuUtilization: 100,
            GpuUtilization: 100);

        var next = Policy.Decide(readings, current, Config);

        Assert.Equal(Config.MaxFanLevel, next.FanLevel);
        Assert.True(next.CpuPowerLimitPercent < 100);
        Assert.True(next.GpuPowerLimitPercent < 100);
    }

    [Fact]
    public void NeverCutsPowerBelowFloor()
    {
        var current = new CoolModeActuators(FanLevel: 10, CpuPowerLimitPercent: Config.MinPowerPercent, GpuPowerLimitPercent: Config.MinPowerPercent);
        var readings = new CoolModeReadings(CpuTemperature: 99, GpuTemperature: 99, CpuUtilization: 100, GpuUtilization: 100);

        var next = Policy.Decide(readings, current, Config);

        Assert.True(next.CpuPowerLimitPercent >= Config.MinPowerPercent);
        Assert.True(next.GpuPowerLimitPercent >= Config.MinPowerPercent);
    }

    [Fact]
    public void Converges_HoldsHottestNearTarget_OverManyTicks()
    {
        // Simple plant model: temperature falls with fan level and power cuts.
        var actuators = new CoolModeActuators(FanLevel: 2, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
        var temp = 95;

        for (var i = 0; i < 200; i++)
        {
            var readings = new CoolModeReadings(temp, temp - 5, 90, 85);
            actuators = Policy.Decide(readings, actuators, Config);

            // Cooling response: more fan + less power => lower temp (toy linear model).
            var cooling = (actuators.FanLevel - 2) + (200 - actuators.CpuPowerLimitPercent - actuators.GpuPowerLimitPercent) / 10;
            temp = 95 - cooling;
        }

        Assert.InRange(temp, Config.TargetTemperature - 10, Config.TargetTemperature + Config.Deadband + 2);
    }
}
