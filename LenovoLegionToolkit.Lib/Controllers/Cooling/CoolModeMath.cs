using System;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Shared math for cool-mode policies. The clamp here is THE safety envelope: every policy -
/// heuristic or learned - runs its output through it, so a learned model can never exceed the
/// fan range or starve power below the floor.
/// </summary>
public static class CoolModeMath
{
    /// <summary>Number of features in the canonical feature vector (keep in sync with the trainer).</summary>
    public const int FeatureCount = 8;

    public static CoolModeActuators Clamp(CoolModeActuators a, CoolModeConfig config)
    {
        var ceiling = PowerCeiling(config);
        var floor = Math.Min(config.MinPowerPercent, ceiling);
        return new(
            Math.Clamp(a.FanLevel, config.MinFanLevel, config.MaxFanLevel),
            Math.Clamp(a.CpuPowerLimitPercent, floor, ceiling),
            Math.Clamp(a.GpuPowerLimitPercent, floor, ceiling));
    }

    /// <summary>Highest power % the policy may request (100 on AC, the battery TDP cap on battery).</summary>
    public static int PowerCeiling(CoolModeConfig config) => Math.Clamp(config.MaxPowerPercent, 1, 100);

    /// <summary>
    /// Cap the configured power limits during ordinary Balanced/Cool use. The ceiling remains at
    /// <see cref="CoolModeConfig.ModerateLoadPowerLimitPercent"/> through moderate load, then opens
    /// linearly to 100% over the final twenty utilization points before the configured threshold.
    /// Thermal policies still remain free to choose any lower, safer value.
    /// </summary>
    public static CoolModeActuators ApplyAdaptivePowerCeilings(
        CoolModeReadings readings,
        CoolModeActuators actuators,
        CoolModeConfig config)
    {
        if (!config.AdaptivePowerLimits)
            return actuators;

        var cpuCeiling = DemandPowerCeiling(readings.CpuUtilization, config);
        var gpuCeiling = DemandPowerCeiling(readings.GpuUtilization, config);

        return Clamp(actuators with
        {
            CpuPowerLimitPercent = Math.Min(actuators.CpuPowerLimitPercent, cpuCeiling),
            GpuPowerLimitPercent = Math.Min(actuators.GpuPowerLimitPercent, gpuCeiling)
        }, config);
    }

    public static int DemandPowerCeiling(int utilization, CoolModeConfig config)
    {
        var moderate = Math.Clamp(config.ModerateLoadPowerLimitPercent, config.MinPowerPercent, 100);
        var fullAt = Math.Clamp(config.FullPowerUtilizationPercent, 20, 100);
        var rampStart = Math.Max(0, fullAt - 20);
        var load = Math.Clamp(utilization, 0, 100);

        var ceiling = PowerCeiling(config);
        moderate = Math.Min(moderate, ceiling);

        if (load <= rampStart || moderate >= ceiling)
            return moderate;
        if (load >= fullAt)
            return ceiling;

        var progress = (load - rampStart) / 20.0;
        return (int)Math.Round(moderate + (ceiling - moderate) * progress);
    }

    /// <summary>
    /// Canonical feature vector for the learned policy / trainer:
    /// [bias, cpuTemp, gpuTemp, cpuUtil, gpuUtil, fan, cpuPwr, gpuPwr].
    /// </summary>
    public static double[] Features(CoolModeReadings r, CoolModeActuators c) =>
    [
        1.0,
        r.CpuTemperature,
        r.GpuTemperature,
        r.CpuUtilization,
        r.GpuUtilization,
        c.FanLevel,
        c.CpuPowerLimitPercent,
        c.GpuPowerLimitPercent
    ];

    public static double Dot(double[] weights, double[] features)
    {
        var n = Math.Min(weights.Length, features.Length);
        var sum = 0.0;
        for (var i = 0; i < n; i++)
            sum += weights[i] * features[i];
        return sum;
    }

    /// <summary>
    /// Resolve the temperature-limit value Cool Mode should write, given the stepper's range and the
    /// desired target. SAFETY: the result is clamped to a safe ceiling AND never raised above the
    /// current value - Cool Mode can only ever LOWER the temperature limit (make the machine cooler),
    /// never higher (which would let it run hotter). On hardware that throttles to its temperature
    /// limit (e.g. LOQ), this is the one lever that actually changes steady temperature.
    /// </summary>
    public static int ClampTemperatureLimit(int currentValue, int min, int max, int step, int desired, int ceiling)
    {
        var safeMax = ceiling > 0 ? Math.Min(max, ceiling) : max;
        if (safeMax < min)
            safeMax = min;

        var target = Math.Clamp(desired, min, safeMax);
        target = Math.Min(target, currentValue); // only-lower: never make it hotter
        target = Math.Max(target, min);

        var s = step > 0 ? step : 1;
        var snapped = (int)(Math.Round((double)target / s) * s);
        return Math.Clamp(snapped, min, safeMax);
    }
}
