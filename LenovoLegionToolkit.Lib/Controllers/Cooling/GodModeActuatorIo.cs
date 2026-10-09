using System;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Extensions;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Shared read/write of cool-mode actuators onto the active GodMode preset. Power limits are scaled
/// as a percentage of each stepper's configurable range; the fan level is expanded into a quantized,
/// monotonic 10-point curve via <see cref="FanQuantizer"/>. Used by both the cool-mode loop and the
/// thermal characterizer so they apply settings identically.
/// </summary>
internal static class GodModeActuatorIo
{
    public static CoolModeActuators ReadActuators(GodModeState state, int minFan, int maxFan)
    {
        if (!state.Presets.TryGetValue(state.ActivePresetId, out var preset))
            return new CoolModeActuators(maxFan, 100, 100);

        var topLevel = preset.FanTableInfo?.Table.GetTable().DefaultIfEmpty().Max() ?? (ushort)maxFan;

        return new CoolModeActuators(
            Math.Clamp(topLevel, minFan, maxFan),
            ToPercent(preset.CPULongTermPowerLimit),
            ToPercent(preset.GPUConfigurableTGP));
    }

    public static async Task ApplyAsync(
        IGodModeController godModeController,
        FanQuantizer quantizer,
        int startFanLevel,
        CoolModeActuators actuators,
        int cpuTemperatureLimit = 0,
        int gpuTemperatureLimit = 0,
        int cpuTemperatureCeiling = 0,
        int gpuTemperatureCeiling = 0,
        bool fanSafetyBackstop = true)
    {
        var state = await godModeController.GetStateAsync().ConfigureAwait(false);
        if (!state.Presets.TryGetValue(state.ActivePresetId, out var preset))
            return;

        var floor = (await godModeController.GetMinimumFanTableAsync().ConfigureAwait(false)).GetTable();
        // Live Cool Mode uses the escalating safety backstop; the supervised calibration sweep uses a flat
        // table so the fan level it is measuring is actually realized at temperature.
        var fanTable = new FanTable(fanSafetyBackstop
            ? quantizer.BuildCurve(startFanLevel, actuators.FanLevel, floor)
            : quantizer.BuildMeasurementTable(actuators.FanLevel, floor));

        var updated = preset with
        {
            CPULongTermPowerLimit = ScaleToPercent(preset.CPULongTermPowerLimit, actuators.CpuPowerLimitPercent),
            CPUShortTermPowerLimit = ScaleToPercent(preset.CPUShortTermPowerLimit, actuators.CpuPowerLimitPercent),
            GPUConfigurableTGP = ScaleToPercent(preset.GPUConfigurableTGP, actuators.GpuPowerLimitPercent),
            GPUPowerBoost = ScaleToPercent(preset.GPUPowerBoost, actuators.GpuPowerLimitPercent),
            // Only-lower temperature limit: the lever LOQ-class machines actually honor. 0 = leave as-is.
            CPUTemperatureLimit = cpuTemperatureLimit > 0
                ? ClampTemperatureLimit(preset.CPUTemperatureLimit, cpuTemperatureLimit, cpuTemperatureCeiling)
                : preset.CPUTemperatureLimit,
            GPUTemperatureLimit = gpuTemperatureLimit > 0
                ? ClampTemperatureLimit(preset.GPUTemperatureLimit, gpuTemperatureLimit, gpuTemperatureCeiling)
                : preset.GPUTemperatureLimit,
            FanTableInfo = preset.FanTableInfo is { } fti ? new FanTableInfo(fti.Data, fanTable) : preset.FanTableInfo,
            FanFullSpeed = false
        };

        var presets = state.Presets.ToDictionary(kv => kv.Key, kv => kv.Value);
        presets[state.ActivePresetId] = updated;

        await godModeController.SetStateAsync(state with { Presets = presets.AsReadOnlyDictionary() }).ConfigureAwait(false);
        await godModeController.ApplyStateAsync().ConfigureAwait(false);
    }

    /// <summary>Lower the temperature-limit stepper toward <paramref name="desired"/>, never above the current
    /// value or the safe ceiling. Returns the value unchanged when the preset has no adjustable limit.</summary>
    public static StepperValue? ClampTemperatureLimit(StepperValue? value, int desired, int ceiling)
    {
        if (value is not { } v || v.Max <= v.Min)
            return value;

        var newValue = CoolModeMath.ClampTemperatureLimit(v.Value, v.Min, v.Max, v.Step, desired, ceiling);
        return v.WithValue(newValue);
    }

    public static int ToPercent(StepperValue? value)
    {
        if (value is not { } v || v.Max <= v.Min)
            return 100;
        return Math.Clamp((int)Math.Round((v.Value - v.Min) * 100.0 / (v.Max - v.Min)), 0, 100);
    }

    public static StepperValue? ScaleToPercent(StepperValue? value, int percent)
    {
        if (value is not { } v || v.Max <= v.Min)
            return value;

        var raw = v.Min + (v.Max - v.Min) * Math.Clamp(percent, 0, 100) / 100.0;
        var step = v.Step > 0 ? v.Step : 1;
        var rounded = (int)(Math.Round(raw / step) * step);
        return v.WithValue(Math.Clamp(rounded, v.Min, v.Max));
    }
}
