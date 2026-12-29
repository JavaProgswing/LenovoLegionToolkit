using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows.Dashboard;
using Wpf.Ui.Common;
using Button = Wpf.Ui.Controls.Button;

namespace LenovoLegionToolkit.WPF.Pages;

/// <summary>Live values, and everything about the overlay with a live preview.</summary>
public partial class MonitorPage
{
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly DashboardSettings _settings = IoCContainer.Resolve<DashboardSettings>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private readonly Dictionary<string, TextBlock> _values = [];
    private readonly Dictionary<OverlayMetric, ToggleButton> _metricChips = [];
    private readonly Dictionary<StatsOverlayAnchor, Button> _positionButtons = [];

    private IDisposable? _subscription;
    private bool _refreshing;

    public MonitorPage()
    {
        _refreshing = true;
        InitializeComponent();

        _layoutCombo.ItemsSource = new[]
        {
            new Choice<OverlayLayout>(OverlayLayout.Panel, "Panel"),
            new Choice<OverlayLayout>(OverlayLayout.Strip, "Single line")
        };
        _visibilityCombo.ItemsSource = new[]
        {
            new Choice<OverlayVisibilityMode>(OverlayVisibilityMode.Always, "Always visible"),
            new Choice<OverlayVisibilityMode>(OverlayVisibilityMode.Smart, "Dimmed when idle"),
            new Choice<OverlayVisibilityMode>(OverlayVisibilityMode.AlertsOnly, "Only for warnings")
        };
        _refreshCombo.ItemsSource = new[]
        {
            new Choice<int>(500, "0.5 seconds"),
            new Choice<int>(1000, "1 second"),
            new Choice<int>(2000, "2 seconds"),
            new Choice<int>(5000, "5 seconds")
        };

        BuildCards();
        BuildMetricChips();
        BuildPositionGrid();
        _refreshing = false;

        // Sliders fire for every step; write the file and touch the real overlay once they rest.
        _saveTimer.Tick += (_, _) => SaveNow();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                LoadSettings();
                App.StatsOverlayChanged += App_StatsOverlayChanged;
                _telemetry.Updated += Telemetry_Updated;
                _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(1), TelemetrySources.All);
                if (_telemetry.Latest.Timestamp != default)
                    Render(_telemetry.Latest);
            }
            else
            {
                App.StatsOverlayChanged -= App_StatsOverlayChanged;
                _telemetry.Updated -= Telemetry_Updated;
                _subscription?.Dispose();
                _subscription = null;
                if (_saveTimer.IsEnabled)
                    SaveNow();
            }
        };
    }

    #region Live values

    private static readonly (string Group, Color Accent, string[] Keys)[] Cards =
    [
        ("CPU", Color.FromRgb(0x4C, 0xB4, 0xF0), ["Temperature", "Load", "Clock", "Fan", "Power limit"]),
        ("GPU", Color.FromRgb(0x9D, 0x86, 0xF0), ["Temperature", "Load", "Clock", "Fan", "Power limit"]),
        ("Battery", Color.FromRgb(0x4C, 0xC3, 0x7A), ["Charge", "Power", "1 min average", "Time left", "Source"]),
        ("System", Color.FromRgb(0xF0, 0xA8, 0x3C), ["Mode", "Lenovo power", "Keep cool", "Memory", "GPU memory clock"])
    ];

    private void BuildCards()
    {
        foreach (var (group, accent, keys) in Cards)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = group, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(accent), Margin = new Thickness(0, 0, 0, 8) });

            foreach (var key in keys)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var value = new TextBlock { Text = "–", FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Right };
                value.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                var label = new TextBlock { Text = key, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                label.SetResourceReference(StyleProperty, "Caption");
                label.TextWrapping = TextWrapping.NoWrap;
                DockPanel.SetDock(label, Dock.Left);
                row.Children.Add(label);
                row.Children.Add(value);
                stack.Children.Add(row);
                _values[$"{group}/{key}"] = value;
            }

            var card = new Border { Margin = new Thickness(4), Child = stack };
            card.SetResourceReference(StyleProperty, "Panel");
            _cards.Children.Add(card);
        }

        SizeChanged += (_, e) => _cards.Columns = e.NewSize.Width switch { < 460 => 1, < 980 => 2, _ => 4 };
    }

    private void Set(string key, string value)
    {
        var text = _values[key];
        if (text.Text == value)
            return;

        text.Text = value;
        text.ToolTip = value.Length > 14 ? value : null;
    }

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() =>
    {
        try
        {
            Render(s);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Stats page render failed.", ex);
        }
    });

    private void Render(TelemetrySnapshot s)
    {
        RenderDie("CPU", s.Sensors?.CPU, s.Limits.CpuTemperatureLimit, s.Limits.CpuLongTermWatts);
        RenderDie("GPU", s.Sensors?.GPU, s.Limits.GpuTemperatureLimit, s.Limits.GpuTgpWatts);

        Set("Battery/Charge", s.Battery is { } b ? $"{b.BatteryPercentage}%" : "–");
        Set("Battery/Power", Signed(s.BatteryWatts));
        Set("Battery/1 min average", Signed(s.BatteryWattsAvg1Min));
        Set("Battery/Time left", s.RuntimeAtAverage is { } r ? $"{(int)r.TotalHours}h {r.Minutes:00}m" : "–");
        Set("Battery/Source", s.Adapter switch
        {
            PowerAdapterStatus.Disconnected => "Battery",
            PowerAdapterStatus.ConnectedLowWattage => "Low-power charger",
            PowerAdapterStatus.Connected => "Charger",
            _ => "–"
        });

        Set("System/Mode", s.ProfileName ?? "By hand");
        Set("System/Lenovo power", s.PowerMode is { } mode ? $"{ProfileVisuals.PowerModeName(mode)}{(s.LimitsBatteryCapped ? " (limited)" : string.Empty)}" : "–");
        Set("System/Keep cool", ProfileVisuals.CoolingName(s.Cooling) ?? "Off");
        Set("System/Memory", s.MemoryUsedGb is { } used && s.MemoryTotalGb is { } total ? $"{used:0.0} / {total:0} GB" : "–");
        Set("System/GPU memory clock", s.Sensors is { } sensors ? Number(sensors.GPU.MemoryClock, " MHz") : "–");

        _preview.Render(s);
    }

    private void RenderDie(string group, SensorData? data, int? temperatureLimit, int? watts)
    {
        if (data is { } d)
        {
            Set($"{group}/Temperature", d.Temperature > 0 ? Temperature(d.Temperature) + (ThermalState.IsThrottling(d, temperatureLimit) ? ", at limit" : string.Empty) : "–");
            Set($"{group}/Load", Number(d.Utilization, "%"));
            Set($"{group}/Clock", d.CoreClock >= 0 ? $"{d.CoreClock / 1000.0:0.0} GHz" : "–");
            Set($"{group}/Fan", Number(d.FanSpeed, " rpm"));
        }
        Set($"{group}/Power limit", watts is { } w ? $"{w} W" : "–");
    }

    private static string Number(int value, string unit) => value < 0 ? "–" : $"{value}{unit}";

    private static string Signed(double? watts) => watts is not { } w ? "–" : Math.Abs(w) < 0.05 ? "0 W" : $"{(w > 0 ? "+" : "−")}{Math.Abs(w):0.0} W";

    private string Temperature(int celsius) => _applicationSettings.Store.TemperatureUnit == TemperatureUnit.F ? $"{celsius * 9.0 / 5.0 + 32:0} °F" : $"{celsius} °C";

    #endregion

    #region Overlay

    private void BuildMetricChips()
    {
        foreach (var group in Enum.GetValues<OverlayMetric>().GroupBy(OverlayMetrics.GroupOf).OrderBy(g => g.Key))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var name = new TextBlock { Text = OverlayMetrics.GroupName(group.Key), Width = 72, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 6, 0, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            DockPanel.SetDock(name, Dock.Left);
            row.Children.Add(name);

            var chips = new WrapPanel();
            foreach (var metric in group.OrderBy(OverlayMetrics.Order))
            {
                var chip = new ToggleButton { Content = OverlayMetrics.ShortName(metric) };
                chip.SetResourceReference(StyleProperty, "Chip");
                AutomationProperties.SetName(chip, $"{OverlayMetrics.GroupName(group.Key)} {OverlayMetrics.ShortName(metric)}");
                chip.Click += (_, _) =>
                {
                    _settings.Store.ResolveOverlayMetrics().First(e => e.Metric == metric).Enabled = chip.IsChecked == true;
                    Changed();
                };
                _metricChips[metric] = chip;
                chips.Children.Add(chip);
            }
            row.Children.Add(chips);
            _metricGroups.Children.Add(row);
        }
    }

    private void BuildPositionGrid()
    {
        (StatsOverlayAnchor Anchor, string Name, HorizontalAlignment X, VerticalAlignment Y)[] positions =
        [
            (StatsOverlayAnchor.TopLeft, "Top left", HorizontalAlignment.Left, VerticalAlignment.Top),
            (StatsOverlayAnchor.TopCenter, "Top middle", HorizontalAlignment.Center, VerticalAlignment.Top),
            (StatsOverlayAnchor.TopRight, "Top right", HorizontalAlignment.Right, VerticalAlignment.Top),
            (StatsOverlayAnchor.BottomLeft, "Bottom left", HorizontalAlignment.Left, VerticalAlignment.Bottom),
            (StatsOverlayAnchor.BottomCenter, "Bottom middle", HorizontalAlignment.Center, VerticalAlignment.Bottom),
            (StatsOverlayAnchor.BottomRight, "Bottom right", HorizontalAlignment.Right, VerticalAlignment.Bottom)
        ];

        foreach (var (anchor, name, x, y) in positions)
        {
            // Each button is a tiny screen with the overlay drawn where it would be.
            var mark = new Border { Width = 12, Height = 5, CornerRadius = new CornerRadius(1), HorizontalAlignment = x, VerticalAlignment = y };
            var button = new Button
            {
                Content = new Grid { Width = 28, Height = 16, Children = { mark } },
                Margin = new Thickness(2),
                Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ToolTip = name
            };
            mark.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = button });
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) =>
            {
                var s = _settings.Store;
                s.OverlayAnchor = anchor;
                s.OverlayCustomX = null;
                s.OverlayCustomY = null;
                s.OverlayLocked = true;
                _unlockButton.IsChecked = false;
                Changed();
            };
            _positionButtons[anchor] = button;
            _positionGrid.Children.Add(button);
        }
    }

    private void App_StatsOverlayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _overlayToggle.IsChecked = App.IsStatsOverlayVisible;
        UpdateDependentControls();
    });

    private void LoadSettings()
    {
        _refreshing = true;
        try
        {
            var s = _settings.Store;
            s.Migrate();

            _overlayToggle.IsChecked = App.IsStatsOverlayVisible;
            _unlockButton.IsChecked = !s.OverlayLocked;
            _layoutCombo.SelectedItem = _layoutCombo.Items.OfType<Choice<OverlayLayout>>().First(c => c.Value == s.OverlayLayout);
            _visibilityCombo.SelectedItem = _visibilityCombo.Items.OfType<Choice<OverlayVisibilityMode>>().First(c => c.Value == s.OverlayVisibility);
            _alertCombo.ItemsSource = new[] { 80, 85, 88, 90, 92, 95, 98 }.Select(t => new Choice<int>(t, Temperature(t))).ToArray();
            _alertCombo.SelectedItem = _alertCombo.Items.OfType<Choice<int>>().MinBy(c => Math.Abs(c.Value - s.OverlayAlertTemperature));
            _refreshCombo.SelectedItem = _refreshCombo.Items.OfType<Choice<int>>().MinBy(c => Math.Abs(c.Value - s.OverlayRefreshMs));
            _fontSlider.Value = s.OverlayFontSize;
            _opacitySlider.Value = s.OverlayOpacityPercent;
            _idleSlider.Value = s.OverlayIdleOpacityPercent;
            _labelsChip.IsChecked = s.OverlayShowLabels;
            _colorChip.IsChecked = s.OverlayColorCoded;
            _peaksChip.IsChecked = s.OverlayShowPeakTemps;
            _hoverToggle.IsChecked = s.OverlayFadeOnHover;
            UpdateChips();
            UpdateDependentControls();
            _preview.Configure();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void UpdateChips()
    {
        foreach (var entry in _settings.Store.ResolveOverlayMetrics())
        {
            if (_metricChips.TryGetValue(entry.Metric, out var chip))
                chip.IsChecked = entry.Enabled;
        }
    }

    /// <summary>Labels, and rows that only mean something with certain choices.</summary>
    private void UpdateDependentControls()
    {
        var s = _settings.Store;
        _fontLabel.Text = $"{s.OverlayFontSize}";
        _opacityLabel.Text = $"{s.OverlayOpacityPercent}%";
        _idleLabel.Text = $"{s.OverlayIdleOpacityPercent}%";

        _labelsChip.IsEnabled = s.OverlayLayout == OverlayLayout.Panel;
        _idleCard.Visibility = s.OverlayVisibility == OverlayVisibilityMode.Smart ? Visibility.Visible : Visibility.Collapsed;
        _alertCard.Visibility = s.OverlayVisibility == OverlayVisibilityMode.Always ? Visibility.Collapsed : Visibility.Visible;
        _visibilityHeader.Subtitle = s.OverlayVisibility switch
        {
            OverlayVisibilityMode.Smart => "Bright when it gets hot, the battery is low or the mode changes.",
            OverlayVisibilityMode.AlertsOnly => "Hidden until it gets hot, the battery is low or the mode changes.",
            _ => string.Empty
        };

        var byHand = s.OverlayCustomX is not null;
        _positionHeader.Subtitle = !s.OverlayLocked
            ? App.IsStatsOverlayVisible ? "Drag the overlay, then switch \"Move by hand\" off." : "Show the overlay to move it."
            : byHand ? "Placed by hand." : string.Empty;
        foreach (var (anchor, button) in _positionButtons)
            button.Appearance = !byHand && anchor == s.OverlayAnchor ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void ApplyPreset(params OverlayMetric[] metrics)
    {
        foreach (var entry in _settings.Store.ResolveOverlayMetrics())
            entry.Enabled = metrics.Contains(entry.Metric);
        UpdateChips();
        Changed();
    }

    private void PresetMinimal_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.CpuTemp, OverlayMetric.GpuTemp, OverlayMetric.BatteryPower);

    private void PresetGaming_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.CpuTemp, OverlayMetric.CpuLoad, OverlayMetric.CpuClock, OverlayMetric.CpuThrottle,
            OverlayMetric.GpuTemp, OverlayMetric.GpuLoad, OverlayMetric.GpuClock, OverlayMetric.GpuThrottle, OverlayMetric.Memory);

    private void PresetBattery_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(OverlayMetric.CpuTemp, OverlayMetric.BatteryPower, OverlayMetric.BatteryPercent, OverlayMetric.BatteryRuntime, OverlayMetric.Profile);

    private void OverlayToggle_Click(object sender, RoutedEventArgs e) => App.SetStatsOverlayVisible(_overlayToggle.IsChecked == true);

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        var s = _settings.Store;
        s.OverlayLocked = _unlockButton.IsChecked != true;
        s.OverlayShowLabels = _labelsChip.IsChecked == true;
        s.OverlayColorCoded = _colorChip.IsChecked == true;
        s.OverlayShowPeakTemps = _peaksChip.IsChecked == true;
        s.OverlayFadeOnHover = _hoverToggle.IsChecked == true;
        if (_layoutCombo.SelectedItem is Choice<OverlayLayout> layout)
            s.OverlayLayout = layout.Value;
        if (_visibilityCombo.SelectedItem is Choice<OverlayVisibilityMode> visibility)
            s.OverlayVisibility = visibility.Value;
        if (_alertCombo.SelectedItem is Choice<int> alert)
            s.OverlayAlertTemperature = alert.Value;
        if (_refreshCombo.SelectedItem is Choice<int> refresh)
            s.OverlayRefreshMs = refresh.Value;
        Changed();
    }

    private void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing)
            return;

        var s = _settings.Store;
        s.OverlayFontSize = (int)Math.Round(_fontSlider.Value);
        s.OverlayOpacityPercent = (int)Math.Round(_opacitySlider.Value);
        s.OverlayIdleOpacityPercent = (int)Math.Round(_idleSlider.Value);
        Changed();
    }

    /// <summary>The preview follows at once, the overlay and the settings file shortly after.</summary>
    private void Changed()
    {
        UpdateDependentControls();
        _preview.Configure();
        if (_telemetry.Latest.Timestamp != default)
            _preview.Render(_telemetry.Latest);

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        _settings.SynchronizeStore();
        App.RefreshStatsOverlay();
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) =>
        new KeybindSettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

    #endregion
}
