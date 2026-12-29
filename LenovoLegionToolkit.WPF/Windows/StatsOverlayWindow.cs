using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Controls;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;
using Microsoft.Win32;

namespace LenovoLegionToolkit.WPF.Windows;

/// <summary>
/// Click-through, non-activating host for <see cref="StatsOverlayView"/>. It never polls hardware itself: it
/// subscribes to the shared <see cref="TelemetryService"/> for the sources its metrics need, and closing it
/// ends that subscription.
/// </summary>
public class StatsOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
    private const double EdgeMargin = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly DashboardSettings _settings = IoCContainer.Resolve<DashboardSettings>();
    private readonly DispatcherTimer _presenceTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly StatsOverlayView _view = new();

    private IDisposable? _subscription;
    private bool _renderPending;
    private bool _dragging;

    private DateTime _notableUntil = DateTime.Now.AddSeconds(5);
    private DateTime _nextTopmost;
    private bool _alert;
    private bool _pointerOver;
    private string? _lastProfile;
    private double _appliedOpacity = 1;

    /// <summary>Opened only for a peek: closes itself when the peek is over.</summary>
    public bool IsTemporary { get; set; }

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
        Title = "Legion Toolkit overlay";

        // A single line with everything switched on can be wider than the screen: shrink it rather than cut it off.
        Content = new System.Windows.Controls.Viewbox { Child = _view, StretchDirection = System.Windows.Controls.StretchDirection.DownOnly };

        // Placed for real once its size is known; until then it must not flash in the corner.
        Left = -32000;

        SourceInitialized += (_, _) => ApplyInteractivity();
        Loaded += (_, _) => ApplySettings();
        SizeChanged += (_, _) => PlaceOnScreen();
        MouseLeftButtonDown += Overlay_MouseLeftButtonDown;

        _telemetry.Updated += Telemetry_Updated;
        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
        _presenceTimer.Tick += (_, _) => UpdatePresence();
        _presenceTimer.Start();

        Closed += (_, _) =>
        {
            _presenceTimer.Stop();
            _telemetry.Updated -= Telemetry_Updated;
            SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
            _subscription?.Dispose();
            _subscription = null;
        };
    }

    /// <summary>Apply changed settings: look, metrics, refresh rate and position.</summary>
    public void ApplySettings()
    {
        _view.Configure();

        var s = _settings.Store;
        var sources = SourcesFor(_view.Metrics);

        // Profile switches and warnings have to be noticed even when those values are not on screen.
        if (s.OverlayVisibility != OverlayVisibilityMode.Always)
            sources |= TelemetrySources.Sensors | TelemetrySources.Battery | TelemetrySources.PowerLimits;

        // Subscribe again before letting go of the old one, so the sampler doesn't stop and start in between.
        var previous = _subscription;
        _subscription = _telemetry.Subscribe(TimeSpan.FromMilliseconds(Math.Clamp(s.OverlayRefreshMs, 500, 5000)), sources);
        previous?.Dispose();

        if (_telemetry.Latest.Timestamp != default)
            Render(_telemetry.Latest);

        ApplyInteractivity();
        Peek(TimeSpan.FromSeconds(4));
        Dispatcher.BeginInvoke(PlaceOnScreen, DispatcherPriority.Loaded);
    }

    private static TelemetrySources SourcesFor(IEnumerable<OverlayMetric> metrics)
    {
        var sources = TelemetrySources.None;
        foreach (var metric in metrics)
        {
            sources |= metric switch
            {
                // The temperature colour and heat warning depend on the limit of the current mode.
                OverlayMetric.CpuTemp or OverlayMetric.GpuTemp or OverlayMetric.CpuThrottle or OverlayMetric.GpuThrottle => TelemetrySources.Sensors | TelemetrySources.PowerLimits,
                OverlayMetric.CpuPowerLimit or OverlayMetric.GpuPowerLimit or OverlayMetric.PowerMode or OverlayMetric.Profile or OverlayMetric.CoolMode => TelemetrySources.PowerLimits,
                OverlayMetric.BatteryPower or OverlayMetric.BatteryPercent or OverlayMetric.BatteryRuntime => TelemetrySources.Battery,
                OverlayMetric.Memory or OverlayMetric.Time => TelemetrySources.Memory,
                _ => TelemetrySources.Sensors
            };
        }

        return sources == TelemetrySources.None ? TelemetrySources.Memory : sources;
    }

    private void Telemetry_Updated(object? sender, TelemetrySnapshot snapshot)
    {
        // Never queue more than one render on the UI thread.
        if (_renderPending)
            return;

        _renderPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _renderPending = false;
            try
            {
                Render(_telemetry.Latest);
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Overlay render failed.", ex);
            }
        }, DispatcherPriority.Background);
    }

    private void Render(TelemetrySnapshot s)
    {
        _alert = NeedsAttention(s);

        if (s.ProfileName is not null && s.ProfileName != _lastProfile)
        {
            if (_lastProfile is not null)
                Peek();
            _lastProfile = s.ProfileName;
        }

        _view.Render(s);
    }

    private bool NeedsAttention(TelemetrySnapshot s)
    {
        var hot = _settings.Store.OverlayAlertTemperature;
        if (s.Sensors is { } sensors && (sensors.CPU.Temperature >= hot || sensors.GPU.Temperature >= hot))
            return true;

        return s.OnBattery && s.Battery is { } b && b.BatteryPercentage <= _settings.Store.OverlayAlertBatteryPercent;
    }

    /// <summary>Show at full strength for a few seconds.</summary>
    public void Peek(TimeSpan? duration = null)
    {
        var until = DateTime.Now + (duration ?? TimeSpan.FromSeconds(6));
        if (until > _notableUntil)
            _notableUntil = until;
        UpdatePresence();
    }

    private void UpdatePresence()
    {
        var s = _settings.Store;
        var now = DateTime.Now;
        var notable = _alert || now < _notableUntil;

        if (IsTemporary && now >= _notableUntil)
        {
            Close();
            return;
        }

        var target = s.OverlayVisibility switch
        {
            _ when IsTemporary || !s.OverlayLocked => 1.0,
            OverlayVisibilityMode.AlertsOnly => notable ? 1.0 : 0.0,
            OverlayVisibilityMode.Smart => notable ? 1.0 : Math.Clamp(s.OverlayIdleOpacityPercent, 20, 100) / 100.0,
            _ => 1.0
        };

        // Get out of the way of the mouse - unless it is there to move the overlay.
        _pointerOver = IsPointerWithin(_pointerOver ? 24 : 4);
        if (s.OverlayFadeOnHover && s.OverlayLocked && _pointerOver)
            target = Math.Min(target, 0.1);

        if (target > 0 && now >= _nextTopmost)
        {
            // Other always-on-top windows can end up above us; quietly go back to the top.
            // The taskbar and display scaling can change too, so check the position along the way.
            _nextTopmost = now.AddSeconds(2);
            StayOnTop();
            PlaceOnScreen();
        }

        // Five checks a second are only needed to get out of the way of the mouse.
        var watchMouse = s.OverlayFadeOnHover && s.OverlayLocked && (target > 0 || _pointerOver);
        var interval = TimeSpan.FromMilliseconds(watchMouse ? 200 : 1000);
        if (_presenceTimer.Interval != interval)
            _presenceTimer.Interval = interval;

        if (Math.Abs(target - _appliedOpacity) < 0.01)
            return;

        _appliedOpacity = target;
        BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(target > Opacity ? 150 : 350)));
    }

    private void StayOnTop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    private bool IsPointerWithin(double margin)
    {
        if (!IsLoaded || !GetCursorPos(out var p) || PresentationSource.FromVisual(this) is not { CompositionTarget: { } target })
            return false;

        var dip = target.TransformFromDevice.Transform(new Point(p.X, p.Y));
        var area = new Rect(Left, Top, ActualWidth, ActualHeight);
        area.Inflate(margin, margin);
        return area.Contains(dip);
    }

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.Store.OverlayLocked)
            return;

        _dragging = true;
        try
        {
            DragMove();
        }
        finally
        {
            _dragging = false;
        }

        // Remember the distance to the nearest edges, so a size change grows towards the middle of the screen.
        var area = SystemParameters.WorkArea;
        var s = _settings.Store;
        s.OverlayCustomFromRight = Left + ActualWidth / 2 > area.Left + area.Width / 2;
        s.OverlayCustomFromBottom = Top + ActualHeight / 2 > area.Top + area.Height / 2;
        s.OverlayCustomX = s.OverlayCustomFromRight ? area.Right - Left - ActualWidth : Left;
        s.OverlayCustomY = s.OverlayCustomFromBottom ? area.Bottom - Top - ActualHeight : Top;
        _settings.SynchronizeStore();
        PlaceOnScreen();
        App.NotifyStatsOverlayChanged();
    }

    /// <summary>
    /// Always a non-activating tool window (never takes focus, not in the taskbar or Alt+Tab). Locked also makes
    /// it click-through.
    /// </summary>
    private void ApplyInteractivity()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var locked = _settings.Store.OverlayLocked;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        exStyle = locked ? exStyle | WS_EX_TRANSPARENT : exStyle & ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);

        Cursor = locked ? null : Cursors.SizeAll;
        if (locked)
            return;

        // Fully transparent pixels can't be grabbed.
        if (_settings.Store.OverlayOpacityPercent < 30)
            _view.Background = new SolidColorBrush(Color.FromArgb(77, 16, 19, 25));
        _view.BorderBrush = new SolidColorBrush((Color)FindResource("SystemAccentColorSecondary"));
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(PlaceOnScreen, DispatcherPriority.Background);

    private void PlaceOnScreen()
    {
        if (!IsLoaded || _dragging || ActualWidth <= 0 || ActualHeight <= 0 || UiSnapshot.IsActive)
            return;

        var area = SystemParameters.WorkArea;
        var s = _settings.Store;
        double left, top;
        MaxWidth = area.Width;

        if (s.OverlayCustomX is { } x && s.OverlayCustomY is { } y)
        {
            left = s.OverlayCustomFromRight ? area.Right - ActualWidth - x : x;
            top = s.OverlayCustomFromBottom ? area.Bottom - ActualHeight - y : y;
        }
        else
        {
            left = s.OverlayAnchor switch
            {
                StatsOverlayAnchor.TopRight or StatsOverlayAnchor.BottomRight => area.Right - ActualWidth - EdgeMargin,
                StatsOverlayAnchor.TopCenter or StatsOverlayAnchor.BottomCenter => area.Left + (area.Width - ActualWidth) / 2,
                _ => area.Left + EdgeMargin
            };
            top = s.OverlayAnchor is StatsOverlayAnchor.BottomLeft or StatsOverlayAnchor.BottomRight or StatsOverlayAnchor.BottomCenter
                ? area.Bottom - ActualHeight - EdgeMargin
                : area.Top + EdgeMargin;
        }

        // Whatever was saved, it stays on the screen that is there now.
        Left = Math.Round(Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - ActualWidth)));
        Top = Math.Round(Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight)));
    }
}
