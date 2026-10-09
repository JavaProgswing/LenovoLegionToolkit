using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

public enum CoolModeState
{
    Off,
    Running,

    /// <summary>Enabled, but the machine is not in Custom (GodMode) mode - nothing is written until it is.</summary>
    WaitingForCustomMode,

    /// <summary>The loop hit an error, restored the preset and stopped.</summary>
    Faulted
}

/// <summary>One immutable snapshot of what Cool Mode is doing, shared by the dashboard, overlay and pages.</summary>
public sealed record CoolModeStatus
{
    public static readonly CoolModeStatus Off = new();

    public CoolModeState State { get; init; } = CoolModeState.Off;
    public string Reason { get; init; } = string.Empty;
    public PerformanceMode Mode { get; init; } = PerformanceMode.Default;
    public int TargetTemperature { get; init; }
    public CoolModeReadings? Readings { get; init; }

    /// <summary>Filtered/anticipated temperatures the policy actually acted on.</summary>
    public CoolModeReadings? EffectiveReadings { get; init; }

    public double CpuTrend { get; init; }
    public double GpuTrend { get; init; }
    public CoolModeActuators? Actuators { get; init; }

    /// <summary>Power ceiling in effect (100 on AC, battery cap on battery).</summary>
    public int PowerCeilingPercent { get; init; } = 100;

    public bool OnBattery { get; init; }
    public DateTime? LastChangeAt { get; init; }
    public string LastChange { get; init; } = string.Empty;

    public static string Describe(CoolModeActuators from, CoolModeActuators to)
    {
        var parts = new List<string>();
        if (to.FanLevel != from.FanLevel)
            parts.Add($"fan {(to.FanLevel > from.FanLevel ? "up" : "down")} to {to.FanLevel}");
        if (to.CpuPowerLimitPercent != from.CpuPowerLimitPercent)
            parts.Add($"CPU limit {(to.CpuPowerLimitPercent > from.CpuPowerLimitPercent ? "up" : "down")} to {to.CpuPowerLimitPercent}%");
        if (to.GpuPowerLimitPercent != from.GpuPowerLimitPercent)
            parts.Add($"GPU limit {(to.GpuPowerLimitPercent > from.GpuPowerLimitPercent ? "up" : "down")} to {to.GpuPowerLimitPercent}%");
        return parts.Count > 0 ? string.Join(" · ", parts) : "holding steady";
    }
}

/// <summary>Facts about the machine the Cool Mode loop needs each tick. Faked in tests.</summary>
public interface ICoolModeEnvironment
{
    /// <summary>True when the Lenovo power mode is Custom (GodMode) - the only mode where limits are honored.</summary>
    Task<bool> IsCustomModeActiveAsync();

    /// <summary>The power ceiling to plan against: null on AC (100%), the battery TDP cap % on battery.</summary>
    Task<int?> GetBatteryPowerCeilingAsync();
}

/// <summary>Always-custom, always-AC environment (tests, dry runs).</summary>
public sealed class StaticCoolModeEnvironment(bool customMode = true, int? batteryCeiling = null) : ICoolModeEnvironment
{
    public bool CustomMode { get; set; } = customMode;
    public int? BatteryCeiling { get; set; } = batteryCeiling;

    public Task<bool> IsCustomModeActiveAsync() => Task.FromResult(CustomMode);
    public Task<int?> GetBatteryPowerCeilingAsync() => Task.FromResult(BatteryCeiling);
}
