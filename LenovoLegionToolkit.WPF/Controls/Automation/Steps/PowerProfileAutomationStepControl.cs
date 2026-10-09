using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LenovoLegionToolkit.Lib.Automation.Steps;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Common;

namespace LenovoLegionToolkit.WPF.Controls.Automation.Steps;

public class PowerProfileAutomationStepControl : AbstractAutomationStepControl<PowerProfileAutomationStep>
{
    private readonly ComboBox _comboBox = new()
    {
        MinWidth = 170,
        Visibility = Visibility.Hidden,
        Margin = new(8, 0, 0, 0),
        DisplayMemberPath = "Name"
    };

    public PowerProfileAutomationStepControl(PowerProfileAutomationStep step) : base(step)
    {
        Icon = SymbolRegular.TopSpeed24;
        Title = "Apply mode profile";
        Subtitle = "Switch to one of the Modes profiles (power mode plus its Windows, GPU, display and Cool Mode settings).";
    }

    public override IAutomationStep CreateAutomationStep()
    {
        var id = _comboBox.SelectedItem is Choice<Guid> choice ? choice.Value : Guid.Empty;
        return new PowerProfileAutomationStep(id);
    }

    protected override UIElement GetCustomControl()
    {
        _comboBox.SelectionChanged += (_, _) => RaiseChanged();
        return _comboBox;
    }

    protected override Task RefreshAsync()
    {
        var items = AutomationStep.GetProfiles().Select(p => new Choice<Guid>(p.Id, p.Name)).ToArray();
        _comboBox.ItemsSource = items;
        _comboBox.SelectedItem = items.FirstOrDefault(c => c.Value == AutomationStep.ProfileId) ?? items.FirstOrDefault();
        _comboBox.IsEnabled = items.Length > 0;
        return Task.CompletedTask;
    }

    protected override void OnFinishedLoading() => _comboBox.Visibility = Visibility.Visible;
}
