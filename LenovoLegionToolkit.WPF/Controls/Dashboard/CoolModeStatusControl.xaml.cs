using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows.Dashboard;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

/// <summary>Live Cool Mode state plus the controls users need most often, directly on Dashboard.</summary>
public partial class CoolModeStatusControl : UserControl
{
    private readonly CoolModeController _controller = IoCContainer.Resolve<CoolModeController>();
    private readonly CoolModeSettings _settings = IoCContainer.Resolve<CoolModeSettings>();
    private readonly ThermalAwareCoolModePolicy _thermalPolicy = IoCContainer.Resolve<ThermalAwareCoolModePolicy>();
    private readonly LearnedCoolModePolicy _learnedPolicy = IoCContainer.Resolve<LearnedCoolModePolicy>();
    private readonly ThermalCharacterizer _characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
    private readonly ThermalCharacterizationSettings _charSettings = IoCContainer.Resolve<ThermalCharacterizationSettings>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();
    private readonly DashboardSettings _dashboardSettings = IoCContainer.Resolve<DashboardSettings>();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    private CoolModeActuators _lastActuators;
    private bool _haveActuators;
    private bool _isRefreshing;
    private bool _eventsAttached;
    private DateTime? _lastActionAt;
    private string _lastActionDesc = string.Empty;
    private int _cpuPeak = -1;
    private int _gpuPeak = -1;
    private IDisposable? _subscription;

    public CoolModeStatusControl()
    {
        InitializeComponent();

        _isRefreshing = true;
        _focusComboBox.ItemsSource = Enum.GetValues<ThermalFocus>().Cast<object>().ToArray();
        _profileComboBox.ItemsSource = Enum.GetValues<ThermalProfile>().Cast<object>().ToArray();
        _isRefreshing = false;

        Loaded += (_, _) => AttachEvents();
        Unloaded += (_, _) => DetachEvents();
    }

    private void AttachEvents()
    {
        if (_eventsAttached)
            return;
        _eventsAttached = true;
        _controller.Tick += OnTick;
        _characterizer.Progress += OnCalibrationProgress;
        _characterizer.Completed += OnCalibrationEnded;
        _characterizer.Failed += OnCalibrationFailed;
        _timer.Tick += Timer_Tick;
        _timer.Start();
        _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(2), TelemetrySources.Sensors);

        SetDetailsVisible(_dashboardSettings.Store.CoolModeCardExpanded);

