using System.Collections.Generic;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>Machine + power-source facts the planner needs. Gathered by the controller, faked in tests.</summary>
public readonly record struct PowerProfileContext(
    bool OnBattery,
    bool SupportsGodMode,
    bool AllowAllPowerModesOnBattery,
    bool AllowCustomOnBattery,
    int BatteryTdpCapPercent,
    HybridModeState? CurrentHybridMode,
    bool HybridSupported);

/// <summary>What will actually be applied after resolving a profile against the machine.</summary>
public sealed record PowerProfilePlan
{
    public required PowerProfile Profile { get; init; }
    public required PowerModeState PowerMode { get; init; }

    /// <summary>When set, Custom mode runs with every power limit capped to this % (battery).</summary>
    public int? BatteryTdpCapPercent { get; init; }

    public HybridModeState? Hybrid { get; init; }
    public CoolingLevel Cooling { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Pure resolution of a profile into a plan. All the "can this run here" rules live here so they are
/// unit tested: Performance on battery is downgraded, Custom on battery is allowed only with a TDP cap,
/// "Keep cool" needs Custom, and hybrid changes that would need a reboot are skipped.
/// </summary>
public static class PowerProfilePlanner
{
    public static PowerProfilePlan Plan(PowerProfile profile, PowerProfileContext ctx)
    {
        var notes = new List<string>();
        var mode = profile.PowerMode;
        int? cap = null;

        var wantsCustom = mode == PowerModeState.GodMode || profile.Cooling != CoolingLevel.Off;
        if (wantsCustom && !ctx.SupportsGodMode)
        {
            notes.Add("Custom mode is not supported on this machine - using Balance instead.");
            mode = PowerModeState.Balance;
        }
        else if (wantsCustom)
        {
            mode = PowerModeState.GodMode;
        }

        if (ctx.OnBattery && !ctx.AllowAllPowerModesOnBattery)
        {
            if (mode == PowerModeState.Performance)
            {
                notes.Add("Performance mode is unavailable on battery - using Balance.");
                mode = PowerModeState.Balance;
            }
            else if (mode == PowerModeState.GodMode)
            {
                if (ctx.AllowCustomOnBattery)
                {
                    cap = ctx.BatteryTdpCapPercent;
                    notes.Add($"On battery: Custom mode power limits capped at {cap}% of range.");
                }
                else
                {
                    notes.Add("Custom mode on battery is disabled - using Balance.");
                    mode = PowerModeState.Balance;
                }
            }
        }

        HybridModeState? hybrid = null;
        if (HybridTarget(profile.Hybrid) is { } target && ctx.HybridSupported)
        {
            if (ctx.CurrentHybridMode == HybridModeState.Off)
                notes.Add("GPU is in dGPU-only mode; switching to hybrid needs a restart, so it was left unchanged.");
            else if (ctx.CurrentHybridMode != target)
                hybrid = target;
        }

        var cooling = mode == PowerModeState.GodMode ? profile.Cooling : CoolingLevel.Off;
        if (profile.Cooling != cooling)
            notes.Add("\"Keep cool\" needs Custom mode, so it is off for now.");

        return new PowerProfilePlan
        {
            Profile = profile,
            PowerMode = mode,
            BatteryTdpCapPercent = cap,
            Hybrid = hybrid,
            Cooling = cooling,
            Notes = notes
        };
    }

    /// <summary>The GPU mode a preference asks for, or null for "Don't change".</summary>
    public static HybridModeState? HybridTarget(HybridPreference preference) => preference switch
    {
        HybridPreference.Hybrid => HybridModeState.On,
        HybridPreference.IGpuOnly => HybridModeState.OnIGPUOnly,
        HybridPreference.Auto => HybridModeState.OnAuto,
        _ => null
    };
}
