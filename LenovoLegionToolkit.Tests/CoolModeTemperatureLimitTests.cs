using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Settings;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CoolModeTemperatureLimitTests
{
    [Theory]
    [InlineData(97, 70, 100, 1, 85, 95, 85)]   // lowers to desired
    [InlineData(97, 70, 100, 1, 110, 95, 95)]  // desired above ceiling -> capped at ceiling
    [InlineData(90, 70, 100, 1, 93, 95, 90)]   // desired above current -> never raised (only-lower)
    [InlineData(85, 70, 100, 1, 80, 95, 80)]   // lowers further
    public void ClampTemperatureLimit_OnlyLowers_AndCaps(int current, int min, int max, int step, int desired, int ceiling, int expected)
    {
        Assert.Equal(expected, CoolModeMath.ClampTemperatureLimit(current, min, max, step, desired, ceiling));
    }

    [Fact]
    public void PerformanceModeMap_SetsCoolerLimits_WithinCeilings()
    {
        var baseCfg = new CoolModeConfig();

        var cool = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool), baseCfg);
        Assert.Equal(PerformanceModeMap.CoolCpuTemperatureLimit, cool.CpuTemperatureLimit);
        Assert.Equal(PerformanceModeMap.CoolGpuTemperatureLimit, cool.GpuTemperatureLimit);

        var perf = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Performance), baseCfg);
        Assert.Equal(PerformanceModeMap.PerformanceCpuTemperatureLimit, perf.CpuTemperatureLimit);
        Assert.Equal(PerformanceModeMap.PerformanceGpuTemperatureLimit, perf.GpuTemperatureLimit);

        // Every profile stays at or below the hard safety ceilings.
        foreach (var cfg in new[] { cool, perf })
        {
            Assert.True(cfg.CpuTemperatureLimit <= cfg.MaxSafeCpuTemperatureLimit);
            Assert.True(cfg.GpuTemperatureLimit <= cfg.MaxSafeGpuTemperatureLimit);
        }
    }

    private static SensorsData Hot(int cpu, int gpu) => new(
        new SensorData(90, 100, 3000, 5000, -1, -1, cpu, 100, 3000, 5000),
        new SensorData(90, 100, 1800, 2500, 8000, 12000, gpu, 100, 3000, 5000));

    [Fact]
    public async Task CoolMode_LowersTemperatureLimit_NeverRaisesAboveOriginal()
    {
        var godMode = new FakeGodModeController(); // preset CPU limit 97, GPU 87
        var settings = new CoolModeSettings();
        settings.Store.Enabled = true;
        settings.Store.Mode = new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool);
        settings.Store.Config = new CoolModeConfig();

        var sensors = new FakeSensorsController([Hot(90, 88)]);
        var controller = new CoolModeController(sensors, godMode, settings,
            new HeuristicCoolModePolicy(), new CoolModeDataLogger(Path.GetTempFileName()), FanQuantizer.Default);

        await controller.DryRunAsync(3);

        var cpu = godMode.AppliedCpuTempLimits.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        var gpu = godMode.AppliedGpuTempLimits.Where(v => v.HasValue).Select(v => v!.Value).ToList();

        Assert.Contains(cpu, v => v <= PerformanceModeMap.CoolCpuTemperatureLimit); // actually lowered
        Assert.Contains(gpu, v => v <= PerformanceModeMap.CoolGpuTemperatureLimit);
        Assert.All(cpu, v => Assert.True(v <= 97)); // never raised above the preset's original
        Assert.All(gpu, v => Assert.True(v <= 87));
    }

    [Fact]
    public void BothModes_ProduceDistinctSafeConfigs()
    {
        var baseCfg = new CoolModeConfig();
        var cool = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool), baseCfg);
        var perf = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Performance), baseCfg);

        // Cool runs cooler than Performance on every lever, so the two modes are meaningfully different.
        Assert.True(cool.CpuTemperatureLimit < perf.CpuTemperatureLimit);
        Assert.True(cool.GpuTemperatureLimit < perf.GpuTemperatureLimit);
        Assert.True(cool.TargetTemperature <= perf.TargetTemperature);

        // Both stay inside the hard safety ceilings regardless of profile.
        foreach (var cfg in new[] { cool, perf })
        {
            Assert.InRange(cfg.CpuTemperatureLimit, 60, cfg.MaxSafeCpuTemperatureLimit);
            Assert.InRange(cfg.GpuTemperatureLimit, 60, cfg.MaxSafeGpuTemperatureLimit);
        }
    }

    [Theory]
    [InlineData(ThermalFocus.Balanced)]
    [InlineData(ThermalFocus.Cpu)]
    [InlineData(ThermalFocus.Gpu)]
    public void EveryFocus_KeepsLimitsUnderCeiling(ThermalFocus focus)
    {
        var baseCfg = new CoolModeConfig();
        foreach (var profile in new[] { ThermalProfile.Cool, ThermalProfile.Performance })
        {
            var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(focus, profile), baseCfg);
            Assert.True(cfg.CpuTemperatureLimit <= cfg.MaxSafeCpuTemperatureLimit);
            Assert.True(cfg.GpuTemperatureLimit <= cfg.MaxSafeGpuTemperatureLimit);
        }
    }
}
