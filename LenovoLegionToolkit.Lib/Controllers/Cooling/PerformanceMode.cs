using System;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Which die a cool/performance profile favors when it has to trade thermal headroom.
/// This is the "exclusive CPU / exclusive GPU / balanced" selector.
/// </summary>
public enum ThermalFocus
{
    /// <summary>Trim whichever die is hotter; restore CPU first. No bias.</summary>
    Balanced,

    /// <summary>Protect CPU watts: trim GPU power first, restore CPU first.</summary>
    Cpu,

    /// <summary>Protect GPU watts: trim CPU power first, restore GPU first.</summary>
    Gpu
}

/// <summary>How aggressively a profile trades clocks for low temps / quiet fans.</summary>
public enum ThermalProfile
{
    /// <summary>Hold a low target temperature; favor cool/quiet over peak clocks.</summary>
    Cool,

    /// <summary>Hold just under the throttle point; favor sustained performance.</summary>
    Performance
}

/// <summary>
/// The user-facing mode: a <see cref="ThermalFocus"/> (which die wins ties) crossed
/// with a <see cref="ThermalProfile"/> (cool vs performance). It maps purely onto a
/// <see cref="CoolModeConfig"/> so the existing closed loop and the thermal-aware policy
/// honor it with no extra plumbing.
/// </summary>
public readonly record struct PerformanceMode(ThermalFocus Focus, ThermalProfile Profile)
{
    public static readonly PerformanceMode Default = new(ThermalFocus.Balanced, ThermalProfile.Cool);

    public override string ToString() => $"{Focus} / {Profile}";
}

/// <summary>
/// Pure mapping from a <see cref="PerformanceMode"/> to a concrete <see cref="CoolModeConfig"/>.
/// When a learned per-die throttle temperature is supplied, the Performance profile targets
/// just below it instead of a fixed default, so it rides as hot as the silicon allows without
/// actually throttling.
/// </summary>
public static class PerformanceModeMap
{
    /// <summary>Fallback Performance target when no thermal profile has been learned yet.</summary>
    public const int PerformanceTargetTemperature = 88;

    /// <summary>How far below the learned throttle temperature the Performance profile aims.</summary>
    public const int ThrottleMarginC = 4;

    // Desired temperature limits per profile (°C). On machines that throttle to their temperature
    // limit (e.g. LOQ) this is the lever that actually changes steady temperature. The controller's
    // only-lower clamp + safety ceiling mean these can never raise the limit above the user's value.
    public const int CoolCpuTemperatureLimit = 85;
    public const int CoolGpuTemperatureLimit = 80;
    public const int PerformanceCpuTemperatureLimit = 93;
    public const int PerformanceGpuTemperatureLimit = 86;

    public static CoolModeConfig ToConfig(
        PerformanceMode mode,
        CoolModeConfig baseConfig,
        int? throttleTemperature = null)
    {
        var target = mode.Profile switch
        {
            // Cool holds the user's chosen base target; Performance rides just below the learned throttle.
            ThermalProfile.Cool => baseConfig.TargetTemperature,
            ThermalProfile.Performance => throttleTemperature is { } t
                ? t - ThrottleMarginC
                : PerformanceTargetTemperature,
            _ => baseConfig.TargetTemperature
        };

        // Never let a derived target reach the emergency band.
        target = Math.Clamp(target, 60, baseConfig.CriticalTemperature - 2);

        return baseConfig with
        {
            TargetTemperature = target,
            Focus = mode.Focus,
            // Move one fan level at a time. Fans take seconds to change RPM and more to actually cool,
            // so larger per-tick steps overshoot and oscillate; the controller's dwell paces them too.
            FanRampUpStep = 1,
            Deadband = mode.Profile == ThermalProfile.Cool ? 3 : 2,
            // Demand-aware caps are intentionally a Balanced/Cool behavior. Focused and
            // Performance modes keep the full hardware range available by design.
            AdaptivePowerLimits = baseConfig.AdaptivePowerLimits &&
                                  mode.Focus == ThermalFocus.Balanced &&
                                  mode.Profile == ThermalProfile.Cool,
            // Keep GpuPriority consistent with the focus for any code still reading the bool.
            GpuPriority = mode.Focus == ThermalFocus.Gpu,
            // Drive the temperature limit toward a cooler value (the lever the EC honors); the
            // controller only ever lowers it, never raises it, and caps it at the safe ceiling.
            CpuTemperatureLimit = mode.Profile == ThermalProfile.Cool ? CoolCpuTemperatureLimit : PerformanceCpuTemperatureLimit,
            GpuTemperatureLimit = mode.Profile == ThermalProfile.Cool ? CoolGpuTemperatureLimit : PerformanceGpuTemperatureLimit
        };
    }
}
