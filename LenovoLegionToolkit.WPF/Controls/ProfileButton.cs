using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Controls;

namespace LenovoLegionToolkit.WPF.Controls;

/// <summary>
/// One mode as a button: small (icon + name) for the dashboard, or large with a summary for the Modes page.
/// Updated in place, so switching modes fades instead of rebuilding the row. Look: Styles/Page.xaml.
/// </summary>
public class ProfileButton : System.Windows.Controls.Button
{
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(ProfileButton), new PropertyMetadata(false));

    public static readonly DependencyProperty AccentProperty =
        DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(ProfileButton), new PropertyMetadata(Brushes.Transparent));

    private readonly bool _large;
    private readonly SymbolIcon _icon = new();
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _detail = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };

    private readonly TextBlock _runtime = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };

    public PowerProfile Profile { get; private set; }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public ProfileButton(PowerProfile profile, bool large)
    {
        _large = large;
        Profile = profile;

        _name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _runtime.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
        _runtime.ToolTip = "Measured on this laptop while you used this mode on battery.";

        if (large)
        {
            Padding = new Thickness(16, 14, 16, 14);
            MinHeight = 116;
            _icon.FontSize = 24;
            _icon.HorizontalAlignment = HorizontalAlignment.Left;
            _name.FontSize = 15;
            _name.FontWeight = FontWeights.SemiBold;
            _name.Margin = new Thickness(0, 8, 0, 0);

            var stack = new StackPanel();
            stack.Children.Add(_icon);
            stack.Children.Add(_name);
            stack.Children.Add(_detail);
            stack.Children.Add(_runtime);
            Content = stack;
        }
        else
        {
            Padding = new Thickness(8, 9, 8, 9);
            HorizontalContentAlignment = HorizontalAlignment.Center;
            _icon.FontSize = 18;
            _icon.Margin = new Thickness(0, 0, 8, 0);
            _name.FontSize = 13;

            var row = new DockPanel();
            row.Children.Add(_icon);
            row.Children.Add(_name);
            Content = row;
        }

        Update(profile, false, false);
    }

    /// <param name="runtime">Measured runtime on a full charge, shown on the large button only.</param>
    public void Update(PowerProfile profile, bool active, bool applying, TimeSpan? runtime = null)
    {
        Profile = profile;
        IsActive = active;
        Accent = new SolidColorBrush(ProfileVisuals.Accent(profile.Kind));

        _icon.Symbol = ProfileVisuals.Icon(profile.Kind);
        _icon.Foreground = Accent;
        _name.Text = profile.Name;

        var summary = ProfileVisuals.Summary(profile);
        if (_large)
            _detail.Text = applying ? "Switching…" : summary;
        else
            ToolTip = summary;

        _runtime.Text = runtime is { } r ? $"About {ProfileVisuals.Duration(r)} on a full charge" : string.Empty;
        _runtime.Visibility = runtime is null ? Visibility.Collapsed : Visibility.Visible;

        Opacity = applying ? 0.7 : 1;
        AutomationProperties.SetName(this, profile.Name);
        AutomationProperties.SetHelpText(this, active ? $"Active. {summary}" : summary);
    }
}
