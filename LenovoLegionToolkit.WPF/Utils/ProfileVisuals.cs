using System;
using System.Collections.Generic;
using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using Wpf.Ui.Common;

namespace LenovoLegionToolkit.WPF.Utils;

/// <summary>A value + display label pair for combo boxes (DisplayMemberPath="Name").</summary>
public sealed record Choice<T>(T Value, string Name)
{
    public override string ToString() => Name;
}

public static class ProfileVisuals
{
    public static SymbolRegular Icon(PowerProfileKind kind) => kind switch
    {
        PowerProfileKind.Performance => SymbolRegular.Rocket24,
        PowerProfileKind.Balanced => SymbolRegular.Gauge24,
        PowerProfileKind.Quiet => SymbolRegular.WeatherMoon24,
        PowerProfileKind.Cool => SymbolRegular.WeatherSnowflake24,
        PowerProfileKind.BatterySaver => SymbolRegular.LeafOne24,
        _ => SymbolRegular.SlideSettings24
    };

    public static Color Accent(PowerProfileKind kind) => kind switch
    {
        PowerProfileKind.Performance => Color.FromRgb(0xF0, 0x5A, 0x5A),
        PowerProfileKind.Balanced => Color.FromRgb(0x4C, 0x9A, 0xFF),
        PowerProfileKind.Quiet => Color.FromRgb(0x9B, 0x8C, 0xFF),
        PowerProfileKind.Cool => Color.FromRgb(0x3C, 0xC8, 0xE6),
        PowerProfileKind.BatterySaver => Color.FromRgb(0x4C, 0xC3, 0x7A),
        _ => Color.FromRgb(0xF0, 0xA8, 0x3C)
    };

    public static string PowerModeName(PowerModeState state) => state switch
    {
        PowerModeState.Quiet => "Quiet",
        PowerModeState.Balance => "Balance",
        PowerModeState.Performance => "Performance",
        PowerModeState.GodMode => "Custom",
        _ => state.ToString()
    };

    /// <summary>Name of a "keep cool" level, or null when it is off.</summary>
    public static string? CoolingName(CoolingLevel level) => level switch
    {
        CoolingLevel.Cool => "Cool",
        CoolingLevel.Coolest => "Coolest",
        _ => null
    };

    public static string Summary(PowerProfile p)
    {
        var parts = new List<string> { $"{PowerModeName(p.PowerMode)} power" };
        if (p.Cooling != CoolingLevel.Off)
            parts.Add(p.Cooling == CoolingLevel.Coolest ? "coolest" : "runs cooler");
        if (p.Hybrid == HybridPreference.IGpuOnly)
            parts.Add("iGPU only");
        if (p.EnergySaver == TweakSetting.On)
            parts.Add("energy saver");
        if (p.CpuBoost == TweakSetting.Off)
            parts.Add("no turbo");
        if (p.RefreshRate == RefreshRatePreference.Lowest)
            parts.Add("low refresh rate");
        else if (p.RefreshRate == RefreshRatePreference.Highest)
            parts.Add("high refresh rate");
        return string.Join(" · ", parts);
    }

    /// <summary>"1h 36m", "45m".</summary>
    public static string Duration(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m";

    /// <summary>One line about where the power comes from, e.g. "On battery · 62% · 14.2 W · about 3h 05m left".</summary>
    public static string PowerStatus(TelemetrySnapshot s)
    {
        if (s.Adapter is not { } adapter)
            return string.Empty;

        var parts = new List<string>
        {
            adapter switch
            {
                PowerAdapterStatus.Disconnected => "On battery",
                PowerAdapterStatus.ConnectedLowWattage => "On a low-power charger",
                _ => "On charger"
            }
        };

        if (s.Battery is { } battery)
            parts.Add($"{battery.BatteryPercentage}%");
        if (s.OnBattery && s.BatteryWatts is < -0.05 and var draw)
            parts.Add($"{-draw:0.0} W");
        else if (s.BatteryWatts is > 0.05 and var charge)
            parts.Add($"charging at {charge:0} W");
        if (s.RuntimeAtAverage is { } left)
            parts.Add($"about {Duration(left)} left");

        return string.Join(" · ", parts);
    }
}
