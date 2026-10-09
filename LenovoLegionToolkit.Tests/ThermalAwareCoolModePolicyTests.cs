using System;
using System.IO;
using System.Text.Json;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class ThermalAwareCoolModePolicyTests
{
    // A deliberately hot machine: at full power/low fan both dies blow past any sane target.
    private static ThermalModel HotModel() => new()
    {
        CpuTempCoeffs = [45, 0.5, -2, 0.2],
        GpuTempCoeffs = [40, 0.5, -2, 0.2],
        CpuThrottleTemperature = 95,
        GpuThrottleTemperature = 95,
        AmbientTemperature = 22,
        SampleCount = 20
    };

    private static string WriteModel(ThermalModel model)
    {
        var path = Path.Combine(Path.GetTempPath(), $"thermal_{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(model));
        return path;
    }

    private static CoolModeConfig CoolBalanced() =>
        PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool), new CoolModeConfig());

    [Fact]
    public void WithModel_ProactivelyRampsFan_AndTrimsHotDiePower()
    {
        var path = WriteModel(HotModel());
        try
        {
            var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), path);
            Assert.True(policy.HasModel);

            var config = CoolBalanced();
            var current = new CoolModeActuators(FanLevel: 2, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
            // CPU loaded hot, GPU idle.
            var readings = new CoolModeReadings(CpuTemperature: 85, GpuTemperature: 55, CpuUtilization: 95, GpuUtilization: 10);

            var next = policy.Decide(readings, current, config);

            Assert.True(next.FanLevel > current.FanLevel);          // proactive fan ramp
            Assert.True(next.CpuPowerLimitPercent < 100);           // hot CPU trimmed before throttling
            Assert.True(next.GpuPowerLimitPercent < 100);            // idle GPU follows Balanced demand cap
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void NoModel_FallsBackToHeuristic()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.json");
        var fallback = new HeuristicCoolModePolicy();
        var policy = new ThermalAwareCoolModePolicy(fallback, missing);

        Assert.False(policy.HasModel);

        var config = CoolBalanced();
        var current = new CoolModeActuators(4, 100, 100);
        var readings = new CoolModeReadings(90, 90, 90, 90);

        Assert.Equal(fallback.Decide(readings, current, config), policy.Decide(readings, current, config));
    }

    [Fact]
    public void Critical_DefersToFallbackEmergency()
    {
        var path = WriteModel(HotModel());
        try
        {
            var fallback = new HeuristicCoolModePolicy();
            var policy = new ThermalAwareCoolModePolicy(fallback, path);

            var config = CoolBalanced();
            var current = new CoolModeActuators(5, 100, 100);
            var readings = new CoolModeReadings(config.CriticalTemperature + 2, config.CriticalTemperature + 2, 100, 100);

            var next = policy.Decide(readings, current, config);

            Assert.Equal(fallback.Decide(readings, current, config), next);
            Assert.Equal(config.MaxFanLevel, next.FanLevel);
            Assert.True(next.CpuPowerLimitPercent < 100);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void StaysWithinSafetyEnvelope()
    {
        var path = WriteModel(HotModel());
        try
        {
            var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), path);
            var config = CoolBalanced();
            var actuators = new CoolModeActuators(config.MinFanLevel, 100, 100);

            for (var i = 0; i < 50; i++)
            {
                var readings = new CoolModeReadings(88, 84, 95, 80);
                actuators = policy.Decide(readings, actuators, config);
                Assert.InRange(actuators.FanLevel, config.MinFanLevel, config.MaxFanLevel);
                Assert.InRange(actuators.CpuPowerLimitPercent, config.MinPowerPercent, 100);
                Assert.InRange(actuators.GpuPowerLimitPercent, config.MinPowerPercent, 100);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BalancedModerateLoad_ConvergesToConfiguredCeiling_NotMaximum()
    {
        var model = new ThermalModel
        {
            CpuTempCoeffs = [20, 0.1, -1, 0.05],
            GpuTempCoeffs = [20, 0.1, -1, 0.05],
            CpuThrottleTemperature = 95,
            GpuThrottleTemperature = 95,
            SampleCount = 20
        };
        var path = WriteModel(model);
        try
        {
            var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), path);
            var config = CoolBalanced() with
            {
                ModerateLoadPowerLimitPercent = 85,
                FullPowerUtilizationPercent = 85
            };
            var actuators = new CoolModeActuators(2, 100, 100);
            var readings = new CoolModeReadings(60, 58, 50, 45);

            for (var i = 0; i < 3; i++)
                actuators = policy.Decide(readings, actuators, config);

            Assert.Equal(85, actuators.CpuPowerLimitPercent);
            Assert.Equal(85, actuators.GpuPowerLimitPercent);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BalancedHighLoad_CanRestoreFullPower_WhenThermallySafe()
    {
        var model = new ThermalModel
        {
            CpuTempCoeffs = [20, 0.1, -1, 0.05],
            GpuTempCoeffs = [20, 0.1, -1, 0.05],
            CpuThrottleTemperature = 95,
            GpuThrottleTemperature = 95,
            SampleCount = 20
        };
        var path = WriteModel(model);
        try
        {
            var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), path);
            var config = CoolBalanced();
            var actuators = new CoolModeActuators(2, 85, 85);
            var readings = new CoolModeReadings(62, 60, 90, 90);

            for (var i = 0; i < 3; i++)
                actuators = policy.Decide(readings, actuators, config);

            Assert.Equal(100, actuators.CpuPowerLimitPercent);
            Assert.Equal(100, actuators.GpuPowerLimitPercent);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FocusedTargets_DoNotEscalateFan_WhenEachDieIsBelowItsOwnTarget()
    {
        var path = WriteModel(HotModel());
        try
        {
            var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), path);
            var config = PerformanceModeMap.ToConfig(
                new PerformanceMode(ThermalFocus.Gpu, ThermalProfile.Cool),
                new CoolModeConfig { TargetTemperature = 80 });
            var current = new CoolModeActuators(8, 70, 70);
            // CPU target is 74 and GPU target is 86. Both readings are inside their own target band.
            var readings = new CoolModeReadings(72, 82, 30, 30);

            var next = policy.Decide(readings, current, config);

            Assert.True(next.FanLevel <= current.FanLevel);
        }
        finally { File.Delete(path); }
    }
}
