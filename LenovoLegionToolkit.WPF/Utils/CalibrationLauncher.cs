using System.Threading.Tasks;
using System.Windows;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Settings;

namespace LenovoLegionToolkit.WPF.Utils;

/// <summary>
/// Shared "start calibration" flow so it can be launched from the Cool Mode window or straight from the
/// dashboard card (no overlay or modal required). Handles the GodMode requirement, a background-load
/// pre-flight warning, pausing Cool Mode during the sweep, and resuming it afterwards.
/// </summary>
public static class CalibrationLauncher
{
    /// <summary>If either die is already this busy before our load starts, warn the user to close apps.</summary>
    public const int BackgroundLoadWarnPercent = 25;

    /// <summary>Below this much adjustable CPU+GPU power (watts) the sweep can't create a thermal gradient.</summary>
    public const int MinAdjustablePowerRangeW = 10;

    private static bool _resumeCoolMode;

    public static async Task<(bool started, string message)> TryStartAsync(Window? owner)
    {
        var characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
        if (characterizer.IsRunning)
            return (false, "Calibration is already running.");

        var power = IoCContainer.Resolve<PowerModeFeature>();
        if (await power.GetStateAsync() != PowerModeState.GodMode)
            return (false, "Switch to Custom (GodMode) power mode first so fan and power changes take effect.");

        var rangeProblem = await CheckAdjustablePowerRangeAsync();
        if (rangeProblem is not null)
            return (false, rangeProblem);

        var warning = await PreflightAsync();
        if (warning is not null)
        {
            var result = MessageBox.Show(owner ?? Application.Current.MainWindow!,
                warning + "\n\nClose those apps for accurate results. Start calibration anyway?",
                "Background load detected", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
                return (false, "Calibration cancelled — close background apps and retry.");
        }

        var cool = IoCContainer.Resolve<CoolModeController>();
        _resumeCoolMode = cool.IsRunning;
        if (_resumeCoolMode)
            await cool.StopAsync();

        var charSettings = IoCContainer.Resolve<ThermalCharacterizationSettings>();
        var path = string.IsNullOrWhiteSpace(charSettings.Store.CinebenchPath)
            ? CinebenchLocator.Detect()
            : charSettings.Store.CinebenchPath;

        ICharacterizationLoad load;
        string message;
        if (string.IsNullOrWhiteSpace(path))
        {
            load = new NoCharacterizationLoad();
            message = "Manual-load mode: keep your own CPU/GPU workload running through both passes.";
        }
        else
        {
            var cinebench = new CinebenchLoad(path);
            if (!cinebench.IsAvailable)
            {
                await ResumeCoolModeIfNeededAsync();
                return (false, "Cinebench was not found at the saved path. Fix it in Configure → Model & calibration.");
            }

            load = cinebench;
            charSettings.Store.CinebenchPath = cinebench.ResolvedPath;
            charSettings.SynchronizeStore();
            message = "Calibrating with Cinebench…";
        }

        await characterizer.StartAsync(load);
        return (true, message);
    }

    public static Task StopAsync() => IoCContainer.Resolve<ThermalCharacterizer>().StopAsync();

    /// <summary>Restore Cool Mode if it was running when calibration started. App calls this on end.</summary>
    public static async Task ResumeCoolModeIfNeededAsync()
    {
        if (!_resumeCoolMode)
            return;
        _resumeCoolMode = false;

        var cool = IoCContainer.Resolve<CoolModeController>();
        var settings = IoCContainer.Resolve<CoolModeSettings>();
        if (settings.Store.Enabled && !cool.IsRunning)
            await cool.StartAsync();
    }

    /// <summary>
    /// Read the active GodMode preset's adjustable CPU/GPU power ranges. If both are effectively fixed
    /// (Min ≈ Max), the sweep can never change power, so it would just collect a flat, unusable capture -
    /// the LOQ-15IRX9 case. Catch it up front instead of after a 20-minute run. Best-effort.
    /// </summary>
    private static async Task<string?> CheckAdjustablePowerRangeAsync()
    {
        try
        {
            var godMode = IoCContainer.Resolve<IGodModeController>();
            var state = await godMode.GetStateAsync();
            if (!state.Presets.TryGetValue(state.ActivePresetId, out var preset))
                return null;

            var cpuRange = Range(preset.CPULongTermPowerLimit);
            var gpuRange = Range(preset.GPUConfigurableTGP);

            if (cpuRange < MinAdjustablePowerRangeW && gpuRange < MinAdjustablePowerRangeW)
                return $"This machine's GodMode preset exposes almost no adjustable power (CPU {cpuRange} W, GPU {gpuRange} W range), " +
                       "so calibration can't create a thermal gradient. Proactive Cool Mode isn't effective on this hardware; the reactive heuristic still works.";
        }
        catch
        {
            // best-effort - never block calibration on a read hiccup.
        }
        return null;
    }

    private static int Range(LenovoLegionToolkit.Lib.StepperValue? value) =>
        value is { } v && v.Max > v.Min ? v.Max - v.Min : 0;

    private static async Task<string?> PreflightAsync()
    {
        try
        {
            var sensors = IoCContainer.Resolve<ISensorsController>();
            if (!await sensors.IsSupportedAsync())
                return null;

            var data = await sensors.GetDataAsync();
            var cpu = data.CPU.Utilization;
            var gpu = data.GPU.Utilization;
            if (cpu >= BackgroundLoadWarnPercent || gpu >= BackgroundLoadWarnPercent)
                return $"Other tasks are already using this PC (CPU {cpu}%, GPU {gpu}%).";
        }
        catch
        {
            // Pre-flight is best-effort; never block calibration on a sensor hiccup.
        }
        return null;
    }
}
