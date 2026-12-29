using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Controls;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows.Dashboard;
using Wpf.Ui.Common;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using CardControl = LenovoLegionToolkit.WPF.Controls.Custom.CardControl;

namespace LenovoLegionToolkit.WPF.Pages;

/// <summary>Pick a mode, edit what each one does, and decide when to switch automatically.</summary>
public partial class PowerProfilesPage
{
    private readonly PowerProfileController _controller = IoCContainer.Resolve<PowerProfileController>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly GodModeController _godModeController = IoCContainer.Resolve<GodModeController>();
    private readonly DispatcherTimer _capSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private readonly ComboBox _powerModeCombo = Combo();
    private readonly ComboBox _presetCombo = Combo();
    private readonly ComboBox _coolingCombo = Combo();
    private readonly ComboBox _windowsModeCombo = Combo();
    private readonly ComboBox _energySaverCombo = Combo();
    private readonly ComboBox _cpuBoostCombo = Combo();
    private readonly ComboBox _hybridCombo = Combo();
    private readonly ComboBox _refreshCombo = Combo();
    private readonly ComboBox _overdriveCombo = Combo();

    private CardControl _presetRow = null!;
    private IDisposable? _subscription;
    private PowerProfile? _editing;
    private Guid? _applyingId;
    private bool _refreshing;
    private double _fullChargeWattHours;

