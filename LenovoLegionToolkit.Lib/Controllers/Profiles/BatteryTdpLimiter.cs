using System;
using System.Linq;
using LenovoLegionToolkit.Lib.Settings;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// Pure power-limit cap used when the Custom (GodMode) mode runs on battery. Every power stepper is
/// lowered to at most <c>capPercent</c> of its configurable range; values already below the cap are
/// left alone, so the limiter can only ever reduce power, never raise it. Temperature limits, PL1 tau
/// and the fan table are untouched.
/// </summary>
public static class BatteryTdpLimiter
{
    public const int MinCapPercent = 0;
    public const int MaxCapPercent = 100;
    public const int DefaultCapPercent = 40;

    public static StepperValue? CapStepper(StepperValue? value, int capPercent)
    {
        if (value is not { } v)
            return value;

        var cap = Math.Clamp(capPercent, MinCapPercent, MaxCapPercent);

        if (v.Steps.Length > 0)
        {
            var ordered = v.Steps.OrderBy(s => s).ToArray();
            var lo = ordered[0];
            var hi = ordered[^1];
            if (hi <= lo)
                return value;

            var limit = lo + (hi - lo) * cap / 100.0;
            var allowed = ordered.Where(s => s <= limit + 0.0001).DefaultIfEmpty(lo).Max();
            return v.Value <= allowed ? value : v.WithValue(allowed);
        }

        if (v.Max <= v.Min)
            return value;

        var step = v.Step > 0 ? v.Step : 1;
        var raw = v.Min + (v.Max - v.Min) * cap / 100.0;
        // Round down to a valid step so the cap is never exceeded by rounding.
        var snapped = v.Min + (int)Math.Floor((raw - v.Min) / step) * step;
        snapped = Math.Clamp(snapped, v.Min, v.Max);

        return v.Value <= snapped ? value : v.WithValue(snapped);
    }

    public static GodModeSettings.GodModeSettingsStore.Preset Cap(GodModeSettings.GodModeSettingsStore.Preset preset, int capPercent) => new()
    {
        Name = preset.Name,
        CPULongTermPowerLimit = CapStepper(preset.CPULongTermPowerLimit, capPercent),
        CPUShortTermPowerLimit = CapStepper(preset.CPUShortTermPowerLimit, capPercent),
        CPUPeakPowerLimit = CapStepper(preset.CPUPeakPowerLimit, capPercent),
        CPUCrossLoadingPowerLimit = CapStepper(preset.CPUCrossLoadingPowerLimit, capPercent),
        CPUPL1Tau = preset.CPUPL1Tau,
        APUsPPTPowerLimit = CapStepper(preset.APUsPPTPowerLimit, capPercent),
        CPUTemperatureLimit = preset.CPUTemperatureLimit,
        GPUPowerBoost = CapStepper(preset.GPUPowerBoost, capPercent),
        GPUConfigurableTGP = CapStepper(preset.GPUConfigurableTGP, capPercent),
        GPUTemperatureLimit = preset.GPUTemperatureLimit,
        GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline = CapStepper(preset.GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline, capPercent),
        GPUToCPUDynamicBoost = CapStepper(preset.GPUToCPUDynamicBoost, capPercent),
        FanTable = preset.FanTable,
        FanFullSpeed = preset.FanFullSpeed,
        MinValueOffset = preset.MinValueOffset,
        MaxValueOffset = preset.MaxValueOffset
    };

    public static GodModePreset Cap(GodModePreset preset, int capPercent) => preset with
    {
        CPULongTermPowerLimit = CapStepper(preset.CPULongTermPowerLimit, capPercent),
        CPUShortTermPowerLimit = CapStepper(preset.CPUShortTermPowerLimit, capPercent),
        CPUPeakPowerLimit = CapStepper(preset.CPUPeakPowerLimit, capPercent),
        CPUCrossLoadingPowerLimit = CapStepper(preset.CPUCrossLoadingPowerLimit, capPercent),
        APUsPPTPowerLimit = CapStepper(preset.APUsPPTPowerLimit, capPercent),
        GPUPowerBoost = CapStepper(preset.GPUPowerBoost, capPercent),
        GPUConfigurableTGP = CapStepper(preset.GPUConfigurableTGP, capPercent),
        GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline = CapStepper(preset.GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline, capPercent),
        GPUToCPUDynamicBoost = CapStepper(preset.GPUToCPUDynamicBoost, capPercent)
    };

    /// <summary>The watts a preset would actually request (PL1, PL2, cTGP) after capping. Null = not exposed.</summary>
    public static PowerLimitSummary Summarize(GodModePreset preset) => new(
        preset.CPULongTermPowerLimit?.Value,
        preset.CPUShortTermPowerLimit?.Value,
        preset.GPUConfigurableTGP?.Value,
        preset.CPULongTermPowerLimit?.Max,
        preset.GPUConfigurableTGP?.Max)
    {
        CpuTemperatureLimit = preset.CPUTemperatureLimit?.Value,
        GpuTemperatureLimit = preset.GPUTemperatureLimit?.Value
    };
}

/// <summary>Configured power limits in watts. Values come from GodMode steppers, so they are configured caps, not live draw.</summary>
public readonly record struct PowerLimitSummary(
    int? CpuLongTermWatts,
    int? CpuShortTermWatts,
    int? GpuTgpWatts,
    int? CpuLongTermMaxWatts,
    int? GpuTgpMaxWatts)
{
    public static readonly PowerLimitSummary Empty = new(null, null, null, null, null);

    /// <summary>Temperature limits in °C, known in Custom mode only.</summary>
    public int? CpuTemperatureLimit { get; init; }
    public int? GpuTemperatureLimit { get; init; }
}
