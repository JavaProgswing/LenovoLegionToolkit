using System;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>Sensor snapshot fed to the cool-mode policy each tick.</summary>
public readonly record struct CoolModeReadings(
    int CpuTemperature,
    int GpuTemperature,
    int CpuUtilization,
    int GpuUtilization);

/// <summary>
/// The actuator state the policy reads and writes. Power limits are expressed as
/// a percentage (0..100) of the machine's configurable range so the policy stays
/// hardware-agnostic; the controller maps these back onto concrete GodMode
/// stepper values when applying.
/// </summary>
public readonly record struct CoolModeActuators(
    int FanLevel,
    int CpuPowerLimitPercent,
    int GpuPowerLimitPercent);

public sealed record CoolModeConfig
{
    /// <summary>Steady-state temperature the policy holds the hottest die at.</summary>
    public int TargetTemperature { get; init; } = 80;

    /// <summary>+/- band around the target where no action is taken (anti-oscillation).</summary>
    public int Deadband { get; init; } = 3;

    /// <summary>At/above this the policy goes full-defensive regardless of GPU priority.</summary>
    public int CriticalTemperature { get; init; } = 92;

    public int MinFanLevel { get; init; } = 2;
    public int MaxFanLevel { get; init; } = 10;

    /// <summary>Power limits are never cut below this percentage (avoids unusable throttling).</summary>
    public int MinPowerPercent { get; init; } = 50;

    /// <summary>
    /// Power limits are never raised above this percentage. 100 on AC; on battery the controller lowers it
    /// to the battery TDP cap so the policy plans against the power that is actually available.
    /// </summary>
    public int MaxPowerPercent { get; init; } = 100;

    /// <summary>Seconds ahead a rising temperature is projected (see <see cref="CoolModeSignalFilter"/>). 0 = off.</summary>
    public int LookaheadSeconds { get; init; } = 12;

    /// <summary>Consecutive "cool enough" ticks required before a fan level is lowered (quiet, no hunting).</summary>
    public int FanDownHoldTicks { get; init; } = 3;

    /// <summary>Fans ramp up fast and down slow for stability.</summary>
    public int FanRampUpStep { get; init; } = 2;
    public int FanRampDownStep { get; init; } = 1;

    public int PowerStep { get; init; } = 10;

    /// <summary>
    /// In Balanced/Cool mode, keep configured limits below maximum until a die is genuinely busy.
    /// This avoids turning spare thermal headroom into an unconditional 100% power request during
    /// ordinary app use. Performance and explicit CPU/GPU focus disable this in the mode mapping.
    /// </summary>
    public bool AdaptivePowerLimits { get; init; } = true;

    /// <summary>Configured power-limit ceiling used at low and moderate utilization.</summary>
    public int ModerateLoadPowerLimitPercent { get; init; } = 85;

    /// <summary>
    /// Utilization at which the adaptive ceiling has smoothly opened to 100%. The ramp begins
    /// twenty percentage points below this value, so there is no abrupt jump at the threshold.
    /// </summary>
    public int FullPowerUtilizationPercent { get; init; } = 85;

    /// <summary>
    /// When true (default), reclaim thermal headroom by cutting CPU power before
    /// GPU power, and restore GPU power before CPU power - i.e. the GPU keeps its
    /// watts whenever possible. Kept for back-compat; <see cref="EffectiveFocus"/>
    /// is the source of truth the policy reads.
    /// </summary>
    public bool GpuPriority { get; init; } = true;

    /// <summary>
    /// Which die to protect when trimming power. This explicit value is authoritative.
    /// </summary>
    public ThermalFocus Focus { get; init; } = ThermalFocus.Balanced;

    /// <summary>
    /// Resolved focus. <see cref="GpuPriority"/> remains serialized for compatibility, but must not
    /// turn an explicitly selected Balanced mode into GPU focus.
    /// </summary>
    public ThermalFocus EffectiveFocus => Focus;

    /// <summary>
    /// Desired CPU temperature limit (°C) Cool Mode lowers the preset to; 0 = leave the preset's value.
    /// On machines that throttle to their temperature limit this is the lever that actually cools.
    /// </summary>
    public int CpuTemperatureLimit { get; init; }

    /// <summary>Desired GPU temperature limit (°C) Cool Mode lowers the preset to; 0 = leave it.</summary>
    public int GpuTemperatureLimit { get; init; }

