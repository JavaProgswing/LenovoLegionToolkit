using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// One training row: the state and action taken, plus the temperatures observed on the FOLLOWING
/// tick (the result of that action). This (state, action) -> result pairing is what the offline
/// trainer fits.
/// </summary>
public readonly record struct CoolModeSample(
    CoolModeReadings Readings,
    CoolModeActuators Actuators,
    int ResultCpuTemperature,
    int ResultGpuTemperature);

/// <summary>Pure CSV formatting for cool-mode samples (unit tested; no file I/O).</summary>
public static class CoolModeCsv
{
    public const string Header =
        "cpuTemp,gpuTemp,cpuUtil,gpuUtil,fan,cpuPwr,gpuPwr,resultCpuTemp,resultGpuTemp";

    public static string FormatRow(CoolModeSample s)
    {
        var i = CultureInfo.InvariantCulture;
        return string.Join(',', new[]
        {
            s.Readings.CpuTemperature.ToString(i),
            s.Readings.GpuTemperature.ToString(i),
            s.Readings.CpuUtilization.ToString(i),
            s.Readings.GpuUtilization.ToString(i),
            s.Actuators.FanLevel.ToString(i),
            s.Actuators.CpuPowerLimitPercent.ToString(i),
            s.Actuators.GpuPowerLimitPercent.ToString(i),
            s.ResultCpuTemperature.ToString(i),
            s.ResultGpuTemperature.ToString(i)
        });
    }

    /// <summary>
    /// Turn passively logged rows into thermal samples for fitting a <see cref="ThermalModel"/>: each
    /// row pairs the actuators held (fan, CPU/GPU power%) and the utilization with the temperatures
    /// observed on the next tick (its steady-ish result). Throttling is unknown from a passive log, so
    /// it is left false (the throttle temperature falls back to a safe default; run Calibrate to learn it).
    /// Pure (no file I/O) so it is unit tested.
    /// </summary>
    public static List<ThermalSample> ParseThermalSamples(IEnumerable<string> lines)
    {
        var list = new List<ThermalSample>();
        var i = CultureInfo.InvariantCulture;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("cpuTemp", StringComparison.Ordinal))
                continue; // blank or header

            var p = line.Split(',');
            if (p.Length < 9)
                continue;

            if (!int.TryParse(p[2], NumberStyles.Integer, i, out var cpuUtil) ||
                !int.TryParse(p[3], NumberStyles.Integer, i, out var gpuUtil) ||
                !int.TryParse(p[4], NumberStyles.Integer, i, out var fan) ||
                !int.TryParse(p[5], NumberStyles.Integer, i, out var cpuPwr) ||
                !int.TryParse(p[6], NumberStyles.Integer, i, out var gpuPwr) ||
                !int.TryParse(p[7], NumberStyles.Integer, i, out var resCpu) ||
                !int.TryParse(p[8], NumberStyles.Integer, i, out var resGpu))
                continue;

            if (resCpu <= 0 && resGpu <= 0)
                continue;

            list.Add(new ThermalSample(cpuPwr, gpuPwr, fan, cpuUtil, gpuUtil, resCpu, resGpu, false, false));
        }

        return list;
    }
}

/// <summary>Appends cool-mode samples to a CSV in AppData for offline training.</summary>
public sealed class CoolModeDataLogger
{
    public static string DefaultLogPath => Path.Combine(Folders.AppData, "cool_mode_log.csv");

    private readonly string _path;
    private readonly object _lock = new();

    public string LogPath => _path;

    public CoolModeDataLogger() : this(DefaultLogPath) { }

    public CoolModeDataLogger(string path) => _path = path;

    public void Append(CoolModeSample sample)
    {
        try
        {
            lock (_lock)
            {
                var writeHeader = !File.Exists(_path);
                using var writer = new StreamWriter(_path, append: true);
                if (writeHeader)
                    writer.WriteLine(CoolModeCsv.Header);
                writer.WriteLine(CoolModeCsv.FormatRow(sample));
            }
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to append cool-mode sample.", ex);
        }
    }
}
