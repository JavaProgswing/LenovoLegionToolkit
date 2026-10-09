using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Controls;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

/// <summary>One-click profile selector for the top of the dashboard, with the live power source and draw.</summary>
public class PowerProfileBarControl : UserControl
{
    private readonly PowerProfileController _controller = IoCContainer.Resolve<PowerProfileController>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();

    private readonly WrapPanel _pills = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _source = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _draw = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };

    private IDisposable? _subscription;
    private bool _busy;

    public PowerProfileBarControl()
    {
        _draw.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var title = new TextBlock { Text = "MODE", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var manage = new Hyperlink { Content = "Manage modes", Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
        manage.Click += (_, _) => (Window.GetWindow(this) as LenovoLegionToolkit.WPF.Windows.MainWindow)?.NavigateTo("modes");

        var left = new StackPanel();
        left.Children.Add(title);
        left.Children.Add(_pills);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), MinWidth = 140 };
        right.Children.Add(_source);
        right.Children.Add(_draw);
        right.Children.Add(manage);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        var border = new Border
        {
            Padding = new Thickness(16, 12, 16, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        border.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        Content = border;

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _controller.Changed += Controller_Changed;
                _telemetry.Updated += Telemetry_Updated;
                _subscription = _telemetry.Subscribe(TimeSpan.FromSeconds(2), TelemetrySources.Battery);
                BuildPills();
                if (_telemetry.Latest.Adapter is not null)
                    SetLive(_telemetry.Latest);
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

    private void Controller_Changed(object? sender, EventArgs e) => Dispatcher.BeginInvoke(BuildPills);

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() => SetLive(s));

    private void SetLive(TelemetrySnapshot s)
    {
        _source.Text = s.OnBattery ? "On battery" : "On charger";
        _draw.Text = s.BatteryWatts is { } w
            ? s.OnBattery ? $"{Math.Abs(w):0.0} W · {s.Battery?.BatteryPercentage}%" : w > 0.05 ? $"charging {w:0.0} W" : $"{s.Battery?.BatteryPercentage}%"
            : string.Empty;
    }

    private void BuildPills()
    {
        _pills.Children.Clear();
        var activeId = _controller.ActiveProfile?.Id;

        foreach (var profile in _controller.Profiles)
        {
            var active = profile.Id == activeId;
            var accent = ProfileVisuals.Accent(profile.Kind);

            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new SymbolIcon
            {
                Symbol = ProfileVisuals.Icon(profile.Kind),
                FontSize = 16,
                Foreground = new SolidColorBrush(accent),
                Margin = new Thickness(0, 0, 6, 0)
            });
            content.Children.Add(new TextBlock { Text = profile.Name, FontSize = 13, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center });

            var pill = new Border
            {
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(10, 6, 12, 6),
                CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(active ? 2 : 1),
                Cursor = Cursors.Hand,
                Child = content,
                ToolTip = $"{profile.Name}: {ProfileVisuals.Summary(profile)}"
            };

            if (active)
            {
                pill.Background = new SolidColorBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
                pill.BorderBrush = new SolidColorBrush(accent);
            }
            else
            {
                pill.SetResourceReference(Border.BackgroundProperty, "ControlFillColorSecondaryBrush");
                pill.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            }

            System.Windows.Automation.AutomationProperties.SetName(pill, $"Apply {profile.Name} profile");
            pill.MouseLeftButtonUp += async (_, _) => await ApplyAsync(profile);
            _pills.Children.Add(pill);
        }
    }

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
                await SnackbarHelper.ShowAsync($"{profile.Name} applied", ProfileVisuals.Summary(profile));
        }
        catch (Exception ex)
        {
            await SnackbarHelper.ShowAsync("Couldn't apply profile", ex.Message, SnackbarType.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
