using System;
using System.IO;
using LenovoLegionToolkit.Lib.Utils;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>Exposes the active learned thermal curve so the controller can target just below throttle.</summary>
public interface IThermalProfileSource
{
    ThermalModel? Model { get; }
}

/// <summary>
/// Proactive cool-mode policy. Where the heuristic reacts after a die is already over target, this
/// uses the learned <see cref="ThermalModel"/> to look ahead: at the current power and utilization it
/// computes the fan level needed to hold each die at its (focus-biased) target and trims a die's power
/// only when even the top fan level cannot. The focus shifts thermal headroom between the dies - a
/// CPU-focused profile lets the CPU ride hotter (closer to its throttle) while keeping the GPU cooler,
/// and vice versa - which is the "exclusive CPU / exclusive GPU / balanced" behavior.
///
/// Safety: with no valid profile, or on a critical temperature, it defers entirely to the fallback
/// chain (learned -> heuristic), and every output still passes through <see cref="CoolModeMath.Clamp"/>.
/// A live reading hotter than the model predicted always forces at least a one-step fan ramp, so model
/// error can never stall the controller.
/// </summary>
public sealed class ThermalAwareCoolModePolicy : ICoolModePolicy, IThermalProfileSource
{
    public static string DefaultProfilePath => Path.Combine(Folders.AppData, "thermal_profile.json");

    /// <summary>Extra °C of headroom the favored die is allowed over the base target.</summary>
    public const int FocusHeadroomC = 6;

    private readonly ICoolModePolicy _fallback;
    private readonly string _profilePath;

    private ThermalModel? _model;

    public ThermalModel? Model => _model;
    public bool HasModel => _model is { IsValid: true };

    public ThermalAwareCoolModePolicy(LearnedCoolModePolicy fallback) : this(fallback, DefaultProfilePath) { }

    public ThermalAwareCoolModePolicy(ICoolModePolicy fallback, string profilePath)
    {
        _fallback = fallback;
        _profilePath = profilePath;
        Reload();
    }

    public void Reload()
    {
        try
        {
            if (!File.Exists(_profilePath))
            {
                _model = null;
                return;
            }

            var model = JsonConvert.DeserializeObject<ThermalModel>(File.ReadAllText(_profilePath));
            _model = model is { IsValid: true } ? model : null;

            if (_model is null && Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Thermal profile missing or invalid - using fallback policy.");
        }
        catch (Exception ex)
        {
            _model = null;
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to load thermal profile - using fallback policy.", ex);
        }
    }

    public CoolModeActuators Decide(CoolModeReadings readings, CoolModeActuators current, CoolModeConfig config)
    {
        if (_model is not { IsValid: true } model)
            return _fallback.Decide(readings, current, config);

        // Emergencies always go through the fallback's hard-defensive branch.
        var hottest = Math.Max(readings.CpuTemperature, readings.GpuTemperature);
        if (hottest >= config.CriticalTemperature)
            return _fallback.Decide(readings, current, config);

        // Per-die targets: the favored die gets extra headroom (rides hotter, keeps power);
        // the other die is held cooler. Never aim above the learned throttle point.
        var (cpuTarget, gpuTarget) = FocusTargets(config, model);

        // Plan fan demand against the power the mode is actually willing to expose. Previously this
        // always planned against the current (often 100%) limit, which could over-request fan and then
        // restore the limits to maximum even for moderate Balanced workloads.
        var ceiling = CoolModeMath.PowerCeiling(config);
        var cpuDemandCeiling = config.AdaptivePowerLimits
            ? CoolModeMath.DemandPowerCeiling(readings.CpuUtilization, config)
            : ceiling;
        var gpuDemandCeiling = config.AdaptivePowerLimits
            ? CoolModeMath.DemandPowerCeiling(readings.GpuUtilization, config)
            : ceiling;
        var plannedCpuPower = Math.Min(current.CpuPowerLimitPercent, cpuDemandCeiling);
        var plannedGpuPower = Math.Min(current.GpuPowerLimitPercent, gpuDemandCeiling);

        var fanForCpu = model.MinCpuFanLevelForTarget(cpuTarget, plannedCpuPower, readings.CpuUtilization, config.MinFanLevel, config.MaxFanLevel);
        var fanForGpu = model.MinGpuFanLevelForTarget(gpuTarget, plannedGpuPower, readings.GpuUtilization, config.MinFanLevel, config.MaxFanLevel);
        var fanSet = Math.Clamp(Math.Max(fanForCpu, fanForGpu), config.MinFanLevel, config.MaxFanLevel);

        // At that fan, the most power each die can keep without exceeding its target.
        var cpuPowerSet = Math.Min(
            Math.Clamp(model.MaxCpuPowerPercentForTarget(cpuTarget, fanSet, readings.CpuUtilization), Math.Min(config.MinPowerPercent, ceiling), ceiling),
            cpuDemandCeiling);
        var gpuPowerSet = Math.Min(
            Math.Clamp(model.MaxGpuPowerPercentForTarget(gpuTarget, fanSet, readings.GpuUtilization), Math.Min(config.MinPowerPercent, ceiling), ceiling),
            gpuDemandCeiling);

        // Move toward the setpoints gradually for stability.
        var fan = StepToward(current.FanLevel, fanSet, config.FanRampUpStep, config.FanRampDownStep);
        var cpuPower = StepToward(current.CpuPowerLimitPercent, cpuPowerSet, config.PowerStep, config.PowerStep);
        var gpuPower = StepToward(current.GpuPowerLimitPercent, gpuPowerSet, config.PowerStep, config.PowerStep);

        // Safety net: if a die is actually hotter than its target by more than the deadband, never
        // let the model talk us out of at least one fan step up this tick.
        var dieIsTooHot = readings.CpuTemperature - cpuTarget > config.Deadband ||
                          readings.GpuTemperature - gpuTarget > config.Deadband;
        if (dieIsTooHot && fan < config.MaxFanLevel)
            fan = Math.Max(fan, current.FanLevel + config.FanRampUpStep);

        return CoolModeMath.Clamp(new CoolModeActuators(fan, cpuPower, gpuPower), config);
    }

    private static (int cpuTarget, int gpuTarget) FocusTargets(CoolModeConfig config, ThermalModel model)
    {
        var baseT = config.TargetTemperature;
        var cpuCeiling = model.CpuThrottleTemperature - PerformanceModeMap.ThrottleMarginC;
        var gpuCeiling = model.GpuThrottleTemperature - PerformanceModeMap.ThrottleMarginC;

        return config.EffectiveFocus switch
        {
            ThermalFocus.Cpu => (Math.Min(baseT + FocusHeadroomC, cpuCeiling), Math.Max(baseT - FocusHeadroomC, 50)),
            ThermalFocus.Gpu => (Math.Max(baseT - FocusHeadroomC, 50), Math.Min(baseT + FocusHeadroomC, gpuCeiling)),
            _ => (Math.Min(baseT, cpuCeiling), Math.Min(baseT, gpuCeiling))
        };
    }

    private static int StepToward(int current, int target, int upStep, int downStep)
    {
        if (target > current)
            return Math.Min(current + upStep, target);
        if (target < current)
            return Math.Max(current - downStep, target);
        return current;
    }
}