        Refresh();
        SetCalibrationIdleText();
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        var visible = _detailsPanel.Visibility != Visibility.Visible;
        SetDetailsVisible(visible);
        _dashboardSettings.Store.CoolModeCardExpanded = visible;
        _dashboardSettings.SynchronizeStore();
    }

    private void SetDetailsVisible(bool visible)
    {
        _detailsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _collapseGlyph.Text = visible ? "⌃" : "⌄";
    }

    private void DetachEvents()
    {
        if (!_eventsAttached)
            return;
        _eventsAttached = false;
        _controller.Tick -= OnTick;
        _characterizer.Progress -= OnCalibrationProgress;
        _characterizer.Completed -= OnCalibrationEnded;
        _characterizer.Failed -= OnCalibrationFailed;
        _timer.Tick -= Timer_Tick;
        _timer.Stop();
        _subscription?.Dispose();
        _subscription = null;
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        Refresh();
        PollSensorsAsync();
    }

    private void PollSensorsAsync()
    {
        try
        {
            var snapshot = _telemetry.Latest;
            if (!snapshot.SensorsSupported || snapshot.Sensors is not { } data)
            {
                _cpuTempValue.Text = "—";
                _gpuTempValue.Text = "—";
                return;
            }

            if (data.CPU.Temperature > 0)
                _cpuPeak = Math.Max(_cpuPeak, data.CPU.Temperature);
            if (data.GPU.Temperature > 0)
                _gpuPeak = Math.Max(_gpuPeak, data.GPU.Temperature);

            _cpuTempValue.Text = FormatTemp(data.CPU.Temperature, _cpuPeak);
            _gpuTempValue.Text = FormatTemp(data.GPU.Temperature, _gpuPeak);
        }
        catch
        {
            // transient sensor read failure - keep the last shown values
        }
    }

    private string FormatTemp(int current, int peak)
    {
        if (current <= 0)
            return "—";
        return peak > 0 ? $"{Temp(current)}  ▲{Temp(peak)}" : Temp(current);
    }

    private string Temp(int celsius)
    {
        if (_applicationSettings.Store.TemperatureUnit == TemperatureUnit.F)
            return $"{celsius * 9.0 / 5.0 + 32:0}°F";
        return $"{celsius}°C";
    }

    private void OnCalibrationProgress(object? sender, ThermalCharacterizationProgress progress) =>
        Dispatcher.Invoke(() =>
        {
            _calibrationProgress.Visibility = Visibility.Visible;
            _calibrationProgress.Value = progress.Total > 0 ? progress.Completed * 100.0 / progress.Total : 0;
            var pass = progress.Target == CharacterizationLoadTarget.Cpu ? "CPU pass" : "GPU pass";
            _calibrationText.Text =
                $"Calibrating · {pass} · {progress.Completed}/{progress.Total} · fan {progress.FanLevel}/{progress.FanLevelCount} · " +
                $"power {progress.PowerPercent}% · CPU {progress.CpuTemperature}° / GPU {progress.GpuTemperature}°";
            _calibrateButton.Content = "Stop";
        });

    private void OnCalibrationEnded(object? sender, ThermalModel model) =>
        Dispatcher.Invoke(() =>
        {
            _calibrationProgress.Visibility = Visibility.Collapsed;
            _calibrateButton.Content = "Calibrate";
            _calibrationText.Text = model.IsValid
                ? $"Calibration complete · proactive profile active · throttle CPU ~{model.CpuThrottleTemperature}° / GPU ~{model.GpuThrottleTemperature}°"
                : _charSettings.Store.LastError
                  ?? "Calibration finished, but the data wasn't usable. Retry with each point settling and the load kept active.";
            Refresh();
        });

    private void OnCalibrationFailed(object? sender, string error) =>
        Dispatcher.Invoke(() =>
        {
            _calibrationProgress.Visibility = Visibility.Collapsed;
            _calibrateButton.Content = "Calibrate";
            _calibrationText.Text = $"Calibration stopped: {error}";
        });

    private async void CalibrateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_characterizer.IsRunning)
        {
            await CalibrationLauncher.StopAsync();
            return;
        }

        var (started, message) = await CalibrationLauncher.TryStartAsync(Window.GetWindow(this));
        if (started)
        {
            _calibrationProgress.Visibility = Visibility.Visible;
            _calibrationProgress.Value = 0;
            _calibrationText.Text = message;
            _calibrateButton.Content = "Stop";
        }
        else
        {
            MessageBox.Show(message, "Thermal calibration", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void SetCalibrationIdleText()
    {
        if (_characterizer.IsRunning)
            return;
        var s = _charSettings.Store;
        _calibrationText.Text = s.LastRunUtc is { } when
            ? s.LastRunSucceeded
                ? $"Thermal profile calibrated {when.ToLocalTime():g}."
                : $"Last calibration failed: {s.LastError ?? "model was invalid"}"
            : "Thermal calibration — learn this machine's thermal curve for proactive control.";
    }

    private void OnTick(object? sender, CoolModeActuators actuators)
    {
        if (_haveActuators && actuators != _lastActuators)
        {
            _lastActionDesc = Describe(_lastActuators, actuators);
            _lastActionAt = DateTime.Now;
        }
        _lastActuators = actuators;
        _haveActuators = true;
    }

    private void Refresh()
    {
        _isRefreshing = true;
        try
        {
            _overlayButton.Content = App.IsStatsOverlayVisible ? "Hide overlay" : "Show overlay";
            _enableToggle.IsChecked = _settings.Store.Enabled;

            var mode = _controller.Mode;
            _focusComboBox.SelectedItem = mode.Focus;
            _profileComboBox.SelectedItem = mode.Profile;

            var policy = _thermalPolicy.HasModel ? "proactive model"
                : _learnedPolicy.HasModel ? "learned controller"
                : "safe heuristic";
            var adaptive = _settings.Store.Config.AdaptivePowerLimits &&
                           mode.Focus == ThermalFocus.Balanced &&
                           mode.Profile == ThermalProfile.Cool
                ? $" · adaptive ceiling {_settings.Store.Config.ModerateLoadPowerLimitPercent}% → 100%"
                : string.Empty;

            // Temperature caps are the lever that works on machines that throttle-to-temperature (LOQ):
            // Cool aims lower, Performance higher (both below the hard safety ceiling, never raised).
            var effective = PerformanceModeMap.ToConfig(mode, _settings.Store.Config);
            var caps = $" · temp cap {effective.CpuTemperatureLimit}/{effective.GpuTemperatureLimit}°C";

            var status = _controller.Status;
            var battery = status.OnBattery && status.PowerCeilingPercent < 100 ? $" · battery ceiling {status.PowerCeilingPercent}%" : string.Empty;
            var (badge, color) = status.State switch
            {
                CoolModeState.Running => ("RUNNING", Color.FromRgb(91, 207, 137)),
                CoolModeState.WaitingForCustomMode => ("PAUSED", Color.FromRgb(255, 184, 107)),
                CoolModeState.Faulted => ("STOPPED", Color.FromRgb(255, 107, 107)),
                _ => ("OFF", Color.FromRgb(156, 166, 180))
            };
            _stateBadgeText.Text = badge;
            _stateBadgeText.Foreground = new SolidColorBrush(color);
            _stateBadge.Background = new SolidColorBrush(Color.FromArgb(28, color.R, color.G, color.B));
            _switchCustomButton.Visibility = status.State == CoolModeState.WaitingForCustomMode ? Visibility.Visible : Visibility.Collapsed;

            _statusText.Text = status.State switch
            {
                CoolModeState.Running => $"{mode.Focus} / {mode.Profile} · {policy}{caps}{adaptive}{battery}",
                CoolModeState.WaitingForCustomMode => $"{mode.Focus} / {mode.Profile} · {status.Reason}",
                CoolModeState.Faulted => $"Stopped after an error and restored your preset: {status.Reason}",
                _ => $"{mode.Focus} / {mode.Profile} · {policy} · enable here, or pick the Cool profile on the Modes page"
            };

            CoolModeActuators? actuators = status.Actuators ?? (_haveActuators ? _lastActuators : null);
            if (actuators is { } a && status.State != CoolModeState.Off)
            {
                _fanValue.Text = $"Level {a.FanLevel}";
                _cpuPowerValue.Text = $"{a.CpuPowerLimitPercent}%";
                _gpuPowerValue.Text = $"{a.GpuPowerLimitPercent}%";
            }
            else
            {
                _fanValue.Text = "—";
                _cpuPowerValue.Text = "—";
                _gpuPowerValue.Text = "—";
            }

            var trend = status.State == CoolModeState.Running && (Math.Abs(status.CpuTrend) >= 0.05 || Math.Abs(status.GpuTrend) >= 0.05)
                ? $" · trend CPU {Trend(status.CpuTrend)}, GPU {Trend(status.GpuTrend)}"
                : string.Empty;
            _actionText.Text = status.LastChangeAt is { } when
                ? $"Last adjustment {when:HH:mm:ss} · {status.LastChange}{trend}"
                : _lastActionAt is { } legacy
                    ? $"Last adjustment {legacy:HH:mm:ss} · {_lastActionDesc}{trend}"
                    : status.State == CoolModeState.Running ? $"Holding steady{trend}" : "No control changes this session.";

            _calibrateButton.Content = _characterizer.IsRunning ? "Stop" : "Calibrate";
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private static string Describe(CoolModeActuators from, CoolModeActuators to) => CoolModeStatus.Describe(from, to);

    private static string Trend(double perSecond) => $"{(perSecond >= 0 ? "+" : "−")}{Math.Abs(perSecond * 60):0}°/min";

    private async void SwitchCustomButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var feature = IoCContainer.Resolve<PowerModeFeature>();
            await feature.SetStateAsync(PowerModeState.GodMode);
            await feature.EnsureCorrectWindowsPowerSettingsAreSetAsync();
            await feature.EnsureGodModeStateIsAppliedAsync();
        }
        catch (PowerModeUnavailableWithoutACException)
        {
            await SnackbarHelper.ShowAsync("Custom mode unavailable on battery", "Allow Custom mode on battery on the Modes page (it runs TDP-capped).", SnackbarType.Warning);
        }
        catch (Exception ex)
        {
            await SnackbarHelper.ShowAsync("Couldn't switch to Custom", ex.Message, SnackbarType.Error);
        }
        Refresh();
    }

    private async void EnableToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        var enabled = _enableToggle.IsChecked ?? false;
        _controller.IsEnabled = enabled;

        try
        {
            if (enabled && !_controller.IsRunning)
                await _controller.StartAsync();
            else if (!enabled && _controller.IsRunning)
                await _controller.StopAsync();
        }
        finally
        {
            Refresh();
        }
    }

    private async void QuickMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing ||
            _focusComboBox.SelectedItem is not ThermalFocus focus ||
            _profileComboBox.SelectedItem is not ThermalProfile profile)
            return;

        var mode = new PerformanceMode(focus, profile);
        _settings.Store.Mode = mode;
        _settings.Store.Config = _settings.Store.Config with
        {
            Focus = focus,
            GpuPriority = focus == ThermalFocus.Gpu
        };
        _settings.SynchronizeStore();

        if (_controller.IsRunning)
        {
            await _controller.StopAsync();
            await _controller.StartAsync();
        }
        Refresh();
    }

    private void OverlayButton_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleStatsOverlay();
        Refresh();
    }

    private void OverlaySettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is LenovoLegionToolkit.WPF.Windows.MainWindow mainWindow)
            mainWindow.NavigateTo("monitor");
    }

    private void ConfigureButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new CoolModeWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
        Refresh();
    }
}
