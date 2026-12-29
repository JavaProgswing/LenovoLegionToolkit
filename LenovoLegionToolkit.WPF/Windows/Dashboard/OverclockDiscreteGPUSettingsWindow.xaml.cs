using System.Threading.Tasks;
using System.Windows;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class OverclockDiscreteGPUSettingsWindow
{
    private const string MHZ = "MHz";

    private readonly GPUOverclockController _gpuOverclockController = IoCContainer.Resolve<GPUOverclockController>();
    private readonly AutoOverclockController _autoOverclockController = IoCContainer.Resolve<AutoOverclockController>();

    public OverclockDiscreteGPUSettingsWindow()
    {
        InitializeComponent();

        _autoOverclockController.Progress += AutoOverclock_Progress;
        _autoOverclockController.Completed += AutoOverclock_Completed;
        Closed += (_, _) =>
        {
            _autoOverclockController.Progress -= AutoOverclock_Progress;
            _autoOverclockController.Completed -= AutoOverclock_Completed;
        };

        var (enabled, info) = _gpuOverclockController.GetState();

        _applyCloseGrid.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _saveGrid.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;

        _coreSlider.Maximum = GPUOverclockController.GetMaxCoreDeltaMhz();
        _coreSlider.Value = info.CoreDeltaMhz;
        _memorySlider.Maximum = GPUOverclockController.GetMaxMemoryDeltaMhz();
        _memorySlider.Value = info.MemoryDeltaMhz;

        _coreLabel.Content = $"{(int)_coreSlider.Value:+0;-0;0} {MHZ}";
        _memoryLabel.Content = $"{(int)_memorySlider.Value:+0;-0;0} {MHZ}";
    }

    private void CoreSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _coreLabel.Content = $"{(int)_coreSlider.Value:+0;-0;0} {MHZ}";

    private void MemorySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => _memoryLabel.Content = $"{(int)_memorySlider.Value:+0;-0;0} {MHZ}";

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        Save();
        await ApplyAsync();
    }

    private async void ApplyAndCloseButton_Click(object sender, RoutedEventArgs e)
    {
        Save();
        await ApplyAsync();
        Close();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        Save();
        Close();
    }

    private void Save()
    {
        var (enabled, _) = _gpuOverclockController.GetState();
        var info = new GPUOverclockInfo((int)_coreSlider.Value, (int)_memorySlider.Value);

        _gpuOverclockController.SaveState(enabled, info);
    }

    private async Task ApplyAsync() => await _gpuOverclockController.ApplyStateAsync();

    private async void AutoTuneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_autoOverclockController.IsRunning)
        {
            await _autoOverclockController.StopAsync();
            _autoTuneButton.Content = "Auto-tune";
            _autoTuneStatus.Text = "Auto-tune stopped.";
            return;
        }

        if (!await _autoOverclockController.IsSupportedAsync())
        {
            _autoTuneStatus.Text = "GPU overclocking not supported on this machine.";
            return;
        }

        _autoTuneButton.Content = "Stop";
        _autoTuneStatus.Text = "Tuning... keep a GPU load running.";
        await _autoOverclockController.StartAsync();
    }

    private void AutoOverclock_Progress(object? sender, OcTunerState state) => Dispatcher.Invoke(() =>
    {
        _autoTuneStatus.Text = $"Probing {state.Phase}: core +{state.CoreDeltaMhz} {MHZ}, mem +{state.MemoryDeltaMhz} {MHZ}";
    });

    private void AutoOverclock_Completed(object? sender, OcTunerState state) => Dispatcher.Invoke(() =>
    {
        _coreSlider.Value = state.CoreDeltaMhz;
        _memorySlider.Value = state.MemoryDeltaMhz;
        _autoTuneButton.Content = "Auto-tune";
        _autoTuneStatus.Text = $"Done: core +{state.CoreDeltaMhz} {MHZ}, mem +{state.MemoryDeltaMhz} {MHZ}. Review and Apply.";
    });
}
