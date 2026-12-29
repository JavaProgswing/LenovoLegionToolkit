using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;

namespace LenovoLegionToolkit.WPF.Controls;

/// <summary>
/// What the overlay looks like, without any window behaviour, so the Stats page can show a live preview of
/// exactly the same thing. Every value has a fixed width: numbers change, nothing moves.
/// </summary>
public class StatsOverlayView : Border
{
    private const string None = "–";

    /// <summary>A metric that has nothing to report keeps its place for this many samples before it is hidden.</summary>
    private const int HideAfterEmptySamples = 5;

    private static readonly Brush CpuBrush = Frozen("#FF6CCBFF");
    private static readonly Brush GpuBrush = Frozen("#FFB9A2FF");
    private static readonly Brush BatteryBrush = Frozen("#FF7FDDA5");
    private static readonly Brush ModeBrush = Frozen("#FFFFD27A");
    private static readonly Brush SystemBrush = Frozen("#FFB6C2D1");
    private static readonly Brush TextBrush = Frozen("#FFF5F7FA");
    private static readonly Brush DimBrush = Frozen("#FFA9B4C2");
    private static readonly Brush WarnBrush = Frozen("#FFFFB45E");
    private static readonly Brush HotBrush = Frozen("#FFFF7B72");
    private static readonly Brush GoodBrush = Frozen("#FF7FDDA5");
    private static readonly Brush OutlineBrush = Frozen("#26FFFFFF");
    private static readonly Brush DividerBrush = Frozen("#33FFFFFF");
    private static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");

    private readonly DashboardSettings _settings = IoCContainer.Resolve<DashboardSettings>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();

    private readonly Dictionary<OverlayMetric, Cell> _cells = [];
    private readonly Dictionary<OverlayGroup, FrameworkElement[]> _groupParts = [];
    private bool _strip;
    private int _cpuPeak = -1;
    private int _gpuPeak = -1;

