using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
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

    public static string Summary(PowerProfile p)
    {
        var parts = new System.Collections.Generic.List<string> { PowerModeName(p.PowerMode) };
        if (p.CoolMode)
            parts.Add($"Cool Mode {p.CoolModeFocus}/{p.CoolModeProfile}");
        if (p.Hybrid == HybridPreference.IGpuOnly)
            parts.Add("iGPU only");
        else if (p.Hybrid == HybridPreference.Auto)
            parts.Add("GPU auto");
        if (p.EnergySaver == TweakSetting.On)
            parts.Add("energy saver");
        if (p.CpuBoost == TweakSetting.Off)
            parts.Add("no turbo");
        if (p.RefreshRate == RefreshRatePreference.Lowest)
            parts.Add("low Hz");
        else if (p.RefreshRate == RefreshRatePreference.Highest)
            parts.Add("max Hz");
        return string.Join(" · ", parts);
    }
}
