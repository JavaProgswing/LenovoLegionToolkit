using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Cooling;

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
    public bool CoolMode { get; init; }
    public PerformanceMode CoolModeMode { get; init; } = PerformanceMode.Default;
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Pure resolution of a profile into a plan. All the "can this run here" rules live here so they are
/// unit tested: Performance on battery is downgraded, Custom on battery is allowed only with a TDP cap,
/// Cool Mode needs Custom, and hybrid changes that would need a reboot are skipped.
/// </summary>
public static class PowerProfilePlanner
{
    public static PowerProfilePlan Plan(PowerProfile profile, PowerProfileContext ctx)
    {
        var notes = new List<string>();
        var mode = profile.PowerMode;
        int? cap = null;

        var wantsCustom = mode == PowerModeState.GodMode || profile.CoolMode;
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
        if (profile.Hybrid != HybridPreference.Leave && ctx.HybridSupported)
        {
            var target = profile.Hybrid switch
            {
                HybridPreference.IGpuOnly => HybridModeState.OnIGPUOnly,
                HybridPreference.Auto => HybridModeState.OnAuto,
                _ => HybridModeState.On
            };

            if (ctx.CurrentHybridMode == HybridModeState.Off)
                notes.Add("GPU is in dGPU-only mode; switching to hybrid needs a restart, so it was left unchanged.");
            else if (ctx.CurrentHybridMode != target)
                hybrid = target;
        }

        var coolMode = profile.CoolMode && mode == PowerModeState.GodMode;
        if (profile.CoolMode && !coolMode)
            notes.Add("Cool Mode needs Custom mode, so it stays off for this profile here.");

        return new PowerProfilePlan
        {
            Profile = profile,
            PowerMode = mode,
            BatteryTdpCapPercent = cap,
            Hybrid = hybrid,
            CoolMode = coolMode,
            CoolModeMode = new PerformanceMode(profile.CoolModeFocus, profile.CoolModeProfile),
            Notes = notes
        };
    }
}