    public StatsOverlayView()
    {
        BorderThickness = new Thickness(1);
        FlowDirection = FlowDirection.LeftToRight;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    /// <summary>Metrics that are switched on, in display order.</summary>
    public IReadOnlyList<OverlayMetric> Metrics { get; private set; } = [];

    /// <summary>Rebuild for the current settings.</summary>
    public void Configure()
    {
        var s = _settings.Store;
        s.Migrate();

        Metrics = s.ResolveOverlayMetrics().Where(e => e.Enabled).Select(e => e.Metric).OrderBy(OverlayMetrics.GroupOf).ThenBy(OverlayMetrics.Order).ToList();
        _strip = s.OverlayLayout == OverlayLayout.Strip;

        var alpha = (byte)Math.Round(255 * Math.Clamp(s.OverlayOpacityPercent, 0, 100) / 100.0);
        Background = new SolidColorBrush(Color.FromArgb(alpha, 16, 19, 25));
        BorderBrush = alpha < 26 ? Brushes.Transparent : OutlineBrush;
        CornerRadius = new CornerRadius(_strip ? 6 : 8);
        Padding = _strip ? new Thickness(10, 4, 10, 5) : new Thickness(12, 8, 12, 9);

        _cells.Clear();
        _groupParts.Clear();

        var fontSize = (double)Math.Clamp(s.OverlayFontSize, 9, 24);
        if (Metrics.Count == 0)
            Child = Text("Nothing selected", DimBrush, FontWeights.Normal, fontSize);
        else
            Child = _strip ? BuildStrip(fontSize) : BuildPanel(fontSize, s.OverlayShowLabels);
    }

    private Grid BuildPanel(double fontSize, bool captions)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var row = 0;
        foreach (var group in Metrics.GroupBy(OverlayMetrics.GroupOf))
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var top = row == 0 ? 0 : captions ? 5 : 2;

            var name = Text(OverlayMetrics.GroupName(group.Key), GroupBrush(group.Key), FontWeights.SemiBold, fontSize);
            name.Margin = new Thickness(0, top, 14, 0);
            name.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetRow(name, row);
            grid.Children.Add(name);

            var values = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, top, 0, 0) };
            foreach (var metric in group)
            {
                var cell = new Cell(metric, fontSize, captions, SampleWidth(metric, fontSize));
                _cells[metric] = cell;
                values.Children.Add(cell.Root);
            }

            if (grid.ColumnDefinitions.Count < 2)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetRow(values, row);
            Grid.SetColumn(values, 1);
            grid.Children.Add(values);

            _groupParts[group.Key] = [name, values];
            row++;
        }

        return grid;
    }

    private StackPanel BuildStrip(double fontSize)
    {
        var root = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var group in Metrics.GroupBy(OverlayMetrics.GroupOf))
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            if (_groupParts.Count > 0)
                panel.Children.Add(new Border { Width = 1, Margin = new Thickness(2, 3, 12, 2), Background = DividerBrush });

            var name = Text(OverlayMetrics.GroupName(group.Key), GroupBrush(group.Key), FontWeights.SemiBold, fontSize);
            name.Margin = new Thickness(0, 0, 8, 0);
            panel.Children.Add(name);

            foreach (var metric in group)
            {
                var cell = new Cell(metric, fontSize, false, SampleWidth(metric, fontSize));
                _cells[metric] = cell;
                panel.Children.Add(cell.Root);
            }

            root.Children.Add(panel);
            _groupParts[group.Key] = [panel];
        }

        return root;
    }

    /// <summary>Width of the widest text a metric normally shows.</summary>
    private double SampleWidth(OverlayMetric metric, double fontSize)
    {
        var fahrenheit = _applicationSettings.Store.TemperatureUnit == TemperatureUnit.F;
        var temp = _settings.Store.OverlayShowPeakTemps ? fahrenheit ? "200° ↑200°" : "88° ↑100°" : fahrenheit ? "200°" : "100°";
        var sample = metric switch
        {
            OverlayMetric.CpuTemp or OverlayMetric.GpuTemp => temp,
            OverlayMetric.CpuLoad or OverlayMetric.GpuLoad => "100%",
            OverlayMetric.CpuClock or OverlayMetric.GpuClock => "4.8 GHz",
            OverlayMetric.GpuMemoryClock => "8888 MHz",
            OverlayMetric.CpuFan or OverlayMetric.GpuFan => "4800 rpm",
            OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit => "≤ 180 W",
            OverlayMetric.BatteryPower => "+180.0 W",
            OverlayMetric.BatteryPercent => "100%",
            OverlayMetric.BatteryRuntime => "10h 08m",
            OverlayMetric.Memory => "28.8/32 GB",
            OverlayMetric.Time => "20:08",
            _ => string.Empty
        };

        if (sample.Length == 0)
            return 0;

        var text = Text(sample, TextBrush, FontWeights.SemiBold, fontSize);
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(text.DesiredSize.Width);
    }

    public void Render(TelemetrySnapshot s)
    {
        if (s.Sensors is { } sensors)
        {
            _cpuPeak = Math.Max(_cpuPeak, sensors.CPU.Temperature);
            _gpuPeak = Math.Max(_gpuPeak, sensors.GPU.Temperature);
        }

        var colors = _settings.Store.OverlayColorCoded;
        foreach (var (metric, cell) in _cells)
        {
            var (text, brush) = Format(metric, s);
            cell.Set(text, colors ? brush : TextBrush);
        }

        foreach (var (group, parts) in _groupParts)
        {
            var visibility = _cells.Any(c => c.Value.IsShown && OverlayMetrics.GroupOf(c.Key) == group) ? Visibility.Visible : Visibility.Collapsed;
            foreach (var part in parts)
                part.Visibility = visibility;
        }
    }

    private (string Text, Brush Brush) Format(OverlayMetric metric, TelemetrySnapshot s)
    {
        var cpu = s.Sensors?.CPU;
        var gpu = s.Sensors?.GPU;

        switch (metric)
        {
            case OverlayMetric.CpuTemp:
                return Temperature(cpu?.Temperature, _cpuPeak, s.Limits.CpuTemperatureLimit);
            case OverlayMetric.GpuTemp:
                return Temperature(gpu?.Temperature, _gpuPeak, s.Limits.GpuTemperatureLimit);
            case OverlayMetric.CpuLoad:
                return (Number(cpu?.Utilization, "%"), TextBrush);
            case OverlayMetric.GpuLoad:
                return (Number(gpu?.Utilization, "%"), TextBrush);
            case OverlayMetric.CpuClock:
                return (Clock(cpu?.CoreClock), TextBrush);
            case OverlayMetric.GpuClock:
                return (Clock(gpu?.CoreClock), TextBrush);
            case OverlayMetric.GpuMemoryClock:
                return (Number(gpu?.MemoryClock, " MHz"), TextBrush);
            case OverlayMetric.CpuFan:
                return (Number(cpu?.FanSpeed, " rpm"), TextBrush);
            case OverlayMetric.GpuFan:
                return (Number(gpu?.FanSpeed, " rpm"), TextBrush);
            case OverlayMetric.CpuPowerLimit:
                return (s.Limits.CpuLongTermWatts is { } pl1 ? $"≤ {pl1} W" : None, DimBrush);
            case OverlayMetric.GpuPowerLimit:
                return (s.Limits.GpuTgpWatts is { } tgp ? $"≤ {tgp} W" : None, DimBrush);
            case OverlayMetric.CpuThrottle:
                return (cpu is { } c && ThermalState.IsThrottling(c, s.Limits.CpuTemperatureLimit) ? "slowed by heat" : None, WarnBrush);
            case OverlayMetric.GpuThrottle:
                return (gpu is { } g && ThermalState.IsThrottling(g, s.Limits.GpuTemperatureLimit) ? "slowed by heat" : None, WarnBrush);
            case OverlayMetric.BatteryPower:
                return s.BatteryWatts switch
                {
                    null => (None, TextBrush),
                    > 0.05 and var w => ($"+{w:0.0} W", GoodBrush),
                    < -0.05 and var w => ($"−{-w:0.0} W", w <= -60 ? HotBrush : w <= -30 ? WarnBrush : TextBrush),
                    _ => ("0 W", DimBrush)
                };
            case OverlayMetric.BatteryPercent:
                return s.Battery is { } b
                    ? ($"{b.BatteryPercentage}%", !s.OnBattery ? TextBrush : b.BatteryPercentage <= 15 ? HotBrush : b.BatteryPercentage <= 30 ? WarnBrush : TextBrush)
                    : (None, TextBrush);
            case OverlayMetric.BatteryRuntime:
                return (s.RuntimeAtAverage is { } r ? $"{(int)r.TotalHours}h {r.Minutes:00}m" : None, TextBrush);
            case OverlayMetric.PowerMode:
                return (s.PowerMode is { } mode ? $"{ProfileVisuals.PowerModeName(mode)} power" : None, DimBrush);
            case OverlayMetric.Profile:
                return (s.ProfileName ?? None, TextBrush);
            case OverlayMetric.CoolMode:
                return (s.Cooling switch
                {
                    CoolingLevel.Cool => "extra cooling",
                    CoolingLevel.Coolest => "max cooling",
                    _ => None
                }, CpuBrush);
            case OverlayMetric.Memory:
                return (s.MemoryUsedGb is { } used && s.MemoryTotalGb is { } total ? $"{used:0.0}/{total:0} GB" : None,
                    s.MemoryUsedPercent >= 90 ? HotBrush : s.MemoryUsedPercent >= 80 ? WarnBrush : TextBrush);
            case OverlayMetric.Time:
                return (DateTime.Now.ToString("HH:mm"), TextBrush);
            default:
                return (None, TextBrush);
        }
    }

    private (string, Brush) Temperature(int? celsius, int peak, int? limit)
    {
        if (celsius is not (> 0 and var c))
            return (None, TextBrush);

        var text = Degrees(c);
        if (_settings.Store.OverlayShowPeakTemps && peak > c)
            text += $" ↑{Degrees(peak)}";

        // Judged against the limit in force: 86° is alarming on its own but expected right at an 85° limit.
        var ceiling = Math.Max(limit ?? ThermalState.DefaultLimit, 80);
        return (text, c >= ceiling + 3 ? HotBrush : c >= ceiling - 5 ? WarnBrush : TextBrush);
    }

    private string Degrees(int celsius) =>
        _applicationSettings.Store.TemperatureUnit == TemperatureUnit.F ? $"{celsius * 9.0 / 5.0 + 32:0}°" : $"{celsius}°";

    private static string Number(int? value, string unit) => value is { } v and >= 0 ? $"{v}{unit}" : None;

    private static string Clock(int? mhz) => mhz is { } v and >= 0 ? $"{v / 1000.0:0.0} GHz" : None;

    private static Brush GroupBrush(OverlayGroup group) => group switch
    {
        OverlayGroup.Cpu => CpuBrush,
        OverlayGroup.Gpu => GpuBrush,
        OverlayGroup.Battery => BatteryBrush,
        OverlayGroup.Mode => ModeBrush,
        _ => SystemBrush
    };

    private static Brush Frozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private static TextBlock Text(string value, Brush foreground, FontWeight weight, double size)
    {
        var text = new TextBlock { Text = value, Foreground = foreground, FontFamily = Font, FontWeight = weight, FontSize = size };
        System.Windows.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    /// <summary>One value. Touches the visual tree only when the text or colour really changes.</summary>
    private sealed class Cell
    {
        private readonly TextBlock _value;
        private Brush? _brush;
        private int _emptySamples = HideAfterEmptySamples;

        public StackPanel Root { get; }

        public bool IsShown => Root.Visibility == Visibility.Visible;

        public Cell(OverlayMetric metric, double fontSize, bool caption, double minWidth)
        {
            _value = Text(None, TextBrush, FontWeights.SemiBold, fontSize);
            Root = new StackPanel { MinWidth = minWidth, Margin = new Thickness(0, 0, 10, 0), Visibility = Visibility.Collapsed };
            if (caption)
                Root.Children.Add(Text(OverlayMetrics.Label(metric), DimBrush, FontWeights.Normal, Math.Max(9, fontSize - 3)));
            Root.Children.Add(_value);
        }

        public void Set(string text, Brush brush)
        {
            _emptySamples = text == None ? _emptySamples + 1 : 0;
            Root.Visibility = _emptySamples < HideAfterEmptySamples ? Visibility.Visible : Visibility.Collapsed;

            if (_value.Text != text)
                _value.Text = text;

            if (!ReferenceEquals(brush, _brush))
                _value.Foreground = _brush = brush;
        }
    }
}
