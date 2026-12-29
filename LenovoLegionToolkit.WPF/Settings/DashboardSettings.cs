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

public enum OverlayVisibilityMode
{
    /// <summary>Always fully visible.</summary>
    Always,

    /// <summary>Dimmed while nothing is happening; full on alerts, profile changes or a peek.</summary>
    Smart,

    /// <summary>Invisible until something needs attention (hot, battery low) or a peek.</summary>
    AlertsOnly
}

public enum OverlayGroup
{
    Cpu,
    Gpu,
    Battery,
    Mode,
    System
}

/// <summary>Every stat the overlay can show. Stored by name, so members are never renamed or removed.</summary>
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
        OverlayMetric.BatteryPower or OverlayMetric.BatteryPercent or OverlayMetric.BatteryRuntime => OverlayGroup.Battery,
        OverlayMetric.PowerMode or OverlayMetric.Profile or OverlayMetric.CoolMode => OverlayGroup.Mode,
        _ => OverlayGroup.System
    };

    /// <summary>Fixed place within a group. CPU and GPU share the order, so equal values line up below each other.</summary>
    public static int Order(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp or OverlayMetric.GpuTemp or OverlayMetric.BatteryPower or OverlayMetric.Profile or OverlayMetric.Memory => 0,
        OverlayMetric.CpuLoad or OverlayMetric.GpuLoad or OverlayMetric.BatteryPercent or OverlayMetric.PowerMode or OverlayMetric.Time => 1,
        OverlayMetric.CpuClock or OverlayMetric.GpuClock or OverlayMetric.BatteryRuntime or OverlayMetric.CoolMode => 2,
        OverlayMetric.CpuFan or OverlayMetric.GpuFan => 3,
        OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit => 4,
        OverlayMetric.GpuMemoryClock => 5,
        _ => 6
    };

    /// <summary>Tiny caption above a value in the overlay.</summary>
    public static string Label(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp or OverlayMetric.GpuTemp => "temp",
        OverlayMetric.CpuLoad or OverlayMetric.GpuLoad => "load",
        OverlayMetric.CpuClock or OverlayMetric.GpuClock => "clock",
        OverlayMetric.GpuMemoryClock => "vram clock",
        OverlayMetric.CpuFan or OverlayMetric.GpuFan => "fan",
        OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit => "limit",
        OverlayMetric.CpuThrottle or OverlayMetric.GpuThrottle => "heat",
        OverlayMetric.BatteryPower => "power",
        OverlayMetric.BatteryPercent => "charge",
        OverlayMetric.BatteryRuntime => "left",
        OverlayMetric.PowerMode => "power mode",
        OverlayMetric.Profile => "mode",
        OverlayMetric.Memory => "memory",
        OverlayMetric.CoolMode => "cooling",
        OverlayMetric.Time => "time",
        _ => string.Empty
    };

    /// <summary>Name on the Stats page, shown under its group's heading.</summary>
    public static string ShortName(OverlayMetric metric) => metric switch
    {
        OverlayMetric.CpuTemp or OverlayMetric.GpuTemp => "Temperature",
        OverlayMetric.CpuLoad or OverlayMetric.GpuLoad => "Load",
        OverlayMetric.CpuClock or OverlayMetric.GpuClock => "Clock",
        OverlayMetric.GpuMemoryClock => "Memory clock",
        OverlayMetric.CpuFan or OverlayMetric.GpuFan => "Fan",
        OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit => "Power limit",
        OverlayMetric.CpuThrottle or OverlayMetric.GpuThrottle => "Heat warning",
        OverlayMetric.BatteryPower => "Power draw",
        OverlayMetric.BatteryPercent => "Charge",
        OverlayMetric.BatteryRuntime => "Time left",
        OverlayMetric.PowerMode => "Lenovo power mode",
        OverlayMetric.Profile => "Active mode",
        OverlayMetric.CoolMode => "Keep cool",
        OverlayMetric.Memory => "Memory",
        OverlayMetric.Time => "Time",
        _ => metric.ToString()
    };

    public static string GroupName(OverlayGroup group) => group switch
    {
        OverlayGroup.Cpu => "CPU",
        OverlayGroup.Gpu => "GPU",
        OverlayGroup.Battery => "Battery",
        OverlayGroup.Mode => "Mode",
        _ => "System"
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

        /// <summary>Background opacity only; text stays fully opaque and readable.</summary>
        public int OverlayOpacityPercent { get; set; } = 78;

        public int OverlayFontSize { get; set; } = 13;

        public StatsOverlayAnchor OverlayAnchor { get; set; } = StatsOverlayAnchor.TopLeft;

        public OverlayLayout OverlayLayout { get; set; } = OverlayLayout.Panel;

        /// <summary>How present the overlay is. Always visible by default.</summary>
        public OverlayVisibilityMode OverlayVisibility { get; set; } = OverlayVisibilityMode.Always;

        /// <summary>Opacity while idle in Smart mode.</summary>
        public int OverlayIdleOpacityPercent { get; set; } = DefaultIdleOpacity;

        /// <summary>Fade almost away while the mouse is over it, so it never covers what you are pointing at.</summary>
        public bool OverlayFadeOnHover { get; set; } = true;

        public int OverlayAlertTemperature { get; set; } = 92;

        public int OverlayAlertBatteryPercent { get; set; } = 15;

        /// <summary>Overlay refresh period, independent of the dashboard's.</summary>
        public int OverlayRefreshMs { get; set; } = 1000;

        /// <summary>Ordered metric list; null = derive from the legacy per-field toggles below.</summary>
        public List<OverlayMetricEntry>? OverlayMetrics { get; set; }

        /// <summary>Show the small grey labels (TEMP, LOAD...). Off = values only.</summary>
        public bool OverlayShowLabels { get; set; } = true;

        /// <summary>Colour values by threshold (temps, throttle, battery).</summary>
        public bool OverlayColorCoded { get; set; } = true;

        /// <summary>Whether the overlay is on. Remembered, so it comes back the way it was left.</summary>
        public bool OverlayShowOnStartup { get; set; }

        public bool OverlayShowHeader { get; set; } = true;

        public bool OverlayShowUtilization { get; set; } = true;

        public bool OverlayShowClock { get; set; } = true;

        public bool OverlayShowFanSpeed { get; set; } = true;

        /// <summary>Show CPU/GPU configured power limits (PL1 / cTGP, watts) in the stats overlay.</summary>
        public bool OverlayShowPowerLimits { get; set; } = true;

        /// <summary>Show a throttle marker in the overlay when a die's clock collapses under load.</summary>
        public bool OverlayShowThrottle { get; set; } = true;

        /// <summary>Append the session peak temperature (▲) next to each die's current temperature.</summary>
        public bool OverlayShowPeakTemps { get; set; } = true;

        /// <summary>Up to 2.32: a switch that silently ignored most chosen metrics. Folded into the metric list by <see cref="Migrate"/>.</summary>
        public bool OverlayCompact { get; set; }

        /// <summary>Version of the overlay settings this file was last migrated to.</summary>
        public int OverlayVersion { get; set; }

        /// <summary>When locked the overlay is click-through and can't be dragged (default).</summary>
        public bool OverlayLocked { get; set; } = true;

        /// <summary>Dragged position; overrides the anchor until a corner is picked again.</summary>
        public double? OverlayCustomX { get; set; }
        public double? OverlayCustomY { get; set; }

        /// <summary>The dragged position counts from the right / bottom edge, so the overlay grows away from it.</summary>
        public bool OverlayCustomFromRight { get; set; }
        public bool OverlayCustomFromBottom { get; set; }

        private const int DefaultIdleOpacity = 60;

        /// <summary>Bring settings of older versions in line with what the overlay does now. Runs once.</summary>
        public void Migrate()
        {
            if (OverlayVersion >= 1)
                return;

            OverlayVersion = 1;

            // 35% also dimmed the text and was barely readable.
            if (OverlayIdleOpacityPercent == 35)
                OverlayIdleOpacityPercent = DefaultIdleOpacity;

            if (!OverlayCompact)
                return;

            // Keep exactly what compact mode was showing.
            OverlayCompact = false;
            OverlayShowLabels = false;
            OverlayShowPeakTemps = false;
            foreach (var entry in ResolveOverlayMetrics())
                entry.Enabled &= entry.Metric is OverlayMetric.CpuTemp or OverlayMetric.CpuLoad or OverlayMetric.GpuTemp or OverlayMetric.GpuLoad or OverlayMetric.BatteryPower;
        }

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
            new(OverlayMetric.CoolMode, false),
            new(OverlayMetric.Time, false)
        ];
    }

    protected override DashboardSettingsStore Default => new();
}
