using System;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>The six user-facing profile slots. Every slot is editable; the kind only picks the defaults and icon.</summary>
public enum PowerProfileKind
{
    Performance,
    Balanced,
    Quiet,
    Cool,
    BatterySaver,
    Custom
}

/// <summary>Tri-state for optional system tweaks: leave untouched, force on, force off.</summary>
public enum TweakSetting
{
    Leave,
    On,
    Off
}

/// <summary>
/// GPU working mode a profile asks for. Only the run-time switchable states are offered: moving to or
/// from dGPU-only (MUX / hybrid off) needs a reboot, so profiles never do it silently.
/// </summary>
public enum HybridPreference
{
    Leave,
    Hybrid,
    IGpuOnly,
    Auto
}

public enum RefreshRatePreference
{
    Leave,
    Lowest,
    Highest
}

/// <summary>Windows "Power mode" overlay a profile asks for (Settings → System → Power).</summary>
public enum WindowsPowerModePreference
{
    Leave,
    BestPowerEfficiency,
    Balanced,
    BestPerformance
}

/// <summary>
/// A complete, editable recipe: which Lenovo power mode to use plus the Windows / GPU / display tweaks
/// that go with it. Applying one is done by <see cref="PowerProfileController"/> after the pure
/// <see cref="PowerProfilePlanner"/> has resolved it against the current machine and power source.
/// </summary>
public sealed record PowerProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Profile";
    public PowerProfileKind Kind { get; init; } = PowerProfileKind.Custom;
    public string Description { get; init; } = string.Empty;

    /// <summary>Lenovo power mode (Fn+Q mode). GodMode is the Custom mode.</summary>
    public PowerModeState PowerMode { get; init; } = PowerModeState.Balance;

    /// <summary>GodMode preset to activate when <see cref="PowerMode"/> is GodMode. Null = keep the active one.</summary>
    public Guid? GodModePresetId { get; init; }

    public WindowsPowerModePreference WindowsPowerMode { get; init; } = WindowsPowerModePreference.Leave;

    /// <summary>Windows energy saver (battery saver). On = engage on battery regardless of charge.</summary>
    public TweakSetting EnergySaver { get; init; } = TweakSetting.Leave;

    /// <summary>Processor boost (turbo). Off saves a lot of power and heat at a modest single-thread cost.</summary>
    public TweakSetting CpuBoost { get; init; } = TweakSetting.Leave;

    public HybridPreference Hybrid { get; init; } = HybridPreference.Leave;

    public RefreshRatePreference RefreshRate { get; init; } = RefreshRatePreference.Leave;

    /// <summary>Panel overdrive (faster pixel response, a little more power).</summary>
    public TweakSetting OverDrive { get; init; } = TweakSetting.Leave;

    /// <summary>Tighten heat and power limits while this profile is active (needs Custom mode).</summary>
    public CoolingLevel Cooling { get; init; }

    /// <summary>Reads profiles saved before 2.33, which had an on/off adaptive Cool Mode. Never written.</summary>
    [JsonProperty("CoolMode")]
    private bool LegacyCoolMode
    {
        init
        {
            if (value)
                Cooling = CoolingLevel.Cool;
        }
    }

    public override string ToString() => $"{Name} ({Kind}, {PowerMode})";
}
