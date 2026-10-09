using System;
using System.IO;
using System.Threading.Tasks;
using Autofac;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace ThermalCalibrationRunner;

internal static class Program
{
    private static string? _logPath;

    public static async Task<int> Main(string[] args)
    {
        _logPath = args.Length > 1 ? args[1] : null;
        if (_logPath is not null)
            File.WriteAllText(_logPath, $"START {DateTime.Now:O}{Environment.NewLine}");

        try
        {
            return await RunAsync(args);
        }
        catch (Exception ex)
        {
            Report($"UNHANDLED {ex}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        Log.Instance.IsTraceEnabled = true;
        IoCContainer.Initialize(new RunnerIoCModule());

        var characterizer = IoCContainer.Resolve<ThermalCharacterizer>();
        var settings = IoCContainer.Resolve<ThermalCharacterizationSettings>();
        var sensors = IoCContainer.Resolve<ISensorsController>();

        await characterizer.RecoverIfNeededAsync();

        if (!await sensors.IsSupportedAsync())
        {
            Report("No supported LLT sensor controller was found.");
            return 4;
        }
        await sensors.PrepareAsync();

        var cinebenchPath = args.Length > 0 ? args[0] : settings.Store.CinebenchPath;
        var load = new CinebenchLoad(cinebenchPath);
        if (!load.IsAvailable)
        {
            Report($"Cinebench was not found: {cinebenchPath ?? "(no path configured)"}");
            return 5;
        }

        settings.Store.CinebenchPath = load.ResolvedPath;
        settings.SynchronizeStore();

        var originalPowerMode = await WMI.LenovoGameZoneData.GetSmartFanModeAsync();
        var switchedPowerMode = originalPowerMode != 255;
        if (switchedPowerMode)
        {
            Report($"Switching firmware mode {originalPowerMode} -> Custom/GodMode for calibration.");
            await WMI.LenovoGameZoneData.SetSmartFanModeAsync(255);
            await Task.Delay(1000);
            var activeMode = await WMI.LenovoGameZoneData.GetSmartFanModeAsync();
            if (activeMode != 255)
            {
                Report($"Could not enter Custom/GodMode; firmware reported mode {activeMode}.");
                return 3;
            }
        }

        characterizer.Progress += (_, p) => Report(
            $"PROGRESS {p.Completed}/{p.Total} target={p.Target} fan={p.FanLevel} power={p.PowerPercent}% " +
            $"cpu={p.CpuTemperature}C gpu={p.GpuTemperature}C");
        characterizer.Completed += (_, model) => Report(
            $"COMPLETED samples={model.SampleCount} valid={model.IsValid}");
        characterizer.Failed += (_, error) => Report($"FAILED {error}");

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _ = characterizer.StopAsync();
        };

        try
        {
            Report($"Cinebench: {load.ResolvedPath}");
            Report("Starting guarded CPU + GPU thermal characterization...");
            await characterizer.StartAsync(load);

            while (characterizer.IsRunning)
                await Task.Delay(500);

            var result = settings.Store;
            Report($"RESULT success={result.LastRunSucceeded} samples={result.LastSampleCount} error={result.LastError ?? "none"}");
            Report($"PROFILE {ThermalAwareCoolModePolicy.DefaultProfilePath} exists={File.Exists(ThermalAwareCoolModePolicy.DefaultProfilePath)}");
            return result.LastRunSucceeded ? 0 : 2;
        }
        finally
        {
            if (switchedPowerMode)
            {
                await WMI.LenovoGameZoneData.SetSmartFanModeAsync(originalPowerMode);
                Report($"Restored firmware mode to {originalPowerMode}.");
            }
        }
    }

    private static void Report(string message)
    {
        var line = $"{DateTime.Now:O} {message}";
        Console.WriteLine(line);
        if (_logPath is not null)
            File.AppendAllText(_logPath, line + Environment.NewLine);
    }

    private sealed class RunnerIoCModule : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            builder.RegisterType<ThermalCharacterizationSettings>().SingleInstance();
            builder.RegisterType<GodModeSettings>().SingleInstance();

            builder.RegisterType<VantageDisabler>().SingleInstance();
            builder.RegisterType<LegionZoneDisabler>().SingleInstance();

            builder.RegisterType<GPUController>().SingleInstance();
            builder.RegisterType<SensorsControllerV1>().SingleInstance();
            builder.RegisterType<SensorsControllerV2>().SingleInstance();
            builder.RegisterType<SensorsControllerV3>().SingleInstance();
            builder.RegisterType<SensorsController>().As<ISensorsController>().SingleInstance();

            builder.RegisterType<GodModeControllerV1>().SingleInstance();
            builder.RegisterType<GodModeControllerV2>().SingleInstance();
            builder.RegisterType<GodModeController>().As<IGodModeController>().SingleInstance();

            builder.RegisterType<HeuristicCoolModePolicy>().SingleInstance();
            builder.RegisterType<LearnedCoolModePolicy>().SingleInstance();
            builder.RegisterType<ThermalAwareCoolModePolicy>().SingleInstance();
            builder.RegisterInstance(FanQuantizer.Default).SingleInstance();
            builder.RegisterType<ThermalCharacterizer>().SingleInstance();
        }
    }
}
