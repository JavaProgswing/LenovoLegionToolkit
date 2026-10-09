using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows.Dashboard;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;

namespace LenovoLegionToolkit.WPF.Pages;

public partial class PowerProfilesPage
{
    private readonly PowerProfileController _controller = IoCContainer.Resolve<PowerProfileController>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();
    private readonly GodModeController _godModeController = IoCContainer.Resolve<GodModeController>();

    private readonly ComboBox _powerModeCombo = Combo();
    private readonly ComboBox _presetCombo = Combo();
    private readonly ComboBox _windowsModeCombo = Combo();
    private readonly ComboBox _energySaverCombo = Combo();
    private readonly ComboBox _cpuBoostCombo = Combo();
    private readonly ComboBox _hybridCombo = Combo();
    private readonly ComboBox _refreshCombo = Combo();
    private readonly ComboBox _overdriveCombo = Combo();
    private readonly ToggleSwitch _coolModeToggle = new();
    private readonly ComboBox _coolFocusCombo = Combo();
    private readonly ComboBox _coolProfileCombo = Combo();

    private IDisposable? _subscription;
    private PowerProfile? _editing;
    private bool _refreshing;
    private bool _busy;

    public PowerProfilesPage()
    {
        _refreshing = true;
        InitializeComponent();
        BuildEditorRows();
        _refreshing = false;

        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                _controller.Changed += Controller_Changed;
                _telemetry.Updated += Telemetry_Updated;
                _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(2), TelemetrySources.Battery | TelemetrySources.PowerLimits);
                await RefreshAllAsync();
            }
            else
            {
                _controller.Changed -= Controller_Changed;
                _telemetry.Updated -= Telemetry_Updated;
                _subscription?.Dispose();
                _subscription = null;
            }
        };
    }

    private static ComboBox Combo() => new() { MinWidth = 200, DisplayMemberPath = "Name" };

    private void BuildEditorRows()
    {
        Row(_rowPowerMode, "Lenovo power mode", "Fn+Q mode. Custom uses a GodMode preset (and is TDP-capped on battery).", _powerModeCombo);
        Row(_rowPreset, "Custom preset", "Which GodMode preset to activate when this profile uses Custom.", _presetCombo);
        Row(_rowWindowsMode, "Windows power mode", "Settings → System → Power → Power mode.", _windowsModeCombo);
        Row(_rowEnergySaver, "Energy saver", "On engages Windows energy saver whenever on battery, at any charge.", _energySaverCombo);
        Row(_rowCpuBoost, "CPU turbo boost", "Off cuts heat and power a lot; single-core bursts get slower.", _cpuBoostCombo);
        Row(_rowHybrid, "GPU mode", "iGPU only powers the dGPU down. Switching from dGPU-only needs a restart, so it is skipped.", _hybridCombo);
        Row(_rowRefresh, "Refresh rate", "Built-in display refresh rate.", _refreshCombo);
        Row(_rowOverdrive, "Panel overdrive", "Faster pixel response for a little more power.", _overdriveCombo);
        Row(_rowCoolMode, "Adaptive Cool Mode", "Holds a temperature target with fans first, then bounded power. Needs Custom.", _coolModeToggle);
        Row(_rowCoolFocus, "Cool Mode focus", "Which chip keeps its watts when headroom runs out.", _coolFocusCombo);
        Row(_rowCoolProfile, "Cool Mode intent", "Cool holds your target; Performance rides just under throttle.", _coolProfileCombo);

        _powerModeCombo.ItemsSource = new[]
        {
            new Choice<PowerModeState>(PowerModeState.Quiet, "Quiet"),
            new Choice<PowerModeState>(PowerModeState.Balance, "Balance"),
            new Choice<PowerModeState>(PowerModeState.Performance, "Performance"),
            new Choice<PowerModeState>(PowerModeState.GodMode, "Custom")
        };
        _windowsModeCombo.ItemsSource = new[]
        {
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.Leave, "Don't change"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.BestPowerEfficiency, "Best power efficiency"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.Balanced, "Balanced"),
            new Choice<WindowsPowerModePreference>(WindowsPowerModePreference.BestPerformance, "Best performance")
        };
        _energySaverCombo.ItemsSource = Tweaks("On (on battery)", "Off");
        _cpuBoostCombo.ItemsSource = Tweaks("On", "Off");
        _overdriveCombo.ItemsSource = Tweaks("On", "Off");
        _hybridCombo.ItemsSource = new[]
        {
            new Choice<HybridPreference>(HybridPreference.Leave, "Don't change"),
            new Choice<HybridPreference>(HybridPreference.Hybrid, "Hybrid"),
            new Choice<HybridPreference>(HybridPreference.IGpuOnly, "iGPU only"),
            new Choice<HybridPreference>(HybridPreference.Auto, "Hybrid auto")
        };
        _refreshCombo.ItemsSource = new[]
        {
            new Choice<RefreshRatePreference>(RefreshRatePreference.Leave, "Don't change"),
            new Choice<RefreshRatePreference>(RefreshRatePreference.Lowest, "Lowest"),
            new Choice<RefreshRatePreference>(RefreshRatePreference.Highest, "Highest")
        };
        _coolFocusCombo.ItemsSource = Enum.GetValues<ThermalFocus>().Select(f => new Choice<ThermalFocus>(f, f.ToString())).ToArray();
        _coolProfileCombo.ItemsSource = Enum.GetValues<ThermalProfile>().Select(p => new Choice<ThermalProfile>(p, p.ToString())).ToArray();

        foreach (var combo in new[] { _powerModeCombo, _presetCombo, _windowsModeCombo, _energySaverCombo, _cpuBoostCombo, _hybridCombo, _refreshCombo, _overdriveCombo, _coolFocusCombo, _coolProfileCombo })
            combo.SelectionChanged += async (_, _) => await EditorChangedAsync();
        _coolModeToggle.Click += async (_, _) => await EditorChangedAsync();
    }

    private static Choice<TweakSetting>[] Tweaks(string on, string off) =>
    [
        new(TweakSetting.Leave, "Don't change"),
        new(TweakSetting.On, on),
        new(TweakSetting.Off, off)
    ];

    private static void Row(Grid grid, string title, string subtitle, FrameworkElement control)
    {
        grid.Margin = new Thickness(0, 4, 0, 4);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Medium });
        var sub = new TextBlock { Text = subtitle, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        text.Children.Add(sub);
        grid.Children.Add(text);

        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
    }

    private async void Controller_Changed(object? sender, EventArgs e) => await Dispatcher.InvokeAsync(async () => await RefreshAllAsync());

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() => SetLive(s));

    private async Task RefreshAllAsync()
    {
        _refreshing = true;
        try
        {
            BuildTiles();
            RefreshStatus();
            RefreshBatteryRules();
            await RefreshCapPreviewAsync();
        }
        finally
        {
            _refreshing = false;
        }

        if (_telemetry.Latest.Timestamp != default)
            SetLive(_telemetry.Latest);
    }

    private void RefreshStatus()
    {
        var active = _controller.ActiveProfile;
        _activeName.Text = active?.Name ?? "None (manual settings)";
        _activeDetail.Text = active is null
            ? "Pick a profile below, or keep adjusting settings by hand on the Dashboard."
            : ProfileVisuals.Summary(active);

        var notes = _controller.LastResult is { } r && r.Profile.Id == active?.Id ? r.Notes : [];
        _notesText.Text = string.Join(Environment.NewLine, notes.Select(n => "• " + n));
        _notesText.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetLive(TelemetrySnapshot s)
    {
        if (s.Adapter is null)
            return;

        _sourceText.Text = s.OnBattery ? "On battery" : s.Adapter == PowerAdapterStatus.ConnectedLowWattage ? "Low-wattage charger" : "On charger";
        _drawText.Text = s.BatteryWatts is { } w
            ? s.OnBattery
                ? $"Drawing {Math.Abs(w):0.0} W{(s.RuntimeAtAverage is { } rt ? $" · ~{(int)rt.TotalHours}h {rt.Minutes:00}m left" : string.Empty)}"
                : w > 0.05 ? $"Charging at {w:0.0} W" : "Not charging"
            : string.Empty;

        if (s.LimitsBatteryCapped)
            _drawText.Text += " · Custom capped";
    }

    private void BuildTiles()
    {
        _tiles.Children.Clear();
        var activeId = _controller.ActiveProfile?.Id;

        foreach (var profile in _controller.Profiles)
            _tiles.Children.Add(BuildTile(profile, profile.Id == activeId));
    }

    private FrameworkElement BuildTile(PowerProfile profile, bool active)
    {
        var accent = ProfileVisuals.Accent(profile.Kind);
        var accentBrush = new SolidColorBrush(accent);

        var icon = new SymbolIcon
        {
            Symbol = ProfileVisuals.Icon(profile.Kind),
            FontSize = 26,
            Foreground = accentBrush,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var name = new TextBlock { Text = profile.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        var summary = new TextBlock { Text = ProfileVisuals.Summary(profile), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxHeight = 32 };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var edit = new Button { Content = "Edit", Appearance = Wpf.Ui.Common.ControlAppearance.Transparent, Padding = new Thickness(8, 2, 8, 2), HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
        edit.Click += async (_, e) =>
        {
            e.Handled = true;
            await OpenEditorAsync(profile);
        };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(icon);
        if (active)
        {
            var badge = new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = "ACTIVE", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = accentBrush }
            };
            Grid.SetColumn(badge, 1);
            header.Children.Add(badge);
        }

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(name);
        stack.Children.Add(summary);
        stack.Children.Add(edit);

        var tile = new Border
        {
            Width = 200,
            MinHeight = 140,
            Margin = new Thickness(0, 0, 10, 10),
            Padding = new Thickness(14, 12, 10, 8),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(active ? 2 : 1),
            Cursor = Cursors.Hand,
            Child = stack,
            ToolTip = string.IsNullOrWhiteSpace(profile.Description) ? null : profile.Description
        };
        tile.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        if (active)
            tile.BorderBrush = accentBrush;
        else
            tile.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");

        tile.MouseLeftButtonUp += async (_, _) => await ApplyAsync(profile);
        tile.MouseEnter += (_, _) => tile.BorderBrush = accentBrush;
        tile.MouseLeave += (_, _) =>
        {
            if (!active)
                tile.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        };

        AutomationPropertiesHelper(tile, profile.Name);
        return tile;
    }

    private static void AutomationPropertiesHelper(UIElement element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private async Task ApplyAsync(PowerProfile profile)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var result = await Task.Run(() => _controller.ApplyAsync(profile));
            if (result.HasWarnings)
                await SnackbarHelper.ShowAsync($"{profile.Name} applied with notes", string.Join(Environment.NewLine, result.Notes), SnackbarType.Warning);
            else
                await SnackbarHelper.ShowAsync($"{profile.Name} applied", string.Join(" · ", result.Applied));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to apply profile {profile.Name}.", ex);
            await SnackbarHelper.ShowAsync("Couldn't apply profile", ex.Message, SnackbarType.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task OpenEditorAsync(PowerProfile profile)
    {
        _editing = profile;
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            _editor.Visibility = Visibility.Visible;
            _nameBox.Text = profile.Name;

            Select(_powerModeCombo, profile.PowerMode);
            Select(_windowsModeCombo, profile.WindowsPowerMode);
            Select(_energySaverCombo, profile.EnergySaver);
            Select(_cpuBoostCombo, profile.CpuBoost);
            Select(_hybridCombo, profile.Hybrid);
            Select(_refreshCombo, profile.RefreshRate);
            Select(_overdriveCombo, profile.OverDrive);
            Select(_coolFocusCombo, profile.CoolModeFocus);
            Select(_coolProfileCombo, profile.CoolModeProfile);
            _coolModeToggle.IsChecked = profile.CoolMode;

            var presets = new List<Choice<Guid?>> { new(null, "Keep the active preset") };
            try
            {
                var state = await _godModeController.GetStateAsync();
                presets.AddRange(state.Presets.Select(kv => new Choice<Guid?>(kv.Key, kv.Value.Name)));
            }
            catch
            {
                // GodMode unsupported - only "keep" remains.
            }
            _presetCombo.ItemsSource = presets;
            _presetCombo.SelectedItem = presets.FirstOrDefault(c => c.Value == profile.GodModePresetId) ?? presets[0];

            UpdateEditorVisibility();
            await UpdatePreviewAsync(BuildFromEditor());
        }
        finally
        {
            _refreshing = wasRefreshing;
        }

        _editor.BringIntoView();
    }

    private static void Select<T>(ComboBox combo, T value)
    {
        combo.SelectedItem = combo.ItemsSource?.OfType<Choice<T>>().FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Value, value));
    }

    private static T Selected<T>(ComboBox combo, T fallback) => combo.SelectedItem is Choice<T> c ? c.Value : fallback;

    private PowerProfile? BuildFromEditor()
    {
        if (_editing is not { } p)
            return null;

        return p with
        {
            Name = string.IsNullOrWhiteSpace(_nameBox.Text) ? p.Name : _nameBox.Text.Trim(),
            PowerMode = Selected(_powerModeCombo, p.PowerMode),
            GodModePresetId = _presetCombo.SelectedItem is Choice<Guid?> preset ? preset.Value : p.GodModePresetId,
            WindowsPowerMode = Selected(_windowsModeCombo, p.WindowsPowerMode),
            EnergySaver = Selected(_energySaverCombo, p.EnergySaver),
            CpuBoost = Selected(_cpuBoostCombo, p.CpuBoost),
            Hybrid = Selected(_hybridCombo, p.Hybrid),
            RefreshRate = Selected(_refreshCombo, p.RefreshRate),
            OverDrive = Selected(_overdriveCombo, p.OverDrive),
            CoolMode = _coolModeToggle.IsChecked == true,
            CoolModeFocus = Selected(_coolFocusCombo, p.CoolModeFocus),
            CoolModeProfile = Selected(_coolProfileCombo, p.CoolModeProfile)
        };
    }

    private void UpdateEditorVisibility()
    {
        var custom = Selected(_powerModeCombo, PowerModeState.Balance) == PowerModeState.GodMode || _coolModeToggle.IsChecked == true;
        _rowPreset.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        var cool = _coolModeToggle.IsChecked == true;
        _rowCoolFocus.Visibility = cool ? Visibility.Visible : Visibility.Collapsed;
        _rowCoolProfile.Visibility = cool ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task EditorChangedAsync()
    {
        if (_refreshing)
            return;

        UpdateEditorVisibility();
        await UpdatePreviewAsync(BuildFromEditor());
    }

    private async Task UpdatePreviewAsync(PowerProfile? profile)
    {
        if (profile is null)
            return;

        try
        {
            var plan = await _controller.PreviewAsync(profile);
            var lines = new List<string>
            {
                $"Right now this will use {ProfileVisuals.PowerModeName(plan.PowerMode)} mode" +
                (plan.BatteryTdpCapPercent is { } cap ? $" with power limits capped at {cap}%" : string.Empty) +
                (plan.CoolMode ? $" and run Cool Mode ({plan.CoolModeMode})." : ".")
            };
            lines.AddRange(plan.Notes.Select(n => "• " + n));
            _previewText.Text = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            _previewText.Text = $"Preview unavailable: {ex.Message}";
        }
    }

    private void CloseEditor_Click(object sender, RoutedEventArgs e)
    {
        _editing = null;
        _editor.Visibility = Visibility.Collapsed;
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (BuildFromEditor() is not { } profile)
            return;

        _editing = profile;
        _controller.Save(profile);
        SnackbarHelper.Show("Profile saved", profile.Name);
    }

    private async void SaveApplyProfile_Click(object sender, RoutedEventArgs e)
    {
        if (BuildFromEditor() is not { } profile)
            return;

        _editing = profile;
        _controller.Save(profile);
        await ApplyAsync(profile);
    }

    private async void ResetProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is not { } p)
            return;

        var fresh = _controller.Reset(p.Kind);
        await OpenEditorAsync(fresh);
        SnackbarHelper.Show("Profile reset", fresh.Name);
    }

    private void RefreshBatteryRules()
    {
        var s = _controller.Settings;
        var choices = _controller.Profiles.Select(p => new Choice<Guid?>(p.Id, p.Name)).Prepend(new Choice<Guid?>(null, "Don't change")).ToList();

        _autoSwitchToggle.IsChecked = s.AutoSwitchEnabled;
        _acProfileCombo.ItemsSource = choices;
        _acProfileCombo.SelectedItem = choices.FirstOrDefault(c => c.Value == s.AcProfileId) ?? choices[0];
        _batteryProfileCombo.ItemsSource = choices;
        _batteryProfileCombo.SelectedItem = choices.FirstOrDefault(c => c.Value == s.BatteryProfileId) ?? choices[0];
        _acProfileCombo.IsEnabled = s.AutoSwitchEnabled;
        _batteryProfileCombo.IsEnabled = s.AutoSwitchEnabled;

        _customOnBatteryToggle.IsChecked = s.AllowCustomOnBattery;
        _capSlider.Value = s.BatteryTdpCapPercent;
        _capSlider.IsEnabled = s.AllowCustomOnBattery;
        _capLabel.Text = $"{s.BatteryTdpCapPercent}%";
    }

    private void AutoSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
            return;
        _controller.Settings.AutoSwitchEnabled = _autoSwitchToggle.IsChecked == true;
        _controller.SaveSettings();
    }

    private void AutoProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing)
            return;
        _controller.Settings.AcProfileId = (_acProfileCombo.SelectedItem as Choice<Guid?>)?.Value;
        _controller.Settings.BatteryProfileId = (_batteryProfileCombo.SelectedItem as Choice<Guid?>)?.Value;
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
        if (_capLabel is null)
            return;

        var value = (int)Math.Round(e.NewValue);
        _capLabel.Text = $"{value}%";
        if (_refreshing)
            return;

        _controller.Settings.BatteryTdpCapPercent = value;
        _controller.SaveSettings();
        _telemetry.InvalidateSlowSources();
        await RefreshCapPreviewAsync();
    }

    private async Task RefreshCapPreviewAsync()
    {
        try
        {
            var state = await _godModeController.GetStateAsync();
            if (!state.Presets.TryGetValue(state.ActivePresetId, out var preset))
            {
                _capWatts.Text = string.Empty;
                return;
            }

            var cap = _controller.Settings.BatteryTdpCapPercent;
            var full = BatteryTdpLimiter.Summarize(preset);
            var capped = BatteryTdpLimiter.Summarize(BatteryTdpLimiter.Cap(preset, cap));
            _capWatts.Text = $"Active preset \"{preset.Name}\" on battery: CPU PL1 {W(capped.CpuLongTermWatts)} (of {W(full.CpuLongTermWatts)}), " +
                             $"PL2 {W(capped.CpuShortTermWatts)} (of {W(full.CpuShortTermWatts)}), GPU cTGP {W(capped.GpuTgpWatts)} (of {W(full.GpuTgpWatts)}).";
        }
        catch
        {
            _capWatts.Text = "Custom mode is not available on this machine.";
        }

        static string W(int? watts) => watts is { } v ? $"{v} W" : "n/a";
    }

    private void CoolModeSettings_Click(object sender, RoutedEventArgs e)
    {
        var window = new CoolModeWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    private void GodModeSettings_Click(object sender, RoutedEventArgs e)
    {
        var window = new GodModeSettingsWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }
}
