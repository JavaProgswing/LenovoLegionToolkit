using System.Collections.Generic;
using System.Linq;
using LenovoLegionToolkit.Lib.Settings;

namespace LenovoLegionToolkit.WPF.Settings;

public enum StatsOverlayAnchor
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    TopCenter,
    BottomCenter
}

public enum OverlayLayout
{
    /// <summary>Grouped rows (CPU / GPU / Power / System), labels above values.</summary>
    Panel,

    /// <summary>One thin horizontal line, like an in-game OSD. Least screen space.</summary>
    Strip
}

public enum OverlayGroup
{
    Cpu,
    Gpu,
    Power,
    System
}

/// <summary>Every stat the overlay can show, from every source (EC sensors, GodMode, battery, Windows, Cool Mode).</summary>
public enum OverlayMetric
{
    CpuTemp,
    CpuLoad,
    CpuClock,
    CpuFan,
    CpuPowerLimit,
    CpuThrottle,
    GpuTemp,
    GpuLoad,
    GpuClock,
    GpuMemoryClock,
    GpuFan,
    GpuPowerLimit,
    GpuThrottle,
    BatteryPower,
    BatteryPercent,
    BatteryRuntime,
    PowerMode,
    Profile,
    Memory,
    CoolMode,
    Time
}

public static class OverlayMetrics
{
    public static OverlayGroup GroupOf(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp or OverlayMetric.CpuLoad or OverlayMetric.CpuClock or OverlayMetric.CpuFan
            or OverlayMetric.CpuPowerLimit or OverlayMetric.CpuThrottle => OverlayGroup.Cpu,
        OverlayMetric.GpuTemp or OverlayMetric.GpuLoad or OverlayMetric.GpuClock or OverlayMetric.GpuMemoryClock
            or OverlayMetric.GpuFan or OverlayMetric.GpuPowerLimit or OverlayMetric.GpuThrottle => OverlayGroup.Gpu,
        OverlayMetric.BatteryPower or OverlayMetric.BatteryPercent or OverlayMetric.BatteryRuntime
            or OverlayMetric.PowerMode or OverlayMetric.Profile => OverlayGroup.Power,
        _ => OverlayGroup.System
    };

    public static string Label(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp or OverlayMetric.GpuTemp => "TEMP",
        OverlayMetric.CpuLoad or OverlayMetric.GpuLoad => "LOAD",
        OverlayMetric.CpuClock or OverlayMetric.GpuClock => "CLOCK",
        OverlayMetric.GpuMemoryClock => "VRAM",
        OverlayMetric.CpuFan or OverlayMetric.GpuFan => "FAN",
        OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit => "LIMIT",
        OverlayMetric.CpuThrottle or OverlayMetric.GpuThrottle => "STATE",
        OverlayMetric.BatteryPower => "DRAW",
        OverlayMetric.BatteryPercent => "BATT",
        OverlayMetric.BatteryRuntime => "LEFT",
        OverlayMetric.PowerMode => "MODE",
        OverlayMetric.Profile => "PROFILE",
        OverlayMetric.Memory => "RAM",
        OverlayMetric.CoolMode => "COOL",
        OverlayMetric.Time => "TIME",
        _ => metric.ToString().ToUpperInvariant()
    };

    public static string DisplayName(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp => "CPU temperature",
        OverlayMetric.CpuLoad => "CPU load",
        OverlayMetric.CpuClock => "CPU clock",
        OverlayMetric.CpuFan => "CPU fan",
        OverlayMetric.CpuPowerLimit => "CPU power limit (PL1)",
        OverlayMetric.CpuThrottle => "CPU throttle state",
        OverlayMetric.GpuTemp => "GPU temperature",
        OverlayMetric.GpuLoad => "GPU load",
        OverlayMetric.GpuClock => "GPU core clock",
        OverlayMetric.GpuMemoryClock => "GPU memory clock",
        OverlayMetric.GpuFan => "GPU fan",
        OverlayMetric.GpuPowerLimit => "GPU power limit (cTGP)",
        OverlayMetric.GpuThrottle => "GPU throttle state",
        OverlayMetric.BatteryPower => "Battery power draw",
        OverlayMetric.BatteryPercent => "Battery charge",
        OverlayMetric.BatteryRuntime => "Battery time left",
        OverlayMetric.PowerMode => "Lenovo power mode",
        OverlayMetric.Profile => "Active profile",
        OverlayMetric.Memory => "Memory usage",
        OverlayMetric.CoolMode => "Cool Mode state",
        OverlayMetric.Time => "Clock",
        _ => metric.ToString()
    };

    public static string Source(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit or OverlayMetric.PowerMode => "Lenovo GodMode / WMI",
        OverlayMetric.BatteryPower or OverlayMetric.BatteryPercent or OverlayMetric.BatteryRuntime => "Windows battery",
        OverlayMetric.Memory or OverlayMetric.Time => "Windows",
        OverlayMetric.Profile => "LLT profiles",
        OverlayMetric.CoolMode => "Cool Mode",
        OverlayMetric.CpuThrottle or OverlayMetric.GpuThrottle => "Derived (clock vs load)",
        _ => "Lenovo EC sensors"
    };
}

public class OverlayMetricEntry
{
    public OverlayMetric Metric { get; set; }
    public bool Enabled { get; set; }

    public OverlayMetricEntry() { }

    public OverlayMetricEntry(OverlayMetric metric, bool enabled)
    {
        Metric = metric;
        Enabled = enabled;
    }
}

