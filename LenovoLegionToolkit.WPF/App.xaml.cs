#if !DEBUG
using LenovoLegionToolkit.Lib.System;
#endif
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Automation;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Features.Hybrid;
using LenovoLegionToolkit.Lib.Features.Hybrid.Notify;
using LenovoLegionToolkit.Lib.Features.PanelLogo;
using LenovoLegionToolkit.Lib.Features.WhiteKeyboardBacklight;
using LenovoLegionToolkit.Lib.Integrations;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Macro;
using LenovoLegionToolkit.Lib.Services;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.CLI;
using LenovoLegionToolkit.WPF.Extensions;
using LenovoLegionToolkit.WPF.Pages;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows;
using LenovoLegionToolkit.WPF.Windows.Utils;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using WinFormsApp = System.Windows.Forms.Application;
using WinFormsHighDpiMode = System.Windows.Forms.HighDpiMode;

namespace LenovoLegionToolkit.WPF;

public partial class App
{
    private const string MUTEX_NAME = "LenovoLegionToolkit_Mutex_6efcc882-924c-4cbc-8fec-f45c25696f98";
    private const string EVENT_NAME = "LenovoLegionToolkit_Event_6efcc882-924c-4cbc-8fec-f45c25696f98";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _singleInstanceWaitHandle;

    public new static App Current => (App)Application.Current;

    private async void Application_Startup(object sender, StartupEventArgs e)
    {
#if DEBUG
        if (Debugger.IsAttached)
        {
            Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName)
                .Where(p => p.Id != Environment.ProcessId)
                .ForEach(p =>
                {
                    p.Kill();
                    p.WaitForExit();
                });
        }
#endif

        var flags = new Flags(e.Args);

        Log.Instance.IsTraceEnabled = flags.IsTraceEnabled;

        AppDomain.CurrentDomain.UnhandledException += AppDomain_UnhandledException;

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Flags: {flags}");

        EnsureSingleInstance();

        await LocalizationHelper.SetLanguageAsync(true);

        if (!flags.SkipCompatibilityCheck)
        {
            try
            {
                if (!await CheckBasicCompatibilityAsync())
                    return;
                if (!await CheckCompatibilityAsync())
                    return;
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Failed to check device compatibility", ex);

                MessageBox.Show(Resource.CompatibilityCheckError_Message, Resource.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(200);
                return;
            }
        }

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Starting... [version={Assembly.GetEntryAssembly()?.GetName().Version}, build={Assembly.GetEntryAssembly()?.GetBuildDateTimeString()}, os={Environment.OSVersion}, dotnet={Environment.Version}]");

        WinFormsApp.SetHighDpiMode(WinFormsHighDpiMode.PerMonitorV2);
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        IoCContainer.Initialize(
            new Lib.IoCModule(),
            new Lib.Automation.IoCModule(),
            new Lib.Macro.IoCModule(),
            new IoCModule()
        );

        IoCContainer.Resolve<HttpClientFactory>().SetProxy(flags.ProxyUrl, flags.ProxyUsername, flags.ProxyPassword, flags.ProxyAllowAllCerts);

        IoCContainer.Resolve<PowerModeFeature>().AllowAllPowerModesOnBattery = flags.AllowAllPowerModesOnBattery;
        IoCContainer.Resolve<BatteryTdpGuard>().Bypass = flags.AllowAllPowerModesOnBattery;
        IoCContainer.Resolve<RGBKeyboardBacklightController>().ForceDisable = flags.ForceDisableRgbKeyboardSupport;
        IoCContainer.Resolve<SpectrumKeyboardBacklightController>().ForceDisable = flags.ForceDisableSpectrumKeyboardSupport;
        IoCContainer.Resolve<WhiteKeyboardLenovoLightingBacklightFeature>().ForceDisable = flags.ForceDisableLenovoLighting;
        IoCContainer.Resolve<PanelLogoLenovoLightingBacklightFeature>().ForceDisable = flags.ForceDisableLenovoLighting;
        IoCContainer.Resolve<PortsBacklightFeature>().ForceDisable = flags.ForceDisableLenovoLighting;
        IoCContainer.Resolve<IGPUModeFeature>().ExperimentalGPUWorkingMode = flags.ExperimentalGPUWorkingMode;
        IoCContainer.Resolve<DGPUNotify>().ExperimentalGPUWorkingMode = flags.ExperimentalGPUWorkingMode;
        IoCContainer.Resolve<UpdateChecker>().Disable = flags.DisableUpdateChecker;

        AutomationPage.EnableHybridModeAutomation = flags.EnableHybridModeAutomation;

        await LogSoftwareStatusAsync();
        await InitThermalCalibrationRecoveryAsync();
        await InitPowerModeFeatureAsync();
        await InitBatteryFeatureAsync();
        await InitRgbKeyboardControllerAsync();
        await InitSpectrumKeyboardControllerAsync();
        await InitGpuOverclockControllerAsync();
        await InitHybridModeAsync();
        await InitAutomationProcessorAsync();
        InitMacroController();
        InitKeybindController();
        await InitAutoOverclockRecoveryAsync();
        InitCalibrationResume();
        await InitCoolModeAsync();
        InitPowerProfiles();

        await IoCContainer.Resolve<AIController>().StartIfNeededAsync();
        await IoCContainer.Resolve<HWiNFOIntegration>().StartStopIfNeededAsync();
        await IoCContainer.Resolve<IpcServer>().StartStopIfNeededAsync();
        await IoCContainer.Resolve<BatteryDischargeRateMonitorService>().StartStopIfNeededAsync();

#if !DEBUG
        Autorun.Validate();
#endif

        var mainWindow = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            TrayTooltipEnabled = !flags.DisableTrayTooltip,
            DisableConflictingSoftwareWarning = flags.DisableConflictingSoftwareWarning
        };
        MainWindow = mainWindow;

