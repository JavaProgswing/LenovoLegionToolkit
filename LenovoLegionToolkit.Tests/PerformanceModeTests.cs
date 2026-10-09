using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class PerformanceModeTests
{
    private static readonly CoolModeConfig Base = new() { TargetTemperature = 80 };

    [Fact]
    public void Cool_UsesBaseTarget()
    {
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool), Base);
        Assert.Equal(80, cfg.TargetTemperature);
        // Fans step one level at a time now (paced by the controller's dwell) to avoid overshoot.
        Assert.Equal(1, cfg.FanRampUpStep);
    }

    [Fact]
    public void Performance_RidesBelowLearnedThrottle()
    {
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Gpu, ThermalProfile.Performance), Base, throttleTemperature: 88);
        Assert.Equal(88 - PerformanceModeMap.ThrottleMarginC, cfg.TargetTemperature);
        Assert.Equal(1, cfg.FanRampUpStep);
    }

    [Fact]
    public void Performance_NoProfile_UsesFallbackTarget()
    {
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Performance), Base);
        Assert.Equal(PerformanceModeMap.PerformanceTargetTemperature, cfg.TargetTemperature);
    }

    [Fact]
    public void Target_NeverEntersEmergencyBand()
    {
        // A high learned throttle must still clamp below the critical band.
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(ThermalFocus.Cpu, ThermalProfile.Performance), Base, throttleTemperature: 110);
        Assert.True(cfg.TargetTemperature <= Base.CriticalTemperature - 2);
    }

    [Theory]
    [InlineData(ThermalFocus.Cpu, false)]
    [InlineData(ThermalFocus.Gpu, true)]
    [InlineData(ThermalFocus.Balanced, false)]
    public void Focus_SetsFocusAndBackCompatBool(ThermalFocus focus, bool expectedGpuPriority)
    {
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(focus, ThermalProfile.Cool), Base);
        Assert.Equal(focus, cfg.Focus);
        Assert.Equal(expectedGpuPriority, cfg.GpuPriority);
    }

    [Fact]
    public void EffectiveFocus_RespectsExplicitBalancedSelection()
    {
        Assert.Equal(ThermalFocus.Balanced, new CoolModeConfig { Focus = ThermalFocus.Balanced, GpuPriority = true }.EffectiveFocus);
        Assert.Equal(ThermalFocus.Balanced, new CoolModeConfig { Focus = ThermalFocus.Balanced, GpuPriority = false }.EffectiveFocus);
        Assert.Equal(ThermalFocus.Cpu, new CoolModeConfig { Focus = ThermalFocus.Cpu, GpuPriority = true }.EffectiveFocus);
    }

    [Theory]
    [InlineData(ThermalFocus.Balanced, ThermalProfile.Cool, true)]
    [InlineData(ThermalFocus.Balanced, ThermalProfile.Performance, false)]
    [InlineData(ThermalFocus.Cpu, ThermalProfile.Cool, false)]
    [InlineData(ThermalFocus.Gpu, ThermalProfile.Cool, false)]
    public void AdaptivePowerLimits_OnlyApplyToBalancedCool(
        ThermalFocus focus,
        ThermalProfile profile,
        bool expected)
    {
        var cfg = PerformanceModeMap.ToConfig(new PerformanceMode(focus, profile), Base);
        Assert.Equal(expected, cfg.AdaptivePowerLimits);
    }
}