public class DashboardSettings() : AbstractSettings<DashboardSettings.DashboardSettingsStore>("dashboard.json")
{
    public class DashboardSettingsStore
    {
        public bool ShowSensors { get; set; } = true;
        public int SensorsRefreshIntervalSeconds { get; set; } = 1;
        public DashboardGroup[]? Groups { get; set; }

        /// <summary>Show the quick profile selector at the top of the dashboard.</summary>
        public bool ShowProfileBar { get; set; } = true;

        /// <summary>Show the Cool Mode card on the dashboard.</summary>
        public bool ShowCoolModeCard { get; set; } = true;

        /// <summary>Background opacity only; text stays fully opaque and readable.</summary>
        public int OverlayOpacityPercent { get; set; } = 78;

        public int OverlayFontSize { get; set; } = 13;

        public StatsOverlayAnchor OverlayAnchor { get; set; } = StatsOverlayAnchor.TopLeft;

        public OverlayLayout OverlayLayout { get; set; } = OverlayLayout.Panel;

        /// <summary>Overlay refresh period, independent of the dashboard's.</summary>
        public int OverlayRefreshMs { get; set; } = 1000;

        /// <summary>Ordered metric list; null = derive from the legacy per-field toggles below.</summary>
        public List<OverlayMetricEntry>? OverlayMetrics { get; set; }

        /// <summary>Show the small grey labels (TEMP, LOAD...). Off = values only.</summary>
        public bool OverlayShowLabels { get; set; } = true;

        /// <summary>Colour values by threshold (temps, throttle, battery).</summary>
        public bool OverlayColorCoded { get; set; } = true;

        /// <summary>Open the overlay automatically when the app starts.</summary>
        public bool OverlayShowOnStartup { get; set; }

        public bool OverlayShowHeader { get; set; } = true;

        public bool OverlayShowUtilization { get; set; } = true;

        public bool OverlayShowClock { get; set; } = true;

        public bool OverlayShowFanSpeed { get; set; } = true;

        /// <summary>Show CPU/GPU configured power limits (PL1 / cTGP, watts) in the stats overlay.</summary>
        public bool OverlayShowPowerLimits { get; set; } = true;

        /// <summary>Show a throttle marker in the overlay when a die's clock collapses under load.</summary>
        public bool OverlayShowThrottle { get; set; } = true;

        /// <summary>Show the live Cool Mode line (mode + current fan/power actuators + action flash).</summary>
        public bool OverlayShowCoolMode { get; set; } = true;

        /// <summary>Whether the dashboard Cool Mode card's details are expanded.</summary>
        public bool CoolModeCardExpanded { get; set; } = true;

        /// <summary>Show a live calibration progress line in the overlay while a sweep is running.</summary>
        public bool OverlayShowCalibration { get; set; } = true;

        /// <summary>Append the session peak temperature (▲) next to each die's current temperature.</summary>
        public bool OverlayShowPeakTemps { get; set; } = true;

        /// <summary>Compact layout: temp + load only, no header/extra cells/panels, tighter padding.</summary>
        public bool OverlayCompact { get; set; }

        /// <summary>When locked the overlay is click-through and can't be dragged (default).</summary>
        public bool OverlayLocked { get; set; } = true;

        /// <summary>Persisted drag position. When set it overrides the anchor; cleared by "reset position".</summary>
        public double? OverlayCustomX { get; set; }
        public double? OverlayCustomY { get; set; }

        /// <summary>The effective ordered metric list, migrating the legacy toggles on first use and appending new metrics.</summary>
        public List<OverlayMetricEntry> ResolveOverlayMetrics()
        {
            OverlayMetrics ??= LegacyMetrics();

            foreach (var metric in global::System.Enum.GetValues<OverlayMetric>())
            {
                if (OverlayMetrics.All(e => e.Metric != metric))
                    OverlayMetrics.Add(new OverlayMetricEntry(metric, false));
            }

            return OverlayMetrics;
        }

        private List<OverlayMetricEntry> LegacyMetrics() =>
        [
            new(OverlayMetric.CpuTemp, true),
            new(OverlayMetric.CpuLoad, OverlayShowUtilization),
            new(OverlayMetric.CpuClock, OverlayShowClock),
            new(OverlayMetric.CpuFan, OverlayShowFanSpeed),
            new(OverlayMetric.CpuPowerLimit, OverlayShowPowerLimits),
            new(OverlayMetric.CpuThrottle, OverlayShowThrottle),
            new(OverlayMetric.GpuTemp, true),
            new(OverlayMetric.GpuLoad, OverlayShowUtilization),
            new(OverlayMetric.GpuClock, OverlayShowClock),
            new(OverlayMetric.GpuMemoryClock, false),
            new(OverlayMetric.GpuFan, OverlayShowFanSpeed),
            new(OverlayMetric.GpuPowerLimit, OverlayShowPowerLimits),
            new(OverlayMetric.GpuThrottle, OverlayShowThrottle),
            new(OverlayMetric.BatteryPower, true),
            new(OverlayMetric.BatteryPercent, true),
            new(OverlayMetric.BatteryRuntime, false),
            new(OverlayMetric.PowerMode, false),
            new(OverlayMetric.Profile, true),
            new(OverlayMetric.Memory, false),
            new(OverlayMetric.CoolMode, OverlayShowCoolMode),
            new(OverlayMetric.Time, false)
        ];
    }

    protected override DashboardSettingsStore Default => new();
}