        IoCContainer.Resolve<ThemeManager>().Apply();

        if (flags.Minimized)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Sending MainWindow to tray...");

            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Show();
            mainWindow.SendToTray();
        }
        else
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Showing MainWindow...");

            mainWindow.Show();
        }

        if (IoCContainer.Resolve<DashboardSettings>().Store.OverlayShowOnStartup && !IsStatsOverlayVisible)
            ToggleStatsOverlay();

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Start up complete");
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        _singleInstanceMutex?.Close();
    }

    public void RestartMainWindow()
    {
        if (MainWindow is MainWindow mw)
        {
            mw.SuppressClosingEventHandler = true;
            mw.Close();
        }

        var mainWindow = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    public async Task ShutdownAsync()
    {
        try
        {
            if (IoCContainer.TryResolve<CoolModeController>() is { IsRunning: true } coolModeController)
                await coolModeController.StopAsync();
        }
        catch { /* Best effort: the loop also restores its snapshot when it faults. */ }

        try
        {
            if (IoCContainer.TryResolve<AIController>() is { } aiController)
                await aiController.StopAsync();
        }
        catch {  /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<RGBKeyboardBacklightController>() is { } rgbKeyboardBacklightController)
            {
                if (await rgbKeyboardBacklightController.IsSupportedAsync())
                    await rgbKeyboardBacklightController.SetLightControlOwnerAsync(false);
            }
        }
        catch {  /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<SpectrumKeyboardBacklightController>() is { } spectrumKeyboardBacklightController)
            {
                if (await spectrumKeyboardBacklightController.IsSupportedAsync())
                    await spectrumKeyboardBacklightController.StopAuroraIfNeededAsync();
            }
        }
        catch {  /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<NativeWindowsMessageListener>() is { } nativeMessageWindowListener)
            {
                await nativeMessageWindowListener.StopAsync();
            }
        }
        catch {  /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<SessionLockUnlockListener>() is { } sessionLockUnlockListener)
            {
                await sessionLockUnlockListener.StopAsync();
            }
        }
        catch { /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<HWiNFOIntegration>() is { } hwinfoIntegration)
            {
                await hwinfoIntegration.StopAsync();
            }
        }
        catch { /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<IpcServer>() is { } ipcServer)
            {
                await ipcServer.StopAsync();
            }
        }
        catch { /* Ignored. */ }

        try
        {
            if (IoCContainer.TryResolve<BatteryDischargeRateMonitorService>() is { } batteryDischargeMon)
            {
                await batteryDischargeMon.StopAsync();
            }
        }
        catch { /* Ignored. */ }

        Shutdown();
    }

    private void AppDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;

        Log.Instance.ErrorReport("AppDomain_UnhandledException", exception ?? new Exception($"Unknown exception caught: {e.ExceptionObject}"));
        Log.Instance.Trace($"Unhandled exception occurred.", exception);

        MessageBox.Show(string.Format(Resource.UnexpectedException, exception?.ToStringDemystified() ?? "Unknown exception."),
            "Application Domain Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(100);
    }

    private void Application_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Instance.ErrorReport("Application_DispatcherUnhandledException", e.Exception);
        Log.Instance.Trace($"Unhandled exception occurred.", e.Exception);

        MessageBox.Show(string.Format(Resource.UnexpectedException, e.Exception.ToStringDemystified()),
            "Application Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(101);
    }

    private async Task<bool> CheckBasicCompatibilityAsync()
    {
        var isCompatible = await Compatibility.CheckBasicCompatibilityAsync();
        if (isCompatible)
            return true;

        MessageBox.Show(Resource.IncompatibleDevice_Message, Resource.AppName, MessageBoxButton.OK, MessageBoxImage.Error);

        Shutdown(201);
        return false;
    }

    private async Task<bool> CheckCompatibilityAsync()
    {
        var (isCompatible, mi) = await Compatibility.IsCompatibleAsync();
        if (isCompatible)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Compatibility check passed. [Vendor={mi.Vendor}, Model={mi.Model}, MachineType={mi.MachineType}, BIOS={mi.BiosVersion}]");
            return true;
        }

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Incompatible system detected. [Vendor={mi.Vendor}, Model={mi.Model}, MachineType={mi.MachineType}, BIOS={mi.BiosVersion}]");

        var unsupportedWindow = new UnsupportedWindow(mi);
        unsupportedWindow.Show();

        var result = await unsupportedWindow.ShouldContinue;
        if (result)
        {
            Log.Instance.IsTraceEnabled = true;

            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Compatibility check OVERRIDE. [Vendor={mi.Vendor}, Model={mi.Model}, MachineType={mi.MachineType}, version={Assembly.GetEntryAssembly()?.GetName().Version}, build={Assembly.GetEntryAssembly()?.GetBuildDateTimeString() ?? string.Empty}]");
            return true;
        }

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Shutting down... [Vendor={mi.Vendor}, Model={mi.Model}, MachineType={mi.MachineType}]");

        Shutdown(202);
        return false;
    }

    private void EnsureSingleInstance()
    {
        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Checking for other instances...");

        _singleInstanceMutex = new Mutex(true, MUTEX_NAME, out var isOwned);
        _singleInstanceWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, EVENT_NAME);

        if (!isOwned)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Another instance running, closing...");

            _singleInstanceWaitHandle.Set();
            Shutdown();
            return;
        }

        new Thread(() =>
        {
            while (_singleInstanceWaitHandle.WaitOne())
            {
                Current.Dispatcher.BeginInvoke(async () =>
                {
                    if (Current.MainWindow is { } window)
                    {
                        if (Log.Instance.IsTraceEnabled)
                            Log.Instance.Trace($"Another instance started, bringing this one to front instead...");

                        window.BringToForeground();
                    }
                    else
                    {
                        if (Log.Instance.IsTraceEnabled)
                            Log.Instance.Trace($"!!! PANIC !!! This instance is missing main window. Shutting down.");

                        await ShutdownAsync();
                    }
                });
            }
        })
        {
            IsBackground = true
        }.Start();
    }

    private static async Task LogSoftwareStatusAsync()
    {
        if (!Log.Instance.IsTraceEnabled)
            return;

        var vantageStatus = await IoCContainer.Resolve<VantageDisabler>().GetStatusAsync();
        Log.Instance.Trace($"Vantage status: {vantageStatus}");

        var legionZoneStatus = await IoCContainer.Resolve<LegionZoneDisabler>().GetStatusAsync();
        Log.Instance.Trace($"LegionZone status: {legionZoneStatus}");

        var fnKeysStatus = await IoCContainer.Resolve<FnKeysDisabler>().GetStatusAsync();
        Log.Instance.Trace($"FnKeys status: {fnKeysStatus}");
    }

    private static async Task InitHybridModeAsync()
    {
        try
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Initializing hybrid mode...");

            var feature = IoCContainer.Resolve<HybridModeFeature>();
            await feature.EnsureDGPUEjectedIfNeededAsync();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't initialize hybrid mode.", ex);
        }
    }

    private static async Task InitAutomationProcessorAsync()
    {
        try
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Initializing automation processor...");

            var automationProcessor = IoCContainer.Resolve<AutomationProcessor>();
            await automationProcessor.InitializeAsync();
            automationProcessor.RunOnStartup();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't initialize automation processor.", ex);
        }
    }

    private static async Task InitPowerModeFeatureAsync()
    {
        try
        {
            var feature = IoCContainer.Resolve<PowerModeFeature>();
            if (await feature.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Ensuring god mode state is applied...");

                await feature.EnsureGodModeStateIsAppliedAsync();
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't ensure god mode state.", ex);
        }

        try
        {
            var feature = IoCContainer.Resolve<PowerModeFeature>();
            if (await feature.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Ensuring correct power plan is set...");

                await feature.EnsureCorrectWindowsPowerSettingsAreSetAsync();
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't ensure correct power plan.", ex);
        }
    }

    private static async Task InitBatteryFeatureAsync()
    {
        try
        {
            var feature = IoCContainer.Resolve<BatteryFeature>();
            if (await feature.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Ensuring correct battery mode is set...");

                await feature.EnsureCorrectBatteryModeIsSetAsync();
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't ensure correct battery mode.", ex);
        }
    }

    private static async Task InitRgbKeyboardControllerAsync()
    {
        try
        {
            var controller = IoCContainer.Resolve<RGBKeyboardBacklightController>();
            if (await controller.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Setting light control owner and restoring preset...");

                await controller.SetLightControlOwnerAsync(true, true);
            }
            else
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"RGB keyboard is not supported.");
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't set light control owner or current preset.", ex);
        }
    }

    private static async Task InitSpectrumKeyboardControllerAsync()
    {
        try
        {
            var controller = IoCContainer.Resolve<SpectrumKeyboardBacklightController>();
            if (await controller.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Starting Aurora if needed...");

                var result = await controller.StartAuroraIfNeededAsync();
                if (result)
                {
                    if (Log.Instance.IsTraceEnabled)
                        Log.Instance.Trace($"Aurora started.");
                }
                else
                {
                    if (Log.Instance.IsTraceEnabled)
                        Log.Instance.Trace($"Aurora not needed.");
                }
            }
            else
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Spectrum keyboard is not supported.");
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't start Aurora if needed.", ex);
        }
    }

    private static async Task InitGpuOverclockControllerAsync()
    {
        try
        {
            var controller = IoCContainer.Resolve<GPUOverclockController>();
            if (await controller.IsSupportedAsync())
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Ensuring GPU overclock is applied...");

                var result = await controller.EnsureOverclockIsAppliedAsync();
                if (result)
                {
                    if (Log.Instance.IsTraceEnabled)
                        Log.Instance.Trace($"GPU overclock applied.");
                }
                else
                {
                    if (Log.Instance.IsTraceEnabled)
                        Log.Instance.Trace($"GPU overclock not needed.");
                }
            }
            else
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"GPU overclock is not supported.");
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Couldn't overclock GPU.", ex);
        }
    }

    private static void InitMacroController()
    {
        var controller = IoCContainer.Resolve<MacroController>();
        if (controller.IsEnabled)
            controller.Start();
    }

    private static void InitKeybindController()
    {
        var controller = IoCContainer.Resolve<KeybindController>();
        controller.ActionTriggered += KeybindController_ActionTriggered;
        if (controller.IsEnabled && controller.GetBindings().Count > 0)
            controller.Start();
    }

    private static async Task InitThermalCalibrationRecoveryAsync()
    {
        try
        {
            await IoCContainer.Resolve<ThermalCharacterizer>().RecoverIfNeededAsync();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Thermal calibration recovery failed.", ex);
        }
    }

    private static async Task InitAutoOverclockRecoveryAsync()
    {
        try
        {
            await IoCContainer.Resolve<AutoOverclockController>().RecoverIfNeededAsync();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Auto-OC recovery failed.", ex);
        }
    }

    private static void InitCalibrationResume()
    {
        // Calibration can be started from the Cool Mode window or the dashboard card; resume Cool Mode
        // centrally when it ends, regardless of where it was launched.
        var characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
        characterizer.Completed += async (_, _) => await CalibrationLauncher.ResumeCoolModeIfNeededAsync();
        characterizer.Failed += async (_, _) => await CalibrationLauncher.ResumeCoolModeIfNeededAsync();
    }

    private static async Task InitCoolModeAsync()
    {
        try
        {
            var controller = IoCContainer.Resolve<CoolModeController>();
            if (controller.IsEnabled)
                await controller.StartAsync();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool Mode startup failed.", ex);
        }
    }

    private static void InitPowerProfiles()
    {
        try
        {
            IoCContainer.Resolve<PowerProfileController>().Start();
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Power profiles startup failed.", ex);
        }
    }

    private static async void KeybindController_ActionTriggered(object? sender, KeybindController.ActionTriggeredEventArgs e)
    {
        try
        {
            await HandleKeybindActionAsync(e.Action);
        }
        catch (PowerModeUnavailableWithoutACException)
        {
            // Performance / GodMode requested on battery - ignore.
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to handle keybind action {e.Action}.", ex);
        }
    }

    private static async Task HandleKeybindActionAsync(KeybindAction action)
    {
        switch (action)
        {
            case KeybindAction.CyclePowerMode:
                await CyclePowerModeAsync();
                break;
            case KeybindAction.SetQuiet:
                await SetPowerModeAsync(PowerModeState.Quiet);
                break;
            case KeybindAction.SetBalance:
                await SetPowerModeAsync(PowerModeState.Balance);
                break;
            case KeybindAction.SetPerformance:
                await SetPowerModeAsync(PowerModeState.Performance);
                break;
            case KeybindAction.SetGodMode:
                await SetPowerModeAsync(PowerModeState.GodMode);
                break;
            case KeybindAction.ToggleCoolMode:
                await ToggleCoolModeAsync();
                break;
            case KeybindAction.NextGodModePreset:
                await NextGodModePresetAsync();
                break;
            case KeybindAction.ToggleOverlay:
                Current.Dispatcher.Invoke(ToggleStatsOverlay);
                break;
            case KeybindAction.SetCoolBalanced:
                await ApplyPerformanceModeAsync(ThermalFocus.Balanced, ThermalProfile.Cool);
                break;
            case KeybindAction.SetCoolCpu:
                await ApplyPerformanceModeAsync(ThermalFocus.Cpu, ThermalProfile.Cool);
                break;
            case KeybindAction.SetCoolGpu:
                await ApplyPerformanceModeAsync(ThermalFocus.Gpu, ThermalProfile.Cool);
                break;
            case KeybindAction.SetPerformanceBalanced:
                await ApplyPerformanceModeAsync(ThermalFocus.Balanced, ThermalProfile.Performance);
                break;
            case KeybindAction.SetPerformanceCpu:
                await ApplyPerformanceModeAsync(ThermalFocus.Cpu, ThermalProfile.Performance);
                break;
            case KeybindAction.SetPerformanceGpu:
                await ApplyPerformanceModeAsync(ThermalFocus.Gpu, ThermalProfile.Performance);
                break;
            case KeybindAction.CycleProfile:
                await IoCContainer.Resolve<PowerProfileController>().CycleAsync();
                break;
            case KeybindAction.SetProfilePerformance:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.Performance);
                break;
            case KeybindAction.SetProfileBalanced:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.Balanced);
                break;
            case KeybindAction.SetProfileQuiet:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.Quiet);
                break;
            case KeybindAction.SetProfileCool:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.Cool);
                break;
            case KeybindAction.SetProfileBatterySaver:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.BatterySaver);
                break;
            case KeybindAction.SetProfileCustom:
                await IoCContainer.Resolve<PowerProfileController>().ApplyAsync(PowerProfileKind.Custom);
                break;
            case KeybindAction.None:
            default:
                break;
        }
    }

    private static async Task ApplyPerformanceModeAsync(ThermalFocus focus, ThermalProfile profile)
    {
        var settings = IoCContainer.Resolve<CoolModeSettings>();
        settings.Store.Mode = new PerformanceMode(focus, profile);
        settings.Store.Config = settings.Store.Config with
        {
            Focus = focus,
            GpuPriority = focus == ThermalFocus.Gpu
        };
        settings.Store.Enabled = true;
        settings.SynchronizeStore();

        var controller = IoCContainer.Resolve<CoolModeController>();
        if (controller.IsRunning)
            await controller.StopAsync();
        await controller.StartAsync();
    }

    private static async Task SetPowerModeAsync(PowerModeState state)
    {
        var feature = IoCContainer.Resolve<PowerModeFeature>();
        await feature.SetStateAsync(state);
        await feature.EnsureCorrectWindowsPowerSettingsAreSetAsync();
        await feature.EnsureGodModeStateIsAppliedAsync();
    }

    private static async Task CyclePowerModeAsync()
    {
        var feature = IoCContainer.Resolve<PowerModeFeature>();
        var all = await feature.GetAllStatesAsync();
        if (all.Length < 2)
            return;

        var current = await feature.GetStateAsync();
        var index = Array.IndexOf(all, current);
        var next = all[(index + 1) % all.Length];
        await SetPowerModeAsync(next);
    }

    private static async Task ToggleCoolModeAsync()
    {
        var controller = IoCContainer.Resolve<CoolModeController>();
        if (controller.IsRunning)
        {
            controller.IsEnabled = false;
            await controller.StopAsync();
        }
        else
        {
            controller.IsEnabled = true;
            await controller.StartAsync();
        }
    }

    private static StatsOverlayWindow? _statsOverlay;

    public static bool IsStatsOverlayVisible => _statsOverlay is not null;

    public static void ToggleStatsOverlay()
    {
        if (_statsOverlay is null)
        {
            _statsOverlay = new StatsOverlayWindow();
            _statsOverlay.Closed += (_, _) => _statsOverlay = null;
            _statsOverlay.Show();
        }
        else
        {
            _statsOverlay.Close();
            _statsOverlay = null;
        }
    }

    public static void RefreshStatsOverlay() => _statsOverlay?.ApplySettings();

    private static async Task NextGodModePresetAsync()
    {
        var controller = IoCContainer.Resolve<GodModeController>();
        var state = await controller.GetStateAsync();
        if (state.Presets.Count < 2)
            return;

        var ids = state.Presets.Keys.ToArray();
        var index = Array.IndexOf(ids, state.ActivePresetId);
        var next = ids[(index + 1) % ids.Length];

        await controller.SetStateAsync(state with { ActivePresetId = next });
        await controller.ApplyStateAsync();
    }
}
