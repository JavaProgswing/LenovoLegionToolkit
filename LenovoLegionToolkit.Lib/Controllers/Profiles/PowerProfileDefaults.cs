using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>Factory defaults for the six profile slots. Ids are fixed so keybinds/automations survive a reset.</summary>
public static class PowerProfileDefaults
{
    /// <summary>Description of the Cool profile up to 2.32, replaced when found in saved settings.</summary>
    public const string LegacyCoolDescription = "Custom mode driven by adaptive Cool Mode: holds a target temperature with fans first, then bounded power.";

    public static readonly Guid PerformanceId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0001");
    public static readonly Guid BalancedId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0002");
    public static readonly Guid QuietId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0003");
    public static readonly Guid CoolId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0004");
    public static readonly Guid BatterySaverId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0005");
    public static readonly Guid CustomId = Guid.Parse("9d1f3a8e-61c4-4a57-9a43-0f3b6e1a0006");

    public static PowerProfile For(PowerProfileKind kind) => kind switch
    {
        PowerProfileKind.Performance => new PowerProfile
        {
            Id = PerformanceId,
            Kind = kind,
            Name = "Performance",
            Description = "Maximum power limits, best-performance Windows mode, full refresh rate.",
            PowerMode = PowerModeState.Performance,
            WindowsPowerMode = WindowsPowerModePreference.BestPerformance,
            EnergySaver = TweakSetting.Off,
            CpuBoost = TweakSetting.On,
            Hybrid = HybridPreference.Leave,
            RefreshRate = RefreshRatePreference.Highest,
            OverDrive = TweakSetting.On
        },
        PowerProfileKind.Balanced => new PowerProfile
        {
            Id = BalancedId,
            Kind = kind,
            Name = "Balanced",
            Description = "Lenovo Balance mode with Windows defaults. Good for everyday use.",
            PowerMode = PowerModeState.Balance,
            WindowsPowerMode = WindowsPowerModePreference.Balanced,
            EnergySaver = TweakSetting.Off,
            CpuBoost = TweakSetting.On,
            Hybrid = HybridPreference.Auto,
            RefreshRate = RefreshRatePreference.Leave
        },
        PowerProfileKind.Quiet => new PowerProfile
        {
            Id = QuietId,
            Kind = kind,
            Name = "Quiet",
            Description = "Low fan noise. Lenovo Quiet mode, turbo kept on for snappy bursts.",
            PowerMode = PowerModeState.Quiet,
            WindowsPowerMode = WindowsPowerModePreference.Balanced,
            EnergySaver = TweakSetting.Off,
            CpuBoost = TweakSetting.On,
            Hybrid = HybridPreference.Leave,
            RefreshRate = RefreshRatePreference.Leave
        },
        PowerProfileKind.Cool => new PowerProfile
        {
            Id = CoolId,
            Kind = kind,
            Name = "Cool",
            Description = "Custom mode with lower heat limits, shorter power bursts and slightly faster fans.",
            PowerMode = PowerModeState.GodMode,
            WindowsPowerMode = WindowsPowerModePreference.Balanced,
            EnergySaver = TweakSetting.Off,
            CpuBoost = TweakSetting.On,
            Cooling = CoolingLevel.Cool
        },
        PowerProfileKind.BatterySaver => new PowerProfile
        {
            Id = BatterySaverId,
            Kind = kind,
            Name = "Longest battery life",
            Description = "Quiet mode, iGPU only, energy saver, no turbo, lowest refresh rate, overdrive off.",
            PowerMode = PowerModeState.Quiet,
            WindowsPowerMode = WindowsPowerModePreference.BestPowerEfficiency,
            EnergySaver = TweakSetting.On,
            CpuBoost = TweakSetting.Off,
            Hybrid = HybridPreference.IGpuOnly,
            RefreshRate = RefreshRatePreference.Lowest,
            OverDrive = TweakSetting.Off
        },
        _ => new PowerProfile
        {
            Id = CustomId,
            Kind = PowerProfileKind.Custom,
            Name = "Custom",
            Description = "Your GodMode preset. On battery its power limits are capped to the battery TDP limit.",
            PowerMode = PowerModeState.GodMode,
            WindowsPowerMode = WindowsPowerModePreference.Leave,
            EnergySaver = TweakSetting.Off,
            CpuBoost = TweakSetting.On
        }
    };

    public static List<PowerProfile> All() => Enum.GetValues<PowerProfileKind>().Select(For).ToList();
}
