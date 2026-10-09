using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Common;
using Button = Wpf.Ui.Controls.Button;

namespace LenovoLegionToolkit.WPF.Pages;

/// <summary>All live stats grouped by source, plus the overlay designer.</summary>
public partial class MonitorPage
{
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly DashboardSettings _settings = IoCContainer.Resolve<DashboardSettings>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();

    private readonly Dictionary<string, TextBlock> _values = [];
    private IDisposable? _subscription;
    private bool _refreshing;

    public MonitorPage()
    {
        _refreshing = true;
        InitializeComponent();

        _layoutCombo.ItemsSource = new[]
        {
            new Choice<OverlayLayout>(OverlayLayout.Panel, "Panel (grouped rows)"),
            new Choice<OverlayLayout>(OverlayLayout.Strip, "Strip (single line)")
        };
        _refreshCombo.ItemsSource = new[]
        {
            new Choice<int>(500, "0.5 s"),
            new Choice<int>(1000, "1 s"),
            new Choice<int>(2000, "2 s"),
            new Choice<int>(5000, "5 s")
        };

        BuildCards();
        BuildPositionGrid();
        _refreshing = false;

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                LoadSettings();
                _telemetry.Updated += Telemetry_Updated;
                _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(Math.Max(1, _settings.Store.SensorsRefreshIntervalSeconds)), TelemetrySources.All);
                if (_telemetry.Latest.Timestamp != default)
                    Render(_telemetry.Latest);
            }
            else
            {
                _telemetry.Updated -= Telemetry_Updated;
                _subscription?.Dispose();
                _subscription = null;
            }
        };
    }

    #region Live cards

    private static readonly (string group, string source, Color accent, string[] keys)[] CardDefinitions =
    [
        ("CPU", "Lenovo EC sensors", Color.FromRgb(0x57, 0xD3, 0xFF), ["Temperature", "Load", "Clock", "Fan", "State"]),
        ("GPU", "Lenovo EC sensors", Color.FromRgb(0xA7, 0x8B, 0xFA), ["Temperature", "Load", "Core clock", "Memory clock", "Fan", "State"]),
        ("Power limits", "GodMode / firmware mode defaults", Color.FromRgb(0xFF, 0xD1, 0x66), ["Mode", "Profile", "CPU PL1", "CPU PL2", "GPU cTGP", "Battery cap"]),
        ("Battery", "Windows battery API", Color.FromRgb(0x72, 0xD7, 0x9A), ["Charge", "Now", "Avg 1 min", "Avg 5 min", "Time left", "Source"]),
        ("Cool Mode", "Cool Mode controller", Color.FromRgb(0x3C, 0xC8, 0xE6), ["State", "Target", "Fan level", "CPU / GPU limit", "Trend", "Last change"]),
        ("System", "Windows", Color.FromRgb(0x9B, 0xA8, 0xB8), ["Memory", "Memory load"])
    ];

    private void BuildCards()
    {
        foreach (var (group, source, accent, keys) in CardDefinitions)
        {
            var stack = new StackPanel();

            var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock { Text = group.ToUpperInvariant(), FontWeight = FontWeights.Bold, FontSize = 12, Foreground = new SolidColorBrush(accent) });
            var src = new TextBlock { Text = source, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            src.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
            Grid.SetColumn(src, 1);
            header.Children.Add(src);
            stack.Children.Add(header);

            foreach (var key in keys)
            {
                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new TextBlock { Text = key, FontSize = 12 };
                label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                row.Children.Add(label);
                var value = new TextBlock { Text = "—", FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 };
                Grid.SetColumn(value, 1);
                row.Children.Add(value);
                stack.Children.Add(row);
                _values[$"{group}/{key}"] = value;
            }

            var card = new Border
            {
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(14, 10, 14, 10),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Child = stack
            };
            card.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            _cards.Children.Add(card);
        }

        SizeChanged += (_, e) => _cards.Columns = e.NewSize.Width switch { < 640 => 1, < 980 => 2, _ => 3 };
    }

    private void Set(string key, string value)
    {
        if (_values.TryGetValue(key, out var text) && text.Text != value)
            text.Text = value;
    }

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() => Render(s));

    private void Render(TelemetrySnapshot s)
    {
        var cpu = s.Sensors?.CPU;
        var gpu = s.Sensors?.GPU;
        var noSensors = s.SensorsSupported ? "—" : "n/a";

        Set("CPU/Temperature", cpu is { } c1 ? Temp(c1.Temperature) : noSensors);
        Set("CPU/Load", cpu is { } c2 ? Pct(c2.Utilization) : noSensors);
        Set("CPU/Clock", cpu is { } c3 && c3.CoreClock >= 0 ? $"{c3.CoreClock / 1000.0:0.00} GHz" : noSensors);
        Set("CPU/Fan", cpu is { } c4 ? Rpm(c4.FanSpeed) : noSensors);
        Set("CPU/State", cpu is { } c5 ? Throttle(c5) : noSensors);

        Set("GPU/Temperature", gpu is { } g1 ? Temp(g1.Temperature) : noSensors);
        Set("GPU/Load", gpu is { } g2 ? Pct(g2.Utilization) : noSensors);
        Set("GPU/Core clock", gpu is { } g3 && g3.CoreClock >= 0 ? $"{g3.CoreClock} MHz" : noSensors);
        Set("GPU/Memory clock", gpu is { } g4 && g4.MemoryClock >= 0 ? $"{g4.MemoryClock} MHz" : noSensors);
        Set("GPU/Fan", gpu is { } g5 ? Rpm(g5.FanSpeed) : noSensors);
        Set("GPU/State", gpu is { } g6 ? Throttle(g6) : noSensors);

        Set("Power limits/Mode", s.PowerMode is { } mode ? ProfileVisuals.PowerModeName(mode) : "—");
        Set("Power limits/Profile", s.ProfileName ?? "manual");
        Set("Power limits/CPU PL1", W(s.Limits.CpuLongTermWatts));
        Set("Power limits/CPU PL2", W(s.Limits.CpuShortTermWatts));
        Set("Power limits/GPU cTGP", W(s.Limits.GpuTgpWatts));
        Set("Power limits/Battery cap", s.LimitsBatteryCapped ? "active" : s.OnBattery ? "not in Custom" : "off (on AC)");

        if (s.Battery is { } b)
        {
            Set("Battery/Charge", $"{b.BatteryPercentage}% · {b.EstimateChargeRemaining / 1000.0:0.0} Wh");
            Set("Battery/Now", Signed(s.BatteryWatts));
            Set("Battery/Avg 1 min", Signed(s.BatteryWattsAvg1Min));
            Set("Battery/Avg 5 min", Signed(s.BatteryWattsAvg5Min));
            Set("Battery/Time left", s.RuntimeAtAverage is { } r ? $"{(int)r.TotalHours}h {r.Minutes:00}m" : s.OnBattery ? "estimating…" : "on charger");
            Set("Battery/Source", s.Adapter switch
            {
                PowerAdapterStatus.Disconnected => "Battery",
                PowerAdapterStatus.ConnectedLowWattage => "Low-wattage charger",
                _ => "Charger"
            });
        }

        var cool = s.CoolMode;
        Set("Cool Mode/State", cool.State switch
        {
            CoolModeState.Running => $"Running · {cool.Mode}",
            CoolModeState.WaitingForCustomMode => "Paused (needs Custom)",
            CoolModeState.Faulted => "Stopped after error",
            _ => "Off"
        });
        Set("Cool Mode/Target", cool.State == CoolModeState.Off ? "—" : Temp(cool.TargetTemperature));
        Set("Cool Mode/Fan level", cool.Actuators is { } a1 ? $"{a1.FanLevel}" : "—");
        Set("Cool Mode/CPU / GPU limit", cool.Actuators is { } a2 ? $"{a2.CpuPowerLimitPercent}% / {a2.GpuPowerLimitPercent}%{(cool.PowerCeilingPercent < 100 ? $" (≤{cool.PowerCeilingPercent}%)" : string.Empty)}" : "—");
        Set("Cool Mode/Trend", cool.State == CoolModeState.Running ? $"CPU {Trend(cool.CpuTrend)} · GPU {Trend(cool.GpuTrend)}" : "—");
        Set("Cool Mode/Last change", cool.LastChangeAt is { } at ? $"{at:HH:mm:ss} {cool.LastChange}" : "—");

        Set("System/Memory", s.MemoryUsedGb is { } used && s.MemoryTotalGb is { } total ? $"{used:0.0} / {total:0.0} GB" : "—");
        Set("System/Memory load", s.MemoryUsedPercent is { } p ? $"{p}%" : "—");
    }

    private static string Trend(double perSecond) => Math.Abs(perSecond) < 0.05 ? "steady" : $"{(perSecond > 0 ? "+" : "−")}{Math.Abs(perSecond * 60):0}°/min";

    private static string Throttle(SensorData d) =>
        d.Utilization >= 30 && d.CoreClock > 0 && d.MaxCoreClock > 0 && d.CoreClock < d.MaxCoreClock * 85 / 100 ? "Throttling" : "Normal";

    private static string Pct(int v) => v < 0 ? "—" : $"{v}%";
    private static string Rpm(int v) => v < 0 ? "—" : $"{v} rpm";
    private static string W(int? v) => v is { } x ? $"{x} W" : "—";
    private static string Signed(double? w) => w is not { } v ? "—" : Math.Abs(v) < 0.05 ? "0.0 W" : $"{(v > 0 ? "+" : "−")}{Math.Abs(v):0.0} W {(v > 0 ? "charging" : "draw")}";

    private string Temp(int c) => c < 0 ? "—" : _applicationSettings.Store.TemperatureUnit == TemperatureUnit.F ? $"{c * 9.0 / 5.0 + 32:0} °F" : $"{c} °C";

    #endregion

    #region Overlay settings

    private static readonly (StatsOverlayAnchor anchor, string text)[] Positions =
    [
        (StatsOverlayAnchor.TopLeft, "Top left"),
        (StatsOverlayAnchor.TopCenter, "Top middle"),
        (StatsOverlayAnchor.TopRight, "Top right"),
        (StatsOverlayAnchor.BottomLeft, "Bottom left"),
        (StatsOverlayAnchor.BottomCenter, "Bottom middle"),
        (StatsOverlayAnchor.BottomRight, "Bottom right")
    ];

    private readonly Dictionary<StatsOverlayAnchor, Button> _positionButtons = [];

    private void BuildPositionGrid()
    {
        foreach (var (anchor, text) in Positions)
        {
            var button = new Button { Content = text, Margin = new Thickness(2), Padding = new Thickness(4, 6, 4, 6), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) =>
            {
                _settings.Store.OverlayAnchor = anchor;
                _settings.Store.OverlayCustomX = null;
                _settings.Store.OverlayCustomY = null;
                Save();
                UpdatePositionButtons();
            };
            _positionButtons[anchor] = button;
            _positionGrid.Children.Add(button);
        }
    }

    private void UpdatePositionButtons()
    {
        var custom = _settings.Store.OverlayCustomX is not null;
        foreach (var (anchor, button) in _positionButtons)
            button.Appearance = !custom && anchor == _settings.Store.OverlayAnchor ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void LoadSettings()
    {
        _refreshing = true;
        try
        {
            var s = _settings.Store;
            _overlayToggle.IsChecked = App.IsStatsOverlayVisible;
            _startupToggle.IsChecked = s.OverlayShowOnStartup;
            _unlockCheck.IsChecked = !s.OverlayLocked;
            _layoutCombo.SelectedItem = _layoutCombo.Items.OfType<Choice<OverlayLayout>>().FirstOrDefault(c => c.Value == s.OverlayLayout);
            _refreshCombo.SelectedItem = _refreshCombo.Items.OfType<Choice<int>>().OrderBy(c => Math.Abs(c.Value - s.OverlayRefreshMs)).FirstOrDefault();
            _fontSlider.Value = Math.Clamp(s.OverlayFontSize, 9, 22);
            _opacitySlider.Value = Math.Clamp(s.OverlayOpacityPercent, 0, 100);
            _fontLabel.Text = $"Text size · {s.OverlayFontSize}";
            _opacityLabel.Text = $"Background opacity · {s.OverlayOpacityPercent}%";
            _labelsCheck.IsChecked = s.OverlayShowLabels;
            _colorCheck.IsChecked = s.OverlayColorCoded;
            _peaksCheck.IsChecked = s.OverlayShowPeakTemps;
            _compactCheck.IsChecked = s.OverlayCompact;
            _calibrationCheck.IsChecked = s.OverlayShowCalibration;
            UpdatePositionButtons();
            BuildMetricsList();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void BuildMetricsList()
    {
        _metricsList.Children.Clear();
        var metrics = _settings.Store.ResolveOverlayMetrics();

        for (var i = 0; i < metrics.Count; i++)
        {
            var entry = metrics[i];
            var index = i;

            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new CheckBox { Content = OverlayMetrics.DisplayName(entry.Metric), IsChecked = entry.Enabled, VerticalAlignment = VerticalAlignment.Center };
            check.Click += (_, _) =>
            {
                entry.Enabled = check.IsChecked == true;
                Save();
            };
            row.Children.Add(check);

            var source = new TextBlock { Text = $"{OverlayMetrics.GroupOf(entry.Metric)} · {OverlayMetrics.Source(entry.Metric)}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            source.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
            Grid.SetColumn(source, 1);
            row.Children.Add(source);

            var arrows = new StackPanel { Orientation = Orientation.Horizontal };
            var up = new Button { Icon = SymbolRegular.ChevronUp24, Appearance = ControlAppearance.Transparent, Padding = new Thickness(6, 2, 6, 2), IsEnabled = index > 0, ToolTip = "Move up" };
            var down = new Button { Icon = SymbolRegular.ChevronDown24, Appearance = ControlAppearance.Transparent, Padding = new Thickness(6, 2, 6, 2), IsEnabled = index < metrics.Count - 1, ToolTip = "Move down" };
            up.Click += (_, _) => Move(index, -1);
            down.Click += (_, _) => Move(index, +1);
            arrows.Children.Add(up);
            arrows.Children.Add(down);
            Grid.SetColumn(arrows, 2);
            row.Children.Add(arrows);

            _metricsList.Children.Add(row);
        }
    }

    private void Move(int index, int delta)
    {
        var metrics = _settings.Store.ResolveOverlayMetrics();
        var target = index + delta;
        if (target < 0 || target >= metrics.Count)
            return;

        (metrics[index], metrics[target]) = (metrics[target], metrics[index]);
        Save();
        BuildMetricsList();
    }

    private void ApplyPreset(params OverlayMetric[] enabled)
    {
        var metrics = _settings.Store.ResolveOverlayMetrics();
        var ordered = enabled.Select(m => metrics.First(e => e.Metric == m)).ToList();
        foreach (var entry in metrics)
            entry.Enabled = enabled.Contains(entry.Metric);
        _settings.Store.OverlayMetrics = ordered.Concat(metrics.Where(e => !enabled.Contains(e.Metric))).ToList();
        Save();
        BuildMetricsList();
    }

    private void PresetMinimal_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.CpuTemp, OverlayMetric.GpuTemp, OverlayMetric.BatteryPower);

    private void PresetGaming_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.CpuTemp, OverlayMetric.CpuLoad, OverlayMetric.CpuClock, OverlayMetric.CpuThrottle,
            OverlayMetric.GpuTemp, OverlayMetric.GpuLoad, OverlayMetric.GpuClock, OverlayMetric.GpuMemoryClock, OverlayMetric.GpuPowerLimit, OverlayMetric.GpuThrottle,
            OverlayMetric.Memory, OverlayMetric.Time);

    private void PresetBattery_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.BatteryPower, OverlayMetric.BatteryPercent, OverlayMetric.BatteryRuntime, OverlayMetric.Profile,
            OverlayMetric.CpuPowerLimit, OverlayMetric.GpuPowerLimit, OverlayMetric.CpuTemp);

    private void PresetAll_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(_settings.Store.ResolveOverlayMetrics().Select(m => m.Metric).ToArray());

    private void OverlayToggle_Click(object sender, RoutedEventArgs e)
    {
        var want = _overlayToggle.IsChecked == true;
        if (want != App.IsStatsOverlayVisible)
            App.ToggleStatsOverlay();
        _overlayToggle.IsChecked = App.IsStatsOverlayVisible;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        var s = _settings.Store;
        s.OverlayShowOnStartup = _startupToggle.IsChecked == true;
        s.OverlayLocked = _unlockCheck.IsChecked != true;
        if (_layoutCombo.SelectedItem is Choice<OverlayLayout> layout)
            s.OverlayLayout = layout.Value;
        if (_refreshCombo.SelectedItem is Choice<int> refresh)
            s.OverlayRefreshMs = refresh.Value;
        s.OverlayShowLabels = _labelsCheck.IsChecked == true;
        s.OverlayColorCoded = _colorCheck.IsChecked == true;
        s.OverlayShowPeakTemps = _peaksCheck.IsChecked == true;
        s.OverlayCompact = _compactCheck.IsChecked == true;
        s.OverlayShowCalibration = _calibrationCheck.IsChecked == true;
        Save();
    }

    private void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || _fontLabel is null || _opacityLabel is null)
            return;

        _settings.Store.OverlayFontSize = (int)Math.Round(_fontSlider.Value);
        _settings.Store.OverlayOpacityPercent = (int)Math.Round(_opacitySlider.Value);
        _fontLabel.Text = $"Text size · {_settings.Store.OverlayFontSize}";
        _opacityLabel.Text = $"Background opacity · {_settings.Store.OverlayOpacityPercent}%";
        Save();
    }

    private void ResetPosition_Click(object sender, RoutedEventArgs e)
    {
        _settings.Store.OverlayCustomX = null;
        _settings.Store.OverlayCustomY = null;
        Save();
        UpdatePositionButtons();
    }

    private void Save()
    {
        _settings.SynchronizeStore();
        App.RefreshStatsOverlay();
    }

    #endregion
}
