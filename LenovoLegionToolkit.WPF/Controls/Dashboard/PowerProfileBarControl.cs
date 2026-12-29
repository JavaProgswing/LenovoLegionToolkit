using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows;
using Hyperlink = Wpf.Ui.Controls.Hyperlink;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

/// <summary>One-click mode selector for the top of the dashboard, with the power source and draw.</summary>
public class PowerProfileBarControl : UserControl
{
    private readonly PowerProfileController _controller = IoCContainer.Resolve<PowerProfileController>();
    private readonly TelemetryService _telemetry = IoCContainer.Resolve<TelemetryService>();

    private readonly UniformGrid _buttons = new() { Rows = 1, Margin = new Thickness(-4, 0, -4, 0) };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center };

    private IDisposable? _subscription;
    private Guid? _applyingId;

    public PowerProfileBarControl()
    {
        var title = new TextBlock { Text = "Mode", Margin = new Thickness(0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(StyleProperty, "SectionTitle");
        title.Margin = new Thickness(0);
        _status.SetResourceReference(StyleProperty, "Caption");
        _status.Margin = new Thickness(12, 2, 0, 0);

        var customize = new Hyperlink { Content = "Edit modes", Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        customize.Click += (_, _) => (Window.GetWindow(this) as MainWindow)?.NavigateTo("modes");
        DockPanel.SetDock(customize, Dock.Right);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(customize);
        header.Children.Add(title);
        header.Children.Add(_status);

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(_buttons);
        Content = stack;

        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged)
                _buttons.Rows = e.NewSize.Width < 760 ? 2 : 1;
        };

        IsVisibleChanged += (_, _) =>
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
            }
            else
            {
                _controller.Changed -= Controller_Changed;
                _controller.Applying -= Controller_Applying;
                _telemetry.Updated -= Telemetry_Updated;
                _subscription?.Dispose();
                _subscription = null;
            }
        };
    }

    private void Controller_Changed(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => Safe(Refresh));

    private void Controller_Applying(object? sender, PowerProfile? profile) => Dispatcher.BeginInvoke(() => Safe(() =>
    {
        _applyingId = profile?.Id;
        Refresh();
    }));

    private void Telemetry_Updated(object? sender, TelemetrySnapshot s) => Dispatcher.BeginInvoke(() => Safe(() => SetStatus(s)));

    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Mode bar update failed.", ex);
        }
    }

    private void SetStatus(TelemetrySnapshot s) => _status.Text = ProfileVisuals.PowerStatus(s);

    private void Refresh()
    {
        var profiles = _controller.Profiles;
        var activeId = _applyingId ?? _controller.ActiveProfile?.Id;

        if (!_buttons.Children.OfType<ProfileButton>().Select(b => b.Profile.Id).SequenceEqual(profiles.Select(p => p.Id)))
        {
            _buttons.Children.Clear();
            foreach (var profile in profiles)
            {
                var button = new ProfileButton(profile, false) { Margin = new Thickness(4) };
                button.Click += async (_, _) => await ProfileSwitcher.ApplyAsync(button.Profile);
                _buttons.Children.Add(button);
            }
        }

        foreach (var (button, profile) in _buttons.Children.OfType<ProfileButton>().Zip(profiles))
            button.Update(profile, profile.Id == activeId, profile.Id == _applyingId);
    }
}
