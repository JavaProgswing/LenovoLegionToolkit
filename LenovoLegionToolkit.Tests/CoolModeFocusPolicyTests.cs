using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

/// <summary>Covers the CPU-focus and Balanced branches added to the heuristic policy.</summary>
public class CoolModeFocusPolicyTests
{
    private static readonly HeuristicCoolModePolicy Policy = new();

    [Fact]
    public void CpuFocus_FansMaxed_CutsGpuPowerFirst()
    {
        var config = new CoolModeConfig { Focus = ThermalFocus.Cpu };
        var current = new CoolModeActuators(FanLevel: config.MaxFanLevel, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: 100);
        var readings = new CoolModeReadings(CpuTemperature: 85, GpuTemperature: 88, CpuUtilization: 90, GpuUtilization: 90);

        var next = Policy.Decide(readings, current, config);

        Assert.True(next.GpuPowerLimitPercent < 100); // GPU cut to protect CPU
        Assert.Equal(100, next.CpuPowerLimitPercent);  // CPU power preserved
    }

    [Fact]
    public void CpuFocus_GpuAtFloor_CpuHotter_ThenCutsCpu()
    {
        var config = new CoolModeConfig { Focus = ThermalFocus.Cpu };
        var current = new CoolModeActuators(FanLevel: config.MaxFanLevel, CpuPowerLimitPercent: 100, GpuPowerLimitPercent: config.MinPowerPercent);
        var readings = new CoolModeReadings(CpuTemperature: 90, GpuTemperature: 78, CpuUtilization: 99, GpuUtilization: 50);

        var next = Policy.Decide(readings, current, config);

        Assert.Equal(config.MinPowerPercent, next.GpuPowerLimitPercent); // already floored
        Assert.True(next.CpuPowerLimitPercent < 100);                    // CPU cut as last resort
    }

    [Fact]
    public void Balanced_RestoresCpuPowerFirst()
    {
        var config = new CoolModeConfig { Focus = ThermalFocus.Balanced, GpuPriority = false };
        var current = new CoolModeActuators(FanLevel: config.MaxFanLevel, CpuPowerLimitPercent: 70, GpuPowerLimitPercent: 70);
        var readings = new CoolModeReadings(CpuTemperature: 60, GpuTemperature: 60, CpuUtilization: 20, GpuUtilization: 20);

        var next = Policy.Decide(readings, current, config);

        Assert.True(next.CpuPowerLimitPercent > 70); // CPU restored first under Balanced
        Assert.Equal(70, next.GpuPowerLimitPercent);
    }
}
