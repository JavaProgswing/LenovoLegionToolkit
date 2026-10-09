using System;
using System.Collections.Generic;

namespace LenovoLegionToolkit.Lib.Controllers.GodMode;

/// <summary>
/// Builds a set of starter GodMode presets from the machine's hardware-derived default preset.
/// Every value is scaled within the hardware's own [Min, Max] stepper range, so the presets are
/// always valid for the actual machine (no hard-coded wattages). Used to seed a fresh install with
/// Quiet / Balanced / Performance presets instead of a single empty one.
/// </summary>
public static class GodModePresetDefaults
{
    /// <summary>Fraction of each stepper's range used for the Quiet preset (low power, low temp cap).</summary>
    private const double QuietFactor = 0.2;

    /// <summary>Performance uses the full range (max power/temp the hardware allows).</summary>
    private const double PerformanceFactor = 1.0;

    public static (Guid activeId, Dictionary<Guid, GodModePreset> presets) Build(GodModePreset defaultPreset)
    {
        var quiet = Scale(defaultPreset, QuietFactor, "Quiet");
        var balanced = defaultPreset with { Name = "Balanced" }; // hardware defaults
        var performance = Scale(defaultPreset, PerformanceFactor, "Performance");

        var quietId = Guid.NewGuid();
        var balancedId = Guid.NewGuid();
        var performanceId = Guid.NewGuid();

        var presets = new Dictionary<Guid, GodModePreset>
        {
            [quietId] = quiet,
            [balancedId] = balanced,
            [performanceId] = performance
        };

        return (balancedId, presets); // start on Balanced
    }

    private static GodModePreset Scale(GodModePreset preset, double factor, string name) => preset with
    {
        Name = name,
        CPULongTermPowerLimit = ScaleStepper(preset.CPULongTermPowerLimit, factor),
        CPUShortTermPowerLimit = ScaleStepper(preset.CPUShortTermPowerLimit, factor),
        CPUPeakPowerLimit = ScaleStepper(preset.CPUPeakPowerLimit, factor),
        CPUCrossLoadingPowerLimit = ScaleStepper(preset.CPUCrossLoadingPowerLimit, factor),
        APUsPPTPowerLimit = ScaleStepper(preset.APUsPPTPowerLimit, factor),
        CPUTemperatureLimit = ScaleStepper(preset.CPUTemperatureLimit, factor),
        GPUPowerBoost = ScaleStepper(preset.GPUPowerBoost, factor),
        GPUConfigurableTGP = ScaleStepper(preset.GPUConfigurableTGP, factor),
        GPUTemperatureLimit = ScaleStepper(preset.GPUTemperatureLimit, factor),
        GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline = ScaleStepper(preset.GPUTotalProcessingPowerTargetOnAcOffsetFromBaseline, factor)
        // CPUPL1Tau, GPUToCPUDynamicBoost, FanTableInfo and offsets keep the hardware defaults.
    };

    /// <summary>Maps a 0..1 factor onto a stepper's valid range, honoring discrete step lists and step size.</summary>
    public static StepperValue? ScaleStepper(StepperValue? value, double factor)
    {
        if (value is not { } v)
            return value;

        if (v.Steps.Length > 0)
        {
            var index = (int)Math.Round(factor * (v.Steps.Length - 1));
            index = Math.Clamp(index, 0, v.Steps.Length - 1);
            return v.WithValue(v.Steps[index]);
        }

        if (v.Max > v.Min)
        {
            var step = v.Step > 0 ? v.Step : 1;
            var raw = v.Min + factor * (v.Max - v.Min);
            var rounded = (int)(Math.Round(raw / step) * step);
            return v.WithValue(Math.Clamp(rounded, v.Min, v.Max));
        }

        return value;
    }
}
