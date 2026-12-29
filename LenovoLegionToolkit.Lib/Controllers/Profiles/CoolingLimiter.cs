using System;
using System.Linq;
using LenovoLegionToolkit.Lib.Settings;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>How hard a profile keeps the laptop cool.</summary>
public enum CoolingLevel
{
    Off,

    /// <summary>Lower heat limits and shorter power bursts, fans one step higher.</summary>
    Cool,

    /// <summary>Lowest heat limits the firmware allows, tight power limits, fans two steps higher.</summary>
    Coolest
}

/// <summary>
/// "Keep cool": tightens a Custom (GodMode) preset at the moment it is written to the hardware. The
/// firmware then holds the temperature by itself, so nothing polls, and the saved preset is never changed.
/// Limits are only ever lowered and fans only ever raised, always inside the machine's own ranges.
/// </summary>
public static class CoolingLimiter
{
    private const int MaxFanLevel = 10;

    /// <param name="HeatPercent">Share of the temperature-limit range that stays available.</param>
    /// <param name="PowerPercent">Share of every power-limit range that stays available.</param>
    /// <param name="FanBoost">Steps added to every point of the fan curve.</param>
    public readonly record struct Strength(int HeatPercent, int PowerPercent, int FanBoost);

    public static Strength StrengthOf(CoolingLevel level) => level switch
    {
        CoolingLevel.Cool => new(25, 60, 1),
        CoolingLevel.Coolest => new(0, 30, 2),
        _ => new(100, 100, 0)
    };

    public static GodModeSettings.GodModeSettingsStore.Preset Apply(GodModeSettings.GodModeSettingsStore.Preset preset, CoolingLevel level)
    {
        if (level == CoolingLevel.Off)
            return preset;

        var s = StrengthOf(level);
        return BatteryTdpLimiter.Cap(preset, s.PowerPercent) with
        {
            CPUTemperatureLimit = BatteryTdpLimiter.CapStepper(preset.CPUTemperatureLimit, s.HeatPercent),
            GPUTemperatureLimit = BatteryTdpLimiter.CapStepper(preset.GPUTemperatureLimit, s.HeatPercent),
            FanTable = RaiseFans(preset.FanTable, s.FanBoost)
        };
    }

    public static GodModePreset Apply(GodModePreset preset, CoolingLevel level)
    {
        if (level == CoolingLevel.Off)
            return preset;

        var s = StrengthOf(level);
        return BatteryTdpLimiter.Cap(preset, s.PowerPercent) with
        {
            CPUTemperatureLimit = BatteryTdpLimiter.CapStepper(preset.CPUTemperatureLimit, s.HeatPercent),
            GPUTemperatureLimit = BatteryTdpLimiter.CapStepper(preset.GPUTemperatureLimit, s.HeatPercent)
        };
    }

    public static FanTable? RaiseFans(FanTable? table, int steps)
    {
        if (table is not { } t || steps <= 0)
            return table;

        return new FanTable(t.GetTable().Select(v => (ushort)Math.Max(v, Math.Min(v + steps, MaxFanLevel))).ToArray());
    }
}
