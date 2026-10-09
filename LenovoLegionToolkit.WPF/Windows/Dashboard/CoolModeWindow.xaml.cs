using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Utils;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class CoolModeWindow
{
    private readonly CoolModeController _controller = IoCContainer.Resolve<CoolModeController>();
    private readonly CoolModeSettings _settings = IoCContainer.Resolve<CoolModeSettings>();
    private readonly LearnedCoolModePolicy _learnedPolicy = IoCContainer.Resolve<LearnedCoolModePolicy>();
    private readonly ThermalAwareCoolModePolicy _thermalPolicy = IoCContainer.Resolve<ThermalAwareCoolModePolicy>();
    private readonly ThermalCharacterizer _characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
    private readonly ThermalCharacterizationSettings _charSettings = IoCContainer.Resolve<ThermalCharacterizationSettings>();
    private readonly FanQuantizer _quantizer = IoCContainer.Resolve<FanQuantizer>();
    private readonly Stopwatch _calibrationStopwatch = new();

    public CoolModeWindow(int selectedTab = 0)
    {
        InitializeComponent();

        _focusComboBox.ItemsSource = Enum.GetValues<ThermalFocus>().Cast<object>().ToArray();
        _profileComboBox.ItemsSource = Enum.GetValues<ThermalProfile>().Cast<object>().ToArray();

        var store = _settings.Store;
        _enableCheckBox.IsChecked = store.Enabled;
        _focusComboBox.SelectedItem = store.Mode.Focus;
        _profileComboBox.SelectedItem = store.Mode.Profile;
        _targetSlider.Value = Math.Clamp(store.Config.TargetTemperature, (int)_targetSlider.Minimum, (int)_targetSlider.Maximum);
        _adaptivePowerCheckBox.IsChecked = store.Config.AdaptivePowerLimits;
        _moderatePowerSlider.Value = Math.Clamp(store.Config.ModerateLoadPowerLimitPercent, (int)_moderatePowerSlider.Minimum, (int)_moderatePowerSlider.Maximum);
        _fullPowerSlider.Value = Math.Clamp(store.Config.FullPowerUtilizationPercent, (int)_fullPowerSlider.Minimum, (int)_fullPowerSlider.Maximum);
        _loggingCheckBox.IsChecked = store.LoggingEnabled;

        _lookaheadSlider.Value = Math.Clamp(store.Config.LookaheadSeconds, (int)_lookaheadSlider.Minimum, (int)_lookaheadSlider.Maximum);
        _fanHoldSlider.Value = Math.Clamp(store.Config.FanDownHoldTicks, (int)_fanHoldSlider.Minimum, (int)_fanHoldSlider.Maximum);
        _minPowerSlider.Value = Math.Clamp(store.Config.MinPowerPercent, (int)_minPowerSlider.Minimum, (int)_minPowerSlider.Maximum);
        _criticalSlider.Value = Math.Clamp(store.Config.CriticalTemperature, (int)_criticalSlider.Minimum, (int)_criticalSlider.Maximum);

        _cinebenchPath.Text = _charSettings.Store.CinebenchPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_cinebenchPath.Text))
            _cinebenchPath.Text = CinebenchLocator.Detect() ?? string.Empty;

        _tabs.SelectedIndex = Math.Clamp(selectedTab, 0, _tabs.Items.Count - 1);
        UpdateLabels();
        UpdateModelStatus();
        UpdateCalibrateStatus();
        UpdateOverlayButton();

        _characterizer.Progress += OnCharacterizerProgress;
        _characterizer.Completed += OnCharacterizerCompleted;
        _characterizer.Failed += OnCharacterizerFailed;
        Closed += (_, _) =>
        {
            _characterizer.Progress -= OnCharacterizerProgress;
            _characterizer.Completed -= OnCharacterizerCompleted;
            _characterizer.Failed -= OnCharacterizerFailed;
        };
    }

    private void UpdateModelStatus()
    {
        if (_thermalPolicy.Model is { IsValid: true } model)
        {
            _modelStatus.Text = "Proactive thermal profile active";
            _modelDetails.Text = $"{model.SampleCount} samples · CPU throttle {model.CpuThrottleTemperature} °C · GPU throttle {model.GpuThrottleTemperature} °C. " +
                                 "The profile predicts steady temperature at each fan/power/load point; safety clamps and live-temperature fan escalation still apply.";
            _removeModelButton.IsEnabled = true;
            _removeModelButton.Content = "Remove profile";
        }
        else if (_learnedPolicy.HasModel)
        {
            _modelStatus.Text = "Learned residual controller active";
            _modelDetails.Text = "cool_model.json is supplying bounded actuator deltas. A calibrated thermal profile is preferred because it predicts per-die temperature and throttle headroom directly.";
            _removeModelButton.IsEnabled = true;
            _removeModelButton.Content = "Remove model";
        }
        else
        {
            _modelStatus.Text = "Built-in heuristic active (no profile yet)";
            _modelDetails.Text = "Cool Mode still works: the deterministic fallback ramps fans first and stays inside the configured power and temperature limits. Run Active calibration below to learn this machine's thermal curve and switch to proactive, anti-throttle control.";
            _removeModelButton.IsEnabled = false;
            _removeModelButton.Content = "Remove profile";
        }
    }

    private void UpdateCalibrateStatus()
    {
        _calibrateEstimate.Text =
            $"Default sweep: {_characterizer.EstimatedPointCount} operating points, about {FormatDuration(_characterizer.EstimatedDuration)}. " +
            $"Each point holds one fan level (of {_quantizer.LevelCount}) and a CPU/GPU power-limit % and records the steady temperature. " +
            "Keep the laptop plugged in and avoid heavy use during the run.";

        if (_characterizer.IsRunning)
        {
            _calibrateButton.Content = "Stop";
            _calibrateProgress.Visibility = Visibility.Visible;
            _calibrateStatus.Text = "Calibrating… your original GodMode preset will be restored when this finishes or is stopped.";
            return;
        }

        _calibrateButton.Content = "Calibrate";
        _calibrateProgress.Visibility = Visibility.Collapsed;
        var settings = _charSettings.Store;
        if (settings.LastRunUtc is { } lastRun)
        {
            _calibrateStatus.Text = settings.LastRunSucceeded
                ? $"Last successful run {lastRun.ToLocalTime():g} · {settings.LastSampleCount} samples.{ScoreSuffix()}"
                : $"Last run failed {lastRun.ToLocalTime():g} after {settings.LastSampleCount} samples · {settings.LastError ?? "model was invalid"}";
        }
        else
        {
            _calibrateStatus.Text = "Not yet calibrated.";
        }
    }

    private void OnCharacterizerProgress(object? sender, ThermalCharacterizationProgress progress) =>
        Dispatcher.Invoke(() =>
        {
            var percent = progress.Total > 0 ? progress.Completed * 100.0 / progress.Total : 0;
            _calibrateProgress.Visibility = Visibility.Visible;
            _calibrateProgress.Value = percent;
            var pass = progress.Target == CharacterizationLoadTarget.Cpu ? "CPU pass" : "GPU pass";
            _calibrateStatus.Text =
                $"{pass} · point {progress.Completed}/{progress.Total} · fan {progress.FanLevel}/{progress.FanLevelCount} · power {progress.PowerPercent}% · " +
                $"CPU {progress.CpuTemperature} °C / GPU {progress.GpuTemperature} °C{EtaSuffix(progress)}";
        });

    private string EtaSuffix(ThermalCharacterizationProgress progress)
    {
        if (!_calibrationStopwatch.IsRunning || progress.Completed <= 0 || progress.Completed >= progress.Total)
            return string.Empty;
        var perPoint = _calibrationStopwatch.Elapsed.TotalSeconds / progress.Completed;
        var remaining = TimeSpan.FromSeconds(perPoint * (progress.Total - progress.Completed));
        return $" · ~{FormatDuration(remaining)} left";
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes >= 1)
            return span.Minutes > 0 && span.Seconds > 0 && span.TotalHours < 1
                ? $"{span.Minutes} min {span.Seconds} s"
                : $"{(int)span.TotalMinutes} min";
        return $"{Math.Max(1, (int)span.TotalSeconds)} s";
    }

    private void OnCharacterizerCompleted(object? sender, ThermalModel model) =>
        Dispatcher.Invoke(() =>
        {
            _calibrationStopwatch.Stop();
            _calibrateButton.Content = "Calibrate";
            _calibrateProgress.Visibility = Visibility.Collapsed;
            UpdateModelStatus();

            if (model.IsValid)
            {
                var score = ScoreSuffix();
                _calibrateStatus.Text =
                    $"Calibration complete — proactive profile active. Throttle onset: CPU ~{model.CpuThrottleTemperature} °C, " +
                    $"GPU ~{model.GpuThrottleTemperature} °C · {model.SampleCount} samples.{score}";
            }
            else
            {
                _calibrateStatus.Text =
                    $"Calibration finished but produced no usable model. {_charSettings.Store.LastError ?? "Let each point settle and keep the selected CPU/GPU load active."}";
            }
        });

    private void OnCharacterizerFailed(object? sender, string error) =>
        Dispatcher.Invoke(() =>
        {
            _calibrationStopwatch.Stop();
            _calibrateButton.Content = "Calibrate";
            _calibrateProgress.Visibility = Visibility.Collapsed;
            UpdateModelStatus();
            _calibrateStatus.Text = $"Calibration stopped: {error}";
        });

    private string ScoreSuffix()
    {
        var cpu = _charSettings.Store.LastCpuScore;
        var gpu = _charSettings.Store.LastGpuScore;
        if (cpu is null && gpu is null)
            return string.Empty;
        var cpuPart = cpu is { } c ? $"CPU {c}" : null;
        var gpuPart = gpu is { } g ? $"GPU {g}" : null;
        return $" Cinebench: {string.Join(" / ", new[] { cpuPart, gpuPart }.Where(p => p is not null))} pts.";
    }

    private void TargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void PowerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void UpdateLabels()
    {
        // Slider ValueChanged events fire while InitializeComponent is still constructing later tabs.
        if (_targetLabel is null ||
            _moderatePowerLabel is null || _moderatePowerSlider is null ||
            _fullPowerLabel is null || _fullPowerSlider is null ||
            _lookaheadLabel is null || _lookaheadSlider is null ||
            _fanHoldLabel is null || _fanHoldSlider is null ||
            _minPowerLabel is null || _minPowerSlider is null ||
            _criticalLabel is null || _criticalSlider is null)
            return;

        _targetLabel.Text = $"{(int)_targetSlider.Value} °C";
        _moderatePowerLabel.Text = $"{(int)_moderatePowerSlider.Value}%";
        _fullPowerLabel.Text = $"{(int)_fullPowerSlider.Value}%";
        _lookaheadLabel.Text = (int)_lookaheadSlider.Value == 0 ? "off" : $"{(int)_lookaheadSlider.Value} s";
        _fanHoldLabel.Text = $"{(int)_fanHoldSlider.Value} readings (~{(int)_fanHoldSlider.Value * 4} s)";
        _minPowerLabel.Text = $"{(int)_minPowerSlider.Value}%";
        _criticalLabel.Text = $"{(int)_criticalSlider.Value} Â°C";
    }

    private async void CalibrateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_characterizer.IsRunning)
        {
            await CalibrationLauncher.StopAsync();
            UpdateCalibrateStatus();
            return;
        }

        // Persist the typed path first so the launcher (and dashboard) use the same source.
        _charSettings.Store.CinebenchPath = string.IsNullOrWhiteSpace(_cinebenchPath.Text) ? null : _cinebenchPath.Text.Trim();
        _charSettings.SynchronizeStore();

        _calibrationStopwatch.Restart();
        _calibrateProgress.Value = 0;
        _calibrateProgress.Visibility = Visibility.Visible;

        var (started, message) = await CalibrationLauncher.TryStartAsync(Window.GetWindow(this));
        if (started)
        {
            _cinebenchPath.Text = _charSettings.Store.CinebenchPath ?? string.Empty;
            UpdateCalibrateStatus();
        }
        else
        {
            _calibrationStopwatch.Stop();
            _calibrateProgress.Visibility = Visibility.Collapsed;
            _calibrateButton.Content = "Calibrate";
            _calibrateStatus.Text = message;
        }
    }

    private void BuildFromLogButton_Click(object sender, RoutedEventArgs e)
    {
        var logPath = CoolModeDataLogger.DefaultLogPath;
        if (!File.Exists(logPath))
        {
            _calibrateStatus.Text = "No usage log exists yet. Enable logging, collect varied load for a while, then retry.";
            return;
        }

        var samples = CoolModeCsv.ParseThermalSamples(File.ReadLines(logPath));
        if (samples.Count < 30)
        {
            _calibrateStatus.Text = $"Only {samples.Count} usable rows were found; about 30 or more varied rows are needed.";
            return;
        }

        var model = ThermalModel.Fit(samples);
        if (!model.IsValid)
        {
            _calibrateStatus.Text = $"The {samples.Count} rows did not produce a physically valid model. Collect more varied fan/load states or use active calibration.";
            return;
        }

        try
        {
            File.WriteAllText(ThermalAwareCoolModePolicy.DefaultProfilePath, JsonConvert.SerializeObject(model, Formatting.Indented));
            _thermalPolicy.Reload();
            UpdateModelStatus();
            _calibrateStatus.Text = $"Built a profile from {samples.Count} logged rows. Passive data cannot identify throttle onset as reliably as active calibration.";
        }
        catch (Exception ex)
        {
            _calibrateStatus.Text = $"Failed to write the profile: {ex.Message}";
        }
    }

    private void ReloadModelButton_Click(object sender, RoutedEventArgs e)
    {
        _learnedPolicy.Reload();
        _thermalPolicy.Reload();
        UpdateModelStatus();
    }

    private void RemoveModelButton_Click(object sender, RoutedEventArgs e)
    {
        var path = _thermalPolicy.HasModel
            ? ThermalAwareCoolModePolicy.DefaultProfilePath
            : _learnedPolicy.HasModel ? LearnedCoolModePolicy.DefaultModelPath : null;
        if (path is null)
            return;

        var result = MessageBox.Show(
            "Remove the active model file? Cool Mode will immediately fall back to the next safe policy.",
            "Remove Cool Mode model",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes)
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
            _learnedPolicy.Reload();
            _thermalPolicy.Reload();
            UpdateModelStatus();
        }
        catch (Exception ex)
        {
            _modelDetails.Text = $"Could not remove the model: {ex.Message}";
        }
    }

    private void PreviewOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleStatsOverlay();
        UpdateOverlayButton();
    }

    private void UpdateOverlayButton() =>
        _previewOverlayButton.Content = App.IsStatsOverlayVisible ? "Hide overlay" : "Show overlay";

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var store = _settings.Store;
        var mode = new PerformanceMode(
            _focusComboBox.SelectedItem is ThermalFocus focus ? focus : ThermalFocus.Balanced,
            _profileComboBox.SelectedItem is ThermalProfile profile ? profile : ThermalProfile.Cool);

        store.Mode = mode;
        store.Config = store.Config with
        {
            TargetTemperature = (int)_targetSlider.Value,
            Focus = mode.Focus,
            GpuPriority = mode.Focus == ThermalFocus.Gpu,
            AdaptivePowerLimits = _adaptivePowerCheckBox.IsChecked ?? true,
            ModerateLoadPowerLimitPercent = (int)_moderatePowerSlider.Value,
            FullPowerUtilizationPercent = (int)_fullPowerSlider.Value,
            LookaheadSeconds = (int)_lookaheadSlider.Value,
            FanDownHoldTicks = (int)_fanHoldSlider.Value,
            MinPowerPercent = (int)_minPowerSlider.Value,
            CriticalTemperature = (int)_criticalSlider.Value
        };
        store.LoggingEnabled = _loggingCheckBox.IsChecked ?? false;
        store.Enabled = _enableCheckBox.IsChecked ?? false;
        _settings.SynchronizeStore();

        if (store.Enabled && !_controller.IsRunning)
        {
            await _controller.StartAsync();
        }
        else if (!store.Enabled && _controller.IsRunning)
        {
            await _controller.StopAsync();
        }
        else if (store.Enabled && _controller.IsRunning)
        {
            await _controller.StopAsync();
            await _controller.StartAsync();
        }

        Close();
    }
}
