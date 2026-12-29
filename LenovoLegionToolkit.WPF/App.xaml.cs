#if !DEBUG
using LenovoLegionToolkit.Lib.System;
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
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
    private readonly List<DateTime> _uiFaults = [];
    private string[] _startupArgs = [];
    private EventWaitHandle? _singleInstanceWaitHandle;

    public new static App Current => (App)Application.Current;

    /// <summary>How the previous run ended (read from lifecycle.log before this run logs anything).</summary>
    public static PreviousExit PreviousExit { get; private set; } = PreviousExit.Nothing;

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
        _startupArgs = e.Args;

        Log.Instance.IsTraceEnabled = flags.IsTraceEnabled;

        AppDomain.CurrentDomain.UnhandledException += AppDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        // Only once we own the single-instance mutex is the previous instance really gone, so its last
        // lifecycle lines (exit/crash) are on disk before we read them.
        if (!EnsureSingleInstance(flags))
            return;

        PreviousExit = LifecycleReport.AnalyzeFile(Log.Instance.LifecyclePath);
        InitLifecycleLogging(e.Args);

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Flags: {flags}");

        await LocalizationHelper.SetLanguageAsync(true);

        if (!flags.SkipCompatibilityCheck)
        {
            try
            {
                // At logon (autorun starts us with --minimized) Lenovo's WMI provider can appear seconds after
                // we do; a failed check here used to close the app right after boot. Give it time first.
                await WaitForLenovoWmiAsync(flags.Minimized || flags.Restarted ? 12 : 1);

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

        if (flags.UiSnapshotDir is { } snapshotDir)
        {
            await RunUiSnapshotAsync(snapshotDir);
            return;
        }

        await LogSoftwareStatusAsync();
        await CleanUpLegacyCoolModeAsync();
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
        InitPowerProfiles(flags.Minimized && !flags.Restarted);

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

        if (IoCContainer.Resolve<DashboardSettings>().Store.OverlayShowOnStartup)
            SetStatsOverlayVisible(true);

        _ = NotifyPreviousExitAsync(flags.Minimized && !flags.Restarted);

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Start up complete");
    }

    private async Task RunUiSnapshotAsync(string directory)
    {
        var mainWindow = new MainWindow { TrayTooltipEnabled = false, DisableConflictingSoftwareWarning = true };
        MainWindow = mainWindow;
        UiSnapshot.PrepareMainWindow(mainWindow);
        IoCContainer.Resolve<ThemeManager>().Apply();
        IoCContainer.Resolve<TelemetryService>().SampleOverride = UiSnapshot.SampleTelemetry;
        mainWindow.Show();
        SetStatsOverlayVisible(true);
        await UiSnapshot.RunAsync(mainWindow, directory);
        Shutdown();
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        Log.Instance.Lifecycle($"Exit (code {e.ApplicationExitCode}).");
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

    public async Task ShutdownAsync([CallerMemberName] string caller = "", [CallerFilePath] string file = "")
    {
        Log.Instance.Lifecycle($"Shutdown requested by {Path.GetFileNameWithoutExtension(file)}.{caller}.");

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

        // A background-thread exception always terminates the process. Come back instead of vanishing
        // (bounded, so a crash loop still ends with the error dialog below).
        if (e.IsTerminating && TryRelaunchAfterCrash())
            return;

        MessageBox.Show(string.Format(Resource.UnexpectedException, exception?.ToStringDemystified() ?? "Unknown exception."),
            "Application Domain Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(100);
    }

    private void Application_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Transient faults Windows raises into WPF (DWM composition off during a display/GPU change, pen
        // stack hiccups, cancelled async handlers) are harmless - these used to close the whole app.
        if (CrashGuard.IsBenignUiException(e.Exception))
        {
            e.Handled = true;
            Log.Instance.Lifecycle($"Ignored transient UI fault: {e.Exception.GetType().Name} 0x{e.Exception.HResult:X8} {e.Exception.Message}");
            Log.Instance.Trace($"Ignored transient UI fault.", e.Exception);
            return;
        }

        Log.Instance.ErrorReport("Application_DispatcherUnhandledException", e.Exception);
        Log.Instance.Trace($"Unhandled exception occurred.", e.Exception);

        // One failing click or refresh must not take down automatic mode switching and automations.
        // Keep running unless the UI keeps failing (more than 5 faults in 2 minutes).
        if (CrashGuard.WithinFaultBudget(_uiFaults, DateTime.UtcNow))
        {
            e.Handled = true;
            Log.Instance.Lifecycle($"Recovered from UI exception ({_uiFaults.Count} in the last 2 min), kept running.");
            try
            {
                SnackbarHelper.Show("Something went wrong", "Legion Toolkit recovered and kept running. Details are in the log folder.", SnackbarType.Warning);
            }
            catch
            {
                // Ignored.
            }
            return;
        }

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

    private bool EnsureSingleInstance(Flags flags)
    {
        // A UI snapshot runs invisibly next to the installed app and touches no hardware.
        if (flags.UiSnapshotDir is not null)
            return true;

        var waitForPreviousInstance = flags.Restarted;
        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Checking for other instances...");

        _singleInstanceMutex = new Mutex(true, MUTEX_NAME, out var isOwned);

        // After a crash relaunch the dying instance may still hold the mutex for a moment.
        for (var i = 0; !isOwned && waitForPreviousInstance && i < 120; i++)
        {
            _singleInstanceMutex.Dispose();
            Thread.Sleep(500);
            _singleInstanceMutex = new Mutex(true, MUTEX_NAME, out isOwned);
        }

        _singleInstanceWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, EVENT_NAME);

        if (!isOwned)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Another instance running, closing...");

            Log.Instance.Lifecycle("Another instance is running - handing over to it and exiting.");
            _singleInstanceWaitHandle.Set();
            Shutdown();
            return false;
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
                        // This used to shut the app down silently. Rebuild the window instead.
                        if (Log.Instance.IsTraceEnabled)
                            Log.Instance.Trace($"This instance is missing main window. Recreating it.");

                        Log.Instance.Lifecycle("Second launch found no main window - recreated it instead of exiting.");
                        RestartMainWindow();
                        Current.MainWindow?.BringToForeground();
                    }

                    await Task.CompletedTask;
                });
            }
        })
        {
            IsBackground = true
        }.Start();

        return true;
    }

    /// <summary>Tell the user when the last run did not close normally, once the main window can show it.</summary>
    private static async Task NotifyPreviousExitAsync(bool startedHidden)
    {
        if (!PreviousExit.WasUnexpected || startedHidden)
            return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            var title = PreviousExit.Kind == PreviousExitKind.Crashed ? "Legion Toolkit recovered from a crash" : "Legion Toolkit was closed unexpectedly";
            await SnackbarHelper.ShowAsync(title, $"{PreviousExit.Describe()} See Settings > Troubleshooting.", SnackbarType.Warning);
        }
        catch
        {
            // Ignored.
        }
    }

    /// <summary>Start a fresh instance and close this one (tray "Restart").</summary>
    public async Task RestartAppAsync()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return;

        Log.Instance.Lifecycle("Restart requested by user.");
        var args = _startupArgs
            .Where(a => a is not "--restarted" and not "--minimized")
            .Append("--restarted")
            .Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
        Process.Start(new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false });
        await ShutdownAsync();
    }

    private static async Task WaitForLenovoWmiAsync(int attempts)
    {
        for (var attempt = 1; attempt < attempts; attempt++)
        {
            try
            {
                if (await Compatibility.CheckBasicCompatibilityAsync())
                    return;
            }
            catch
            {
                // WMI not ready yet.
            }

            Log.Instance.Lifecycle($"Lenovo WMI not ready (attempt {attempt}/{attempts}), retrying...");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }

    private void InitLifecycleLogging(string[] args)
    {
        Log.Instance.Lifecycle($"Start v{Assembly.GetEntryAssembly()?.GetName().Version} args=[{string.Join(' ', args)}]");

        SessionEnding += (_, a) => Log.Instance.Lifecycle($"Windows session ending ({a.ReasonSessionEnding}).");
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, a) => Log.Instance.Lifecycle($"Power: {a.Mode}.");
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Log.Instance.Lifecycle("Display settings changed.");

        // Let Windows Update / installers that close us through Restart Manager start us again afterwards.
        // Crash/hang/reboot restarts are excluded: we relaunch ourselves on crash, autorun covers reboot.
        try
        {
            const int restartNoCrash = 1, restartNoHang = 2, restartNoReboot = 8;
            RegisterApplicationRestart("--minimized", restartNoCrash | restartNoHang | restartNoReboot);
        }
        catch
        {
            // Ignored.
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string pwzCommandline, int dwFlags);

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Unobserved task exception.", e.Exception);
    }

    private bool TryRelaunchAfterCrash()
    {
        try
        {
            var now = DateTime.UtcNow;
            if (!CrashGuard.ShouldRestart(CrashGuard.ReadRestartHistory(), now))
            {
                Log.Instance.Lifecycle("Crashed 3 times within 10 minutes - not relaunching.");
                return false;
            }

            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
                return false;

            CrashGuard.RecordRestart(now);
            var args = _startupArgs
                .Where(a => a != "--restarted")
                .Append("--restarted")
                .Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
            Process.Start(new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false });

            Log.Instance.Lifecycle("Crashed - relaunched a new instance.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Relaunch after crash failed: {ex.Message}");
            return false;
        }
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

    private static async Task CleanUpLegacyCoolModeAsync()
    {
        try
        {
            await IoCContainer.Resolve<LegacyCoolModeCleanup>().RunAsync();
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Cleaning up old Cool Mode data failed: {ex.Message}");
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

    private static void InitPowerProfiles(bool signIn)
    {
        try
        {
            var controller = IoCContainer.Resolve<PowerProfileController>();
            controller.LowBatterySwitched += (_, r) => Current.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    SnackbarHelper.Show("Battery low", $"Switched to {r.Profile.Name} to make the charge last longer.", SnackbarType.Info);
                }
                catch
                {
                    // Window may be in the tray - the switch itself already happened.
                }
            });

            // Limits and mode are re-read every 10 s; after a switch that would show stale values.
            var telemetry = IoCContainer.Resolve<TelemetryService>();
            controller.Changed += (_, _) => telemetry.InvalidateSlowSources();
            IoCContainer.Resolve<PowerModeListener>().Changed += (_, _) => telemetry.InvalidateSlowSources();

            controller.Start(signIn);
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
            // We are inside the keyboard hook here: every key press in Windows waits until it returns, and Windows
            // silently removes hooks that are slow. Do the work after returning.
            await Dispatcher.Yield(DispatcherPriority.Normal);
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
        switch (KeybindActions.Current(action))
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
                await IoCContainer.Resolve<PowerProfileController>().ToggleCoolAsync();
                break;
            case KeybindAction.NextGodModePreset:
                await NextGodModePresetAsync();
                break;
            case KeybindAction.ToggleOverlay:
                Current.Dispatcher.Invoke(ToggleStatsOverlay);
                break;
            case KeybindAction.PeekOverlay:
                Current.Dispatcher.Invoke(() => PeekStatsOverlay());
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

    private static StatsOverlayWindow? _statsOverlay;

    /// <summary>True while the overlay is switched on (not for a passing peek).</summary>
    public static bool IsStatsOverlayVisible => _statsOverlay is { IsTemporary: false };

    public static StatsOverlayWindow? OverlayWindow => _statsOverlay;

    /// <summary>The overlay was shown, hidden or moved - by the page, the tray menu or a shortcut.</summary>
    public static event EventHandler? StatsOverlayChanged;

    public static void NotifyStatsOverlayChanged() => StatsOverlayChanged?.Invoke(null, EventArgs.Empty);

    public static void ToggleStatsOverlay() => SetStatsOverlayVisible(!IsStatsOverlayVisible);

    /// <summary>Switch the overlay on or off and remember it for the next start.</summary>
    public static void SetStatsOverlayVisible(bool visible)
    {
        if (visible)
            OpenStatsOverlay().IsTemporary = false;
        else
            _statsOverlay?.Close();

        var settings = IoCContainer.Resolve<DashboardSettings>();
        if (settings.Store.OverlayShowOnStartup != visible && !UiSnapshot.IsActive)
        {
            settings.Store.OverlayShowOnStartup = visible;
            settings.SynchronizeStore();
        }

        OnStatsOverlayChanged();
    }

    public static void RefreshStatsOverlay() => _statsOverlay?.ApplySettings();

    /// <summary>Show the overlay at full strength for a few seconds; one that was off disappears again.</summary>
    public static void PeekStatsOverlay()
    {
        if (_statsOverlay is null)
            OpenStatsOverlay().IsTemporary = true;
        _statsOverlay?.Peek();
    }

    private static StatsOverlayWindow OpenStatsOverlay()
    {
        if (_statsOverlay is { } existing)
            return existing;

        var overlay = new StatsOverlayWindow();
        overlay.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_statsOverlay, overlay))
                return;
            _statsOverlay = null;
            OnStatsOverlayChanged();
        };
        _statsOverlay = overlay;
        overlay.Show();
        return overlay;
    }

    private static void OnStatsOverlayChanged()
    {
        (Current.MainWindow as MainWindow)?.UpdateEfficiencyMode();
        NotifyStatsOverlayChanged();
    }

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