    /// <summary>Hard safety ceiling for the CPU temperature limit - Cool Mode never writes above this.</summary>
    public int MaxSafeCpuTemperatureLimit { get; init; } = 95;

    /// <summary>Hard safety ceiling for the GPU temperature limit - Cool Mode never writes above this.</summary>
    public int MaxSafeGpuTemperatureLimit { get; init; } = 87;
}

public interface ICoolModePolicy
{
    /// <summary>
    /// Pure decision function: given the current readings and actuator state,
    /// return the next actuator state. Deterministic and side-effect free so it
    /// can be unit tested and swapped for a learned model (see notes in repo).
    /// </summary>
    CoolModeActuators Decide(CoolModeReadings readings, CoolModeActuators current, CoolModeConfig config);
}

/// <summary>
/// Default rule-based cool-mode policy. Fans are the primary lever (cheap, fully
/// reversible); power limits are the secondary lever, biased to protect the GPU.
/// </summary>
public sealed class HeuristicCoolModePolicy : ICoolModePolicy
{
    public CoolModeActuators Decide(CoolModeReadings readings, CoolModeActuators current, CoolModeConfig config)
    {
        var fan = current.FanLevel;
        var cpuPower = current.CpuPowerLimitPercent;
        var gpuPower = current.GpuPowerLimitPercent;

        var hottest = Math.Max(readings.CpuTemperature, readings.GpuTemperature);
        var gpuIsHotter = readings.GpuTemperature >= readings.CpuTemperature;

        // Emergency: maximum fans, hard power cut on both. GPU priority is ignored
        // here - safety wins.
        if (hottest >= config.CriticalTemperature)
        {
            return Clamp(new CoolModeActuators(
                config.MaxFanLevel,
                cpuPower - 2 * config.PowerStep,
                gpuPower - 2 * config.PowerStep), config);
        }

        var error = hottest - config.TargetTemperature;

        if (error > config.Deadband)
        {
            // Too hot. Fans first; only touch power once fans are maxed.
            if (fan < config.MaxFanLevel)
            {
                fan += config.FanRampUpStep;
            }
            else
            {
                switch (config.EffectiveFocus)
                {
                    case ThermalFocus.Gpu:
                        // Protect GPU: cut CPU first, GPU only as a last resort and only if it is the offender.
                        if (cpuPower > config.MinPowerPercent)
                            cpuPower -= config.PowerStep;
                        else if (gpuIsHotter)
                            gpuPower -= config.PowerStep;
                        break;
                    case ThermalFocus.Cpu:
                        // Protect CPU: cut GPU first, CPU only as a last resort and only if it is the offender.
                        if (gpuPower > config.MinPowerPercent)
                            gpuPower -= config.PowerStep;
                        else if (!gpuIsHotter)
                            cpuPower -= config.PowerStep;
                        break;
                    default: // Balanced - cut whichever die is hotter.
                        if (gpuIsHotter)
                            gpuPower -= config.PowerStep;
                        else
                            cpuPower -= config.PowerStep;
                        break;
                }
            }
        }
        else if (error < -config.Deadband)
        {
            // Cool headroom available. Restore performance before easing fans.
            // GPU focus gives the GPU its watts back first; otherwise CPU first.
            var ceiling = CoolModeMath.PowerCeiling(config);
            if (config.EffectiveFocus == ThermalFocus.Gpu)
            {
                if (gpuPower < ceiling)
                    gpuPower += config.PowerStep;
                else if (cpuPower < ceiling)
                    cpuPower += config.PowerStep;
                else if (fan > config.MinFanLevel)
                    fan -= config.FanRampDownStep;
            }
            else
            {
                if (cpuPower < ceiling)
                    cpuPower += config.PowerStep;
                else if (gpuPower < ceiling)
                    gpuPower += config.PowerStep;
                else if (fan > config.MinFanLevel)
                    fan -= config.FanRampDownStep;
            }
        }
        // Within deadband: hold.

        var next = Clamp(new CoolModeActuators(fan, cpuPower, gpuPower), config);
        return CoolModeMath.ApplyAdaptivePowerCeilings(readings, next, config);
    }

    private static CoolModeActuators Clamp(CoolModeActuators a, CoolModeConfig config) => CoolModeMath.Clamp(a, config);
}