    public PowerProfilesPage()
    {
        _refreshing = true;
        InitializeComponent();
        BuildEditor();
        _refreshing = false;

        _capSaveTimer.Tick += async (_, _) => await SaveCapAsync();
        SizeChanged += (_, e) => _tiles.Columns = e.NewSize.Width < 640 ? 2 : 3;

        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                _controller.Changed += Controller_Changed;
                _controller.Applying += Controller_Applying;
                _telemetry.Updated += Telemetry_Updated;
                _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(2), TelemetrySources.Battery);
                _applyingId = null; // its end may have been missed while hidden
                Refresh();
                SetStatus(_telemetry.Latest);
                await RefreshCapWattsAsync();
            }
            else
            {
                _controller.Changed -= Controller_Changed;
                _controller.Applying -= Controller_Applying;
                _telemetry.Updated -= Telemetry_Updated;
                _subscription?.Dispose();
                _subscription = null;

                if (_capSaveTimer.IsEnabled)
                    await SaveCapAsync();
            }
        };
    }

    #region Overview

    private void Controller_Changed(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => Safe(Refresh));

    private void Controller_Applying(object? sender, PowerProfile? profile) => Dispatcher.BeginInvoke(() => Safe(() =>
    {
        _applyingId = profile?.Id;
        RefreshTiles();
    }));

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() => Safe(() =>
    {
        // Needed for the runtime on the tiles, and not known yet when the page opens first.
        if (_fullChargeWattHours <= 0 && s.Battery is { FullChargeCapacity: > 0 } battery)
        {
            _fullChargeWattHours = battery.FullChargeCapacity / 1000.0;
            RefreshTiles();
        }

        SetStatus(s);
    }));

    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Modes page update failed.", ex);
        }
    }

    private void Refresh()
    {
        _refreshing = true;
        try
        {
            RefreshTiles();
            RefreshRules();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void SetStatus(TelemetrySnapshot s)
    {
        var power = ProfileVisuals.PowerStatus(s);
        _statusText.Text = _controller.ActiveProfile is null && _applyingId is null
            ? string.Join(" · ", new[] { "No mode is on, settings were changed by hand", power }.Where(t => t.Length > 0))
            : power.Length > 0 ? power : " ";
    }

    private void RefreshTiles()
    {
        var profiles = _controller.Profiles;
        var active = _controller.ActiveProfile;
        var highlighted = _applyingId ?? active?.Id;

        // Built once, then updated in place: focus stays where it is and changes fade.
        if (_tiles.Children.Count != profiles.Count)
        {
            _tiles.Children.Clear();
            foreach (var profile in profiles)
                _tiles.Children.Add(BuildTile(profile));
        }

        foreach (var (button, profile) in _tiles.Children.OfType<Grid>().Select(g => g.Children.OfType<ProfileButton>().First()).Zip(profiles))
            button.Update(profile, profile.Id == highlighted, profile.Id == _applyingId, _controller.FullChargeRuntime(profile.Id, _fullChargeWattHours));

        var notes = _controller.LastResult is { } r && r.Profile.Id == active?.Id && _applyingId is null ? r.Notes : [];
        _notesText.Text = string.Join(Environment.NewLine, notes);
        _notesText.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(_telemetry.Latest);
    }

    private Grid BuildTile(PowerProfile profile)
    {
        var button = new ProfileButton(profile, true);
        button.Click += async (_, _) => await ProfileSwitcher.ApplyAsync(button.Profile);

        var edit = new Button
        {
            Icon = SymbolRegular.Edit24,
            Appearance = ControlAppearance.Transparent,
            Padding = new Thickness(7),
            Margin = new Thickness(0, 6, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "Edit"
        };
        AutomationProperties.SetName(edit, $"Edit {profile.Name}");
        edit.Click += async (_, _) => await OpenEditorAsync(button.Profile);

        var tile = new Grid { Margin = new Thickness(4) };
        tile.Children.Add(button);
        tile.Children.Add(edit);
        return tile;
    }

    private void RefreshRules()
    {
        var s = _controller.Settings;
        var profiles = _controller.Profiles.Select(p => new Choice<Guid?>(p.Id, p.Name)).ToList();
        var profilesOrNone = profiles.Append(new Choice<Guid?>(null, "Don't switch")).ToList();

        _autoSwitchToggle.IsChecked = s.AutoSwitchEnabled;
        _autoProfiles.Visibility = s.AutoSwitchEnabled ? Visibility.Visible : Visibility.Collapsed;
        SetItems(_acProfileCombo, profilesOrNone, s.AcProfileId);
        SetItems(_batteryProfileCombo, profilesOrNone, s.BatteryProfileId);

        _lowBatteryToggle.IsChecked = s.LowBatterySwitchEnabled;
        _lowBatteryOptions.Visibility = s.LowBatterySwitchEnabled ? Visibility.Visible : Visibility.Collapsed;
        var levels = new[] { 10, 15, 20, 25, 30, 40, 50 };
        SetItems(_lowBatteryThresholdCombo, levels.Select(v => new Choice<int>(v, $"{v}%")).ToList(), levels.MinBy(v => Math.Abs(v - s.LowBatteryThresholdPercent)));
        SetItems(_lowBatteryProfileCombo, profiles, s.LowBatteryProfileId);

        _customOnBatteryToggle.IsChecked = s.AllowCustomOnBattery;
        _capCard.Visibility = s.AllowCustomOnBattery ? Visibility.Visible : Visibility.Collapsed;
        if (!_capSaveTimer.IsEnabled)
        {
            _capSlider.Value = s.BatteryTdpCapPercent;
            _capLabel.Text = $"{s.BatteryTdpCapPercent}%";
        }
    }

    private async void AutoSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        try
        {
            var enabled = _autoSwitchToggle.IsChecked == true;
            var ac = (_acProfileCombo.SelectedItem as Choice<Guid?>)?.Value;
            var battery = (_batteryProfileCombo.SelectedItem as Choice<Guid?>)?.Value;
            if (await Task.Run(() => _controller.SetAutoSwitchAsync(enabled, ac, battery)) is { } result)
                await ProfileSwitcher.ReportAsync(result);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Changing the automatic switch failed.", ex);
        }
    }

    private void LowBattery_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        var s = _controller.Settings;
        s.LowBatterySwitchEnabled = _lowBatteryToggle.IsChecked == true;
        s.LowBatteryThresholdPercent = Selected(_lowBatteryThresholdCombo, s.LowBatteryThresholdPercent);
        s.LowBatteryProfileId = Selected(_lowBatteryProfileCombo, s.LowBatteryProfileId);
        _controller.SaveSettings();
    }

    private void CustomOnBattery_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;

        _controller.Settings.AllowCustomOnBattery = _customOnBatteryToggle.IsChecked == true;
        _controller.SaveSettings();
    }

    private async void CapSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || _capLabel is null)
            return;

        _capLabel.Text = $"{(int)Math.Round(e.NewValue)}%";

        // Saved and sent to the hardware once the slider rests, not for every step on the way.
        _capSaveTimer.Stop();
        _capSaveTimer.Start();
        await RefreshCapWattsAsync();
    }

    private async Task SaveCapAsync()
    {
        _capSaveTimer.Stop();
        try
        {
            _controller.Settings.BatteryTdpCapPercent = (int)Math.Round(_capSlider.Value);
            _controller.SaveSettings();
            await Task.Run(_controller.ReapplyCustomLimitsAsync);
            _telemetry.InvalidateSlowSources();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Saving the battery power limit failed.", ex);
        }
    }

    private async Task RefreshCapWattsAsync()
    {
        try
        {
            var state = await _godModeController.GetStateAsync();
            if (!state.Presets.TryGetValue(state.ActivePresetId, out var preset))
                return;

            var full = BatteryTdpLimiter.Summarize(preset);
            var capped = BatteryTdpLimiter.Summarize(BatteryTdpLimiter.Cap(preset, (int)Math.Round(_capSlider.Value)));
            var parts = new List<string>();
            if (capped.CpuLongTermWatts is { } cpu)
                parts.Add($"CPU {cpu} W instead of {full.CpuLongTermWatts} W");
            if (capped.GpuTgpWatts is { } gpu)
                parts.Add($"GPU {gpu} W instead of {full.GpuTgpWatts} W");
            _capHeader.Subtitle = string.Join(", ", parts);
        }
        catch (Exception ex)
        {
            _capHeader.Subtitle = string.Empty;
            Log.Instance.Trace($"Custom preset not available.", ex);
        }
    }

    private void GodModeSettings_Click(object sender, RoutedEventArgs e) =>
        new GodModeSettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

    #endregion

    #region Editor

    private static ComboBox Combo() => new() { MinWidth = 220, DisplayMemberPath = "Name" };

    private void BuildEditor()
    {
        Section("Performance");
        Row("Lenovo power mode", null, _powerModeCombo);
        _presetRow = Row("Custom preset", null, _presetCombo);
        Row("Keep cool", "Lower temperature and power limits, slightly faster fans. Uses Custom power.", _coolingCombo);
        Row("CPU turbo boost", "Off runs cooler and saves power; short tasks take longer.", _cpuBoostCombo);
        Section("Windows");
        Row("Windows power mode", null, _windowsModeCombo);
        Row("Energy saver", "On keeps it active for as long as you are on battery.", _energySaverCombo);
        Section("Graphics and display");
        Row("Graphics", "iGPU only turns the NVIDIA GPU off to save power.", _hybridCombo);
        Row("Refresh rate", null, _refreshCombo);
        Row("Panel overdrive", null, _overdriveCombo);

        _powerModeCombo.ItemsSource = new[] { PowerModeState.Quiet, PowerModeState.Balance, PowerModeState.Performance, PowerModeState.GodMode }
            .Select(m => new Choice<PowerModeState>(m, ProfileVisuals.PowerModeName(m))).ToArray();
        _coolingCombo.ItemsSource = new[]
        {
            new Choice<CoolingLevel>(CoolingLevel.Off, "Off"),
            new Choice<CoolingLevel>(CoolingLevel.Cool, "Cool"),
            new Choice<CoolingLevel>(CoolingLevel.Coolest, "Coolest (slowest)")
        };
        _windowsModeCombo.ItemsSource = new[]
        {
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.Leave, "Don't change"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.BestPowerEfficiency, "Best power efficiency"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.Balanced, "Balanced"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.BestPerformance, "Best performance")
        };
        _hybridCombo.ItemsSource = new[]
        {
            new Choice<HybridPreference>(HybridPreference.Leave, "Don't change"),
            new Choice<HybridPreference>(HybridPreference.Hybrid, "Hybrid"),
            new Choice<HybridPreference>(HybridPreference.IGpuOnly, "iGPU only"),
            new Choice<HybridPreference>(HybridPreference.Auto, "Automatic")
        };
        _refreshCombo.ItemsSource = new[]
        {
            new Choice<RefreshRatePreference>(RefreshRatePreference.Leave, "Don't change"),
            new Choice<RefreshRatePreference>(RefreshRatePreference.Lowest, "Lowest"),
            new Choice<RefreshRatePreference>(RefreshRatePreference.Highest, "Highest")
        };
        foreach (var combo in new[] { _energySaverCombo, _cpuBoostCombo, _overdriveCombo })
        {
            combo.ItemsSource = new[]
            {
                new Choice<TweakSetting>(TweakSetting.Leave, "Don't change"),
                new Choice<TweakSetting>(TweakSetting.On, "On"),
                new Choice<TweakSetting>(TweakSetting.Off, "Off")
            };
        }

        foreach (var combo in new[] { _powerModeCombo, _presetCombo, _coolingCombo, _windowsModeCombo, _energySaverCombo, _cpuBoostCombo, _hybridCombo, _refreshCombo, _overdriveCombo })
        {
            combo.SelectionChanged += async (_, _) =>
            {
                if (!_refreshing)
                    await EditorChangedAsync();
            };
        }
    }

    private void Section(string title)
    {
        var text = new TextBlock { Text = title };
        text.SetResourceReference(StyleProperty, "SectionTitle");
        _editorRows.Children.Add(text);
    }

    private CardControl Row(string title, string? subtitle, FrameworkElement control)
    {
        AutomationProperties.SetName(control, title);
        var row = new CardControl
        {
            Margin = new Thickness(0, 0, 0, 8),
            Header = new CardHeaderControl { Title = title, Subtitle = subtitle ?? string.Empty },
            Content = control
        };
        _editorRows.Children.Add(row);
        return row;
    }

    private async Task OpenEditorAsync(PowerProfile profile)
    {
        _editing = profile;
        _refreshing = true;
        try
        {
            _editorTitle.Text = profile.Name;
            _nameBox.Text = profile.Name;
            Select(_powerModeCombo, profile.PowerMode);
            Select(_coolingCombo, profile.Cooling);
            Select(_windowsModeCombo, profile.WindowsPowerMode);
            Select(_energySaverCombo, profile.EnergySaver);
            Select(_cpuBoostCombo, profile.CpuBoost);
            Select(_hybridCombo, profile.Hybrid);
            Select(_refreshCombo, profile.RefreshRate);
            Select(_overdriveCombo, profile.OverDrive);
            SetItems(_presetCombo, await GetPresetsAsync(), profile.GodModePresetId);

            _saveAndUseButton.Visibility = profile.Id == _controller.ActiveProfile?.Id ? Visibility.Collapsed : Visibility.Visible;
            _overview.Visibility = Visibility.Collapsed;
            _editor.Visibility = Visibility.Visible;
            ScrollHost?.ScrollToTop();
        }
        finally
        {
            _refreshing = false;
        }

        await EditorChangedAsync();
    }

    private async Task<List<Choice<Guid?>>> GetPresetsAsync()
    {
        var presets = new List<Choice<Guid?>> { new(null, "Last used") };
        try
        {
            var state = await _godModeController.GetStateAsync();
            presets.AddRange(state.Presets.Select(kv => new Choice<Guid?>(kv.Key, kv.Value.Name)));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Custom presets not available.", ex);
        }
        return presets;
    }

    private static void SetItems<T>(ComboBox combo, List<Choice<T>> items, T selected)
    {
        // Leave an unchanged list alone, otherwise an open drop-down closes under the user's mouse.
        if (combo.ItemsSource is not List<Choice<T>> current || !current.SequenceEqual(items))
            combo.ItemsSource = items;
        Select(combo, selected);
        if (combo.SelectedItem is null && items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private static void Select<T>(ComboBox combo, T value) =>
        combo.SelectedItem = combo.ItemsSource?.OfType<Choice<T>>().FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Value, value));

    private static T Selected<T>(ComboBox combo, T fallback) => combo.SelectedItem is Choice<T> c ? c.Value : fallback;

    private PowerProfile? BuildFromEditor() => _editing is not { } p ? null : p with
    {
        Name = string.IsNullOrWhiteSpace(_nameBox.Text) ? p.Name : _nameBox.Text.Trim(),
        PowerMode = Selected(_powerModeCombo, p.PowerMode),
        GodModePresetId = Selected(_presetCombo, p.GodModePresetId),
        Cooling = Selected(_coolingCombo, p.Cooling),
        WindowsPowerMode = Selected(_windowsModeCombo, p.WindowsPowerMode),
        EnergySaver = Selected(_energySaverCombo, p.EnergySaver),
        CpuBoost = Selected(_cpuBoostCombo, p.CpuBoost),
        Hybrid = Selected(_hybridCombo, p.Hybrid),
        RefreshRate = Selected(_refreshCombo, p.RefreshRate),
        OverDrive = Selected(_overdriveCombo, p.OverDrive)
    };

    private async Task EditorChangedAsync()
    {
        if (BuildFromEditor() is not { } profile)
            return;

        var custom = profile.PowerMode == PowerModeState.GodMode || profile.Cooling != CoolingLevel.Off;
        _presetRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;

        try
        {
            var plan = await _controller.PreviewAsync(profile);
            var cap = plan.BatteryTdpCapPercent is { } percent ? $" with power limited to {percent}%" : string.Empty;
            _previewText.Text = string.Join(Environment.NewLine, plan.Notes.Prepend($"Right now this means {ProfileVisuals.PowerModeName(plan.PowerMode)} power{cap}."));
        }
        catch (Exception ex)
        {
            _previewText.Text = string.Empty;
            Log.Instance.Trace($"Mode preview failed.", ex);
        }
    }

    private void CloseEditor_Click(object sender, RoutedEventArgs e) => CloseEditor();

    private void CloseEditor()
    {
        _editing = null;
        _editor.Visibility = Visibility.Collapsed;
        _overview.Visibility = Visibility.Visible;
        ScrollHost?.ScrollToTop();
    }

    private async void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (BuildFromEditor() is not { } profile)
            return;

        _controller.Save(profile);
        CloseEditor();

        // Editing the mode that is on takes effect right away.
        if (profile.Id == _controller.ActiveProfile?.Id)
            await ProfileSwitcher.ApplyAsync(profile);
        else
            await SnackbarHelper.ShowAsync($"{profile.Name} saved");
    }

    private async void SaveAndUseProfile_Click(object sender, RoutedEventArgs e)
    {
        if (BuildFromEditor() is not { } profile)
            return;

        _controller.Save(profile);
        CloseEditor();
        await ProfileSwitcher.ApplyAsync(profile);
    }

    private async void ResetProfile_Click(object sender, RoutedEventArgs e)
    {
        // Only fills in the defaults; nothing is stored until Save.
        if (_editing is { } p)
            await OpenEditorAsync(PowerProfileDefaults.For(p.Kind) with { Id = p.Id });
    }

    #endregion
}
