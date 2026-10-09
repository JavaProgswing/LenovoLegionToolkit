using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;

namespace LenovoLegionToolkit.WPF.Windows;

/// <summary>
/// Click-through, non-activating stats HUD. It never polls hardware itself: it subscribes to the shared
/// <see cref="TelemetryService"/> for exactly the sources its enabled metrics need, builds a small retained
/// visual tree once per settings change, and on each sample only swaps text that actually changed. When
/// closed, its subscription is disposed and the telemetry loop stops if nothing else is watching.
/// </summary>
public class StatsOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly Brush CpuBrush = Brush("#FF57D3FF");
    private static readonly Brush GpuBrush = Brush("#FFA78BFA");
    private static readonly Brush PowerBrush = Brush("#FFFFD166");
    private static readonly Brush SystemBrush = Brush("#FF72D79A");
    private static readonly Brush GoodBrush = Brush("#FF72D79A");
    private static readonly Brush WarningBrush = Brush("#FFFFB86B");
    private static readonly Brush HotBrush = Brush("#FFFF6B6B");
    private static readonly Brush PrimaryTextBrush = Brush("#FFF4F7FB");
    private static readonly Brush SecondaryTextBrush = Brush("#FF9BA8B8");
    private static readonly Brush CellBrush = Brush("#12FFFFFF");
    private static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly ThermalCharacterizer _characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
    private readonly DashboardSettings _dashboardSettings = IoCContainer.Resolve<DashboardSettings>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();

    private readonly Border _panel = new();
    private readonly Dictionary<OverlayMetric, MetricCell> _cells = [];
    private readonly Border _calibrationPanel;
    private readonly TextBlock _calibrationTitle;
    private readonly TextBlock _calibrationDetail;

    private IDisposable? _subscription;
    private ThermalCharacterizationProgress? _calibrationProgress;
    private CoolModeActuators? _lastCoolActuators;
    private int _coolFlash;
    private int _cpuPeak = -1;
    private int _gpuPeak = -1;
    private bool _updatePending;

    public StatsOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "LLT Stats Overlay";
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _calibrationPanel = BuildCalibrationPanel(out _calibrationTitle, out _calibrationDetail);

        _panel.CornerRadius = new CornerRadius(9);
        _panel.BorderThickness = new Thickness(1);
        _panel.BorderBrush = Brush("#35FFFFFF");
        Content = _panel;

        SourceInitialized += (_, _) => ApplyInteractivity();
        Loaded += (_, _) => ApplySettings();
        SizeChanged += (_, _) => PositionFromSettings();
        MouseLeftButtonDown += OnOverlayMouseDown;

        _characterizer.Progress += OnCalibrationProgress;
        _characterizer.Completed += OnCalibrationEnded;
        _characterizer.Failed += OnCalibrationFailed;
        _telemetry.Updated += OnTelemetry;

        Closed += (_, _) =>
        {
            _telemetry.Updated -= OnTelemetry;
            _subscription?.Dispose();
            _subscription = null;
            _characterizer.Progress -= OnCalibrationProgress;
            _characterizer.Completed -= OnCalibrationEnded;
            _characterizer.Failed -= OnCalibrationFailed;
        };
    }

    /// <summary>Apply persisted appearance/metric choices. Rebuilds the cell tree and the telemetry subscription.</summary>
    public void ApplySettings()
    {
        var settings = _dashboardSettings.Store;
        var metrics = settings.ResolveOverlayMetrics().Where(e => e.Enabled).Select(e => e.Metric).ToList();
        if (settings.OverlayCompact)
            metrics = metrics.Where(m => m is OverlayMetric.CpuTemp or OverlayMetric.CpuLoad or OverlayMetric.GpuTemp or OverlayMetric.GpuLoad or OverlayMetric.BatteryPower).ToList();

        var opacity = Math.Clamp(settings.OverlayOpacityPercent, 0, 100);
        var alpha = (byte)Math.Round(255 * opacity / 100.0);
        _panel.Background = new SolidColorBrush(Color.FromArgb(alpha, 12, 16, 23));
        _panel.BorderBrush = opacity < 10 ? Brushes.Transparent : Brush("#35FFFFFF");

        var strip = settings.OverlayLayout == OverlayLayout.Strip;
        _panel.Padding = strip || settings.OverlayCompact ? new Thickness(8, 4, 8, 4) : new Thickness(10, 8, 10, 8);
        _panel.CornerRadius = new CornerRadius(strip ? 6 : 9);

        BuildContent(metrics, strip);

        // Re-subscribe at the overlay's own cadence with only the sources its metrics need.
        _subscription?.Dispose();
        _subscription = _telemetry.Subscribe(TimeSpan.FromMilliseconds(Math.Clamp(settings.OverlayRefreshMs, 500, 5000)), SourcesFor(metrics));

        if (_telemetry.Latest.Timestamp != default)
            Render(_telemetry.Latest);

        ApplyInteractivity();
        Dispatcher.BeginInvoke(PositionFromSettings, DispatcherPriority.Loaded);
    }

    private static TelemetrySources SourcesFor(IEnumerable<OverlayMetric> metrics)
    {
        var sources = TelemetrySources.None;
        foreach (var metric in metrics)
        {
            sources |= metric switch
            {
                OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit or OverlayMetric.PowerMode or OverlayMetric.Profile => TelemetrySources.PowerLimits,
                OverlayMetric.BatteryPower or OverlayMetric.BatteryPercent or OverlayMetric.BatteryRuntime => TelemetrySources.Battery,
                OverlayMetric.Memory => TelemetrySources.Memory,
                OverlayMetric.CoolMode or OverlayMetric.Time => TelemetrySources.None,
                _ => TelemetrySources.Sensors
            };
        }

        // Keep the loop alive for Cool Mode/clock-only layouts.
        return sources == TelemetrySources.None ? TelemetrySources.Battery : sources;
    }

    private void BuildContent(IReadOnlyList<OverlayMetric> metrics, bool strip)
    {
        _cells.Clear();
        var settings = _dashboardSettings.Store;
        var fontSize = Math.Clamp(settings.OverlayFontSize, 9, 24);
        var labelSize = Math.Max(8, fontSize - 4);
        var showLabels = settings.OverlayShowLabels && !settings.OverlayCompact;

        var root = new StackPanel { Orientation = strip ? Orientation.Horizontal : Orientation.Vertical };

        var groups = metrics.GroupBy(OverlayMetrics.GroupOf).ToList();
        for (var gi = 0; gi < groups.Count; gi++)
        {
            var group = groups[gi];
            var accent = GroupBrush(group.Key);

            if (strip)
            {
                if (gi > 0)
                    root.Children.Add(new Border { Width = 1, Margin = new Thickness(8, 2, 8, 2), Background = Brush("#30FFFFFF") });

                root.Children.Add(Text(GroupName(group.Key), accent, FontWeights.Bold, labelSize + 1, new Thickness(0, 0, 6, 0)));
                foreach (var metric in group)
                {
                    var cell = new MetricCell(metric, showLabels, strip: true, fontSize, labelSize);
                    _cells[metric] = cell;
                    root.Children.Add(cell.Root);
                }
                continue;
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, gi == 0 ? 0 : 4, 0, 0) };
            row.Children.Add(new Border
            {
                MinWidth = 40,
                Margin = new Thickness(0, 2, 4, 2),
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(((SolidColorBrush)accent).Color) { Opacity = 0.10 },
                BorderBrush = accent,
                BorderThickness = new Thickness(2, 0, 0, 0),
                Child = Text(GroupName(group.Key), accent, FontWeights.Bold, labelSize + 1, default)
            });

            foreach (var metric in group)
            {
                var cell = new MetricCell(metric, showLabels, strip: false, fontSize, labelSize);
                _cells[metric] = cell;
                row.Children.Add(cell.Root);
            }

            root.Children.Add(row);
        }

        if (metrics.Count == 0)
            root.Children.Add(Text("No metrics selected — Stats & Overlay page", SecondaryTextBrush, FontWeights.Medium, fontSize, default));

        _calibrationTitle.FontSize = labelSize;
        _calibrationDetail.FontSize = fontSize - 1;
        _calibrationPanel.Margin = strip ? new Thickness(8, 0, 0, 0) : new Thickness(0, 6, 0, 0);
        root.Children.Add(_calibrationPanel);
        UpdateCalibrationPanel();

        _panel.Child = root;
    }

    private void OnTelemetry(object? sender, TelemetrySnapshot snapshot)
    {
        // Coalesce: never queue more than one render on the UI thread.
        if (_updatePending)
            return;
        _updatePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _updatePending = false;
            Render(snapshot);
        }, DispatcherPriority.Background);
    }

    private void Render(TelemetrySnapshot s)
    {
        var colors = _dashboardSettings.Store.OverlayColorCoded;
        var peaks = _dashboardSettings.Store.OverlayShowPeakTemps && !_dashboardSettings.Store.OverlayCompact;

        if (s.Sensors is { } sensors)
        {
            if (sensors.CPU.Temperature > 0)
                _cpuPeak = Math.Max(_cpuPeak, sensors.CPU.Temperature);
            if (sensors.GPU.Temperature > 0)
                _gpuPeak = Math.Max(_gpuPeak, sensors.GPU.Temperature);
        }

        foreach (var (metric, cell) in _cells)
        {
            var (text, brush) = Format(metric, s, peaks);
            cell.Set(text, colors ? brush : PrimaryTextBrush);
        }

        UpdateCalibrationPanel();
    }

    private (string text, Brush brush) Format(OverlayMetric metric, TelemetrySnapshot s, bool peaks)
    {
        var cpu = s.Sensors?.CPU;
        var gpu = s.Sensors?.GPU;

        switch (metric)
        {
            case OverlayMetric.CpuTemp:
                return (TempWithPeak(cpu?.Temperature, peaks ? _cpuPeak : -1), TempBrush(cpu?.Temperature));
            case OverlayMetric.GpuTemp:
                return (TempWithPeak(gpu?.Temperature, peaks ? _gpuPeak : -1), TempBrush(gpu?.Temperature));
            case OverlayMetric.CpuLoad:
                return (Pct(cpu?.Utilization), PrimaryTextBrush);
            case OverlayMetric.GpuLoad:
                return (Pct(gpu?.Utilization), PrimaryTextBrush);
            case OverlayMetric.CpuClock:
                return (Ghz(cpu?.CoreClock), PrimaryTextBrush);
            case OverlayMetric.GpuClock:
                return (Mhz(gpu?.CoreClock), PrimaryTextBrush);
            case OverlayMetric.GpuMemoryClock:
                return (Mhz(gpu?.MemoryClock), PrimaryTextBrush);
            case OverlayMetric.CpuFan:
                return (Rpm(cpu?.FanSpeed), PrimaryTextBrush);
            case OverlayMetric.GpuFan:
                return (Rpm(gpu?.FanSpeed), PrimaryTextBrush);
            case OverlayMetric.CpuPowerLimit:
                return (Watts(s.Limits.CpuLongTermWatts), s.LimitsBatteryCapped ? PowerBrush : PrimaryTextBrush);
            case OverlayMetric.GpuPowerLimit:
                return (Watts(s.Limits.GpuTgpWatts), s.LimitsBatteryCapped ? PowerBrush : PrimaryTextBrush);
            case OverlayMetric.CpuThrottle:
                return Throttle(cpu);
            case OverlayMetric.GpuThrottle:
                return Throttle(gpu);
            case OverlayMetric.BatteryPower:
                if (s.BatteryWatts is not { } w)
                    return ("—", PrimaryTextBrush);
                return Math.Abs(w) < 0.05
                    ? ("0 W", SecondaryTextBrush)
                    : ($"{(w > 0 ? "+" : "−")}{Math.Abs(w):0.0} W", w > 0 ? GoodBrush : Math.Abs(w) >= 60 ? HotBrush : Math.Abs(w) >= 30 ? WarningBrush : PrimaryTextBrush);
            case OverlayMetric.BatteryPercent:
                if (s.Battery is not { } b)
                    return ("—", PrimaryTextBrush);
                return ($"{b.BatteryPercentage}%{(s.OnBattery ? "" : " ⚡")}", b.BatteryPercentage <= 15 ? HotBrush : b.BatteryPercentage <= 30 ? WarningBrush : PrimaryTextBrush);
            case OverlayMetric.BatteryRuntime:
                return (s.RuntimeAtAverage is { } r ? $"{(int)r.TotalHours}h {r.Minutes:00}m" : s.OnBattery ? "…" : "AC", PrimaryTextBrush);
            case OverlayMetric.PowerMode:
                return (s.PowerMode switch
                {
                    PowerModeState.Quiet => "Quiet",
                    PowerModeState.Balance => "Balance",
                    PowerModeState.Performance => "Perf",
                    PowerModeState.GodMode => s.LimitsBatteryCapped ? "Custom (capped)" : "Custom",
                    _ => "—"
                }, s.LimitsBatteryCapped ? PowerBrush : PrimaryTextBrush);
            case OverlayMetric.Profile:
                return (s.ProfileName ?? "—", PrimaryTextBrush);
            case OverlayMetric.Memory:
                return (s.MemoryUsedGb is { } used && s.MemoryTotalGb is { } total ? $"{used:0.0}/{total:0} GB" : "—",
                    s.MemoryUsedPercent >= 90 ? HotBrush : s.MemoryUsedPercent >= 75 ? WarningBrush : PrimaryTextBrush);
            case OverlayMetric.CoolMode:
                return CoolMode(s.CoolMode);
            case OverlayMetric.Time:
                return (DateTime.Now.ToString("HH:mm"), PrimaryTextBrush);
            default:
                return ("—", PrimaryTextBrush);
        }
    }

    private (string, Brush) CoolMode(CoolModeStatus status)
    {
        switch (status.State)
        {
            case CoolModeState.Running when status.Actuators is { } a:
                if (_lastCoolActuators is { } last && last != a)
                    _coolFlash = 2;
                _lastCoolActuators = a;
                var brush = _coolFlash > 0 ? WarningBrush : CpuBrush;
                if (_coolFlash > 0)
                    _coolFlash--;
                return ($"F{a.FanLevel} · {a.CpuPowerLimitPercent}/{a.GpuPowerLimitPercent}%{(status.OnBattery ? " 🔋" : "")}", brush);
            case CoolModeState.Running:
                return ("starting", CpuBrush);
            case CoolModeState.WaitingForCustomMode:
                return ("paused", WarningBrush);
            case CoolModeState.Faulted:
                return ("fault", HotBrush);
            default:
                return ("off", SecondaryTextBrush);
        }
    }

    private static (string, Brush) Throttle(SensorData? die)
    {
        if (die is not { } d || d.CoreClock < 0)
            return ("—", PrimaryTextBrush);

        var throttling = d.Utilization >= 30 && d.CoreClock > 0 && d.MaxCoreClock > 0 && d.CoreClock < d.MaxCoreClock * 85 / 100;
        return throttling ? ("THROTTLE", WarningBrush) : ("OK", GoodBrush);
    }

    private void OnCalibrationProgress(object? sender, ThermalCharacterizationProgress progress) =>
        Dispatcher.BeginInvoke(() =>
        {
            _calibrationProgress = progress;
            UpdateCalibrationPanel();
        });

    private void OnCalibrationEnded(object? sender, ThermalModel model) => Dispatcher.BeginInvoke(() =>
    {
        _calibrationProgress = null;
        UpdateCalibrationPanel();
    });

    private void OnCalibrationFailed(object? sender, string error) => Dispatcher.BeginInvoke(() =>
    {
        _calibrationProgress = null;
        UpdateCalibrationPanel();
    });

    private void UpdateCalibrationPanel()
    {
        var show = _dashboardSettings.Store.OverlayShowCalibration && _characterizer.IsRunning && !_dashboardSettings.Store.OverlayCompact;
        _calibrationPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            return;

        if (_calibrationProgress is { } p)
        {
            var percent = p.Total > 0 ? p.Completed * 100 / p.Total : 0;
            _calibrationTitle.Text = $"CALIBRATING · {percent}% ({p.Completed}/{p.Total})";
            _calibrationDetail.Text = $"{p.Target} · fan {p.FanLevel} · {p.PowerPercent}% · {p.CpuTemperature}°/{p.GpuTemperature}°";
        }
        else
        {
            _calibrationTitle.Text = "CALIBRATING · starting…";
            _calibrationDetail.Text = "Holding the first operating point.";
        }
    }

    private void OnOverlayMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_dashboardSettings.Store.OverlayLocked)
            return;

        DragMove();
        _dashboardSettings.Store.OverlayCustomX = Left;
        _dashboardSettings.Store.OverlayCustomY = Top;
        _dashboardSettings.SynchronizeStore();
    }

    /// <summary>
    /// Always a non-activating tool window (never steals focus, no taskbar/Alt-Tab entry). Locked adds
    /// WS_EX_TRANSPARENT so all input passes through to whatever is underneath.
    /// </summary>
    private void ApplyInteractivity()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (_dashboardSettings.Store.OverlayLocked)
            exStyle |= WS_EX_TRANSPARENT;
        else
            exStyle &= ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
    }

    private void PositionFromSettings()
    {
        if (!IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        const double margin = 12;
        var area = SystemParameters.WorkArea;
        var settings = _dashboardSettings.Store;

        // A persisted drag position wins over the anchor; keep it on-screen.
        if (settings.OverlayCustomX is { } customX && settings.OverlayCustomY is { } customY)
        {
            Left = Math.Clamp(customX, area.Left, Math.Max(area.Left, area.Right - ActualWidth));
            Top = Math.Clamp(customY, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight));
            return;
        }

        var anchor = settings.OverlayAnchor;
        Left = anchor switch
        {
            StatsOverlayAnchor.TopRight or StatsOverlayAnchor.BottomRight => area.Right - ActualWidth - margin,
            StatsOverlayAnchor.TopCenter or StatsOverlayAnchor.BottomCenter => area.Left + (area.Width - ActualWidth) / 2,
            _ => area.Left + margin
        };
        Top = anchor is StatsOverlayAnchor.BottomLeft or StatsOverlayAnchor.BottomRight or StatsOverlayAnchor.BottomCenter
            ? area.Bottom - ActualHeight - margin
            : area.Top + margin;
    }

    private Border BuildCalibrationPanel(out TextBlock title, out TextBlock detail)
    {
        title = Text("CALIBRATING", WarningBrush, FontWeights.SemiBold, 10, default);
        detail = Text("Starting…", PrimaryTextBrush, FontWeights.Medium, 12, default);
        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(detail);

        return new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            BorderBrush = WarningBrush,
            Background = Brush("#14FFB86B"),
            Child = stack
        };
    }

    private static Brush GroupBrush(OverlayGroup group) => group switch
    {
        OverlayGroup.Cpu => CpuBrush,
        OverlayGroup.Gpu => GpuBrush,
        OverlayGroup.Power => PowerBrush,
        _ => SystemBrush
    };

    private static string GroupName(OverlayGroup group) => group switch
    {
        OverlayGroup.Cpu => "CPU",
        OverlayGroup.Gpu => "GPU",
        OverlayGroup.Power => "PWR",
        _ => "SYS"
    };

    private static TextBlock Text(string value, Brush foreground, FontWeight weight, double size, Thickness margin) => new()
    {
        Text = value,
        Foreground = foreground,
        FontFamily = Font,
        FontWeight = weight,
        FontSize = size,
        Margin = margin,
        VerticalAlignment = VerticalAlignment.Center
    };

    private Brush TempBrush(int? celsius) => celsius switch
    {
        null or < 0 => PrimaryTextBrush,
        >= 95 => HotBrush,
        >= 85 => WarningBrush,
        _ => PrimaryTextBrush
    };

    private string TempWithPeak(int? current, int peak)
    {
        if (current is not { } c || c < 0)
            return "—";
        return peak > 0 && peak > c ? $"{Temp(c)} ▲{Temp(peak)}" : Temp(c);
    }

    private string Temp(int celsius) =>
        _applicationSettings.Store.TemperatureUnit == TemperatureUnit.F ? $"{celsius * 9.0 / 5.0 + 32:0}°F" : $"{celsius}°C";

    private static Brush Brush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    private static string Pct(int? value) => value is { } v and >= 0 ? $"{v}%" : "—";
    private static string Ghz(int? mhz) => mhz is { } v and >= 0 ? $"{v / 1000.0:0.0} GHz" : "—";
    private static string Mhz(int? mhz) => mhz is { } v and >= 0 ? $"{v} MHz" : "—";
    private static string Rpm(int? rpm) => rpm is { } v and >= 0 ? $"{v} rpm" : "—";
    private static string Watts(int? watts) => watts is { } value ? $"{value} W" : "—";

    /// <summary>One label/value pair. Only touches the visual tree when the text or colour actually changes.</summary>
    private sealed class MetricCell
    {
        private readonly TextBlock _value;
        private string? _text;
        private Brush? _brush;

        public FrameworkElement Root { get; }

        public MetricCell(OverlayMetric metric, bool showLabel, bool strip, double fontSize, double labelSize)
        {
            _value = Text("—", PrimaryTextBrush, FontWeights.SemiBold, fontSize, default);

            if (strip)
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
                if (showLabel)
                    panel.Children.Add(Text(OverlayMetrics.Label(metric), SecondaryTextBrush, FontWeights.Medium, labelSize, new Thickness(0, 0, 3, 0)));
                panel.Children.Add(_value);
                Root = panel;
                return;
            }

            var stack = new StackPanel();
            if (showLabel)
                stack.Children.Add(Text(OverlayMetrics.Label(metric), SecondaryTextBrush, FontWeights.Medium, labelSize, default));
            stack.Children.Add(_value);

            Root = new Border
            {
                MinWidth = 54,
                Margin = new Thickness(2),
                Padding = new Thickness(6, 3, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = CellBrush,
                Child = stack
            };
        }

        public void Set(string text, Brush brush)
        {
            if (!ReferenceEquals(text, _text) && text != _text)
            {
                _text = text;
                _value.Text = text;
            }

            if (!ReferenceEquals(brush, _brush))
            {
                _brush = brush;
                _value.Foreground = brush;
            }
        }
    }
}
