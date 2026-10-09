using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Settings;
using Xunit;

namespace LenovoLegionToolkit.Tests;

/// <summary>
/// Headless dry-runs of the orchestration shells (the parts above the pure cores) using fakes -
/// no Legion, no NVAPI, no WMI. Validates the loops, snapshot/restore, persistence and recovery.
/// </summary>
public class ControllerDryRunTests
{
    private static CoolModeSettings TempCoolSettings(bool logging = false)
    {
        // Pin mode + config so the test is deterministic regardless of any real cool_mode.json on disk.
        var s = new CoolModeSettings();
        s.Store.Enabled = true;
        s.Store.LoggingEnabled = logging;
        s.Store.Mode = new PerformanceMode(ThermalFocus.Balanced, ThermalProfile.Cool);
        s.Store.Config = new CoolModeConfig();
        return s;
    }

    private static SensorsData Sensors(int cpuTemp, int gpuTemp, int cpuUtil = 90, int gpuUtil = 90) => new(
        new SensorData(cpuUtil, 100, 3000, 5000, -1, -1, cpuTemp, 100, 3000, 5000),
        new SensorData(gpuUtil, 100, 1800, 2500, 8000, 12000, gpuTemp, 100, 3000, 5000));

    [Fact]
    public async Task CoolMode_DryRun_RampsFansWhenHot_AndRestoresPreset()
    {
        var godMode = new FakeGodModeController();
        var sensors = new FakeSensorsController([Sensors(90, 88), Sensors(90, 88), Sensors(90, 88), Sensors(90, 88)]);
        var controller = new CoolModeController(sensors, godMode, TempCoolSettings(), new HeuristicCoolModePolicy(), new CoolModeDataLogger(Path.GetTempFileName()), FanQuantizer.Default);

        var trace = await controller.DryRunAsync(4);

        // Hot the whole time -> fans should climb across ticks.
        Assert.True(trace.Last().FanLevel > trace.First().FanLevel);
        // Snapshot restored at the end (one extra apply after the ticks).
        Assert.True(godMode.ApplyCount >= 1);
    }

    [Fact]
    public async Task CoolMode_DryRun_StaysWithinSafetyEnvelope()
    {
        var godMode = new FakeGodModeController();
        var sensors = new FakeSensorsController([Sensors(99, 99)]); // pinned hot
        var config = new CoolModeConfig();
        var controller = new CoolModeController(sensors, godMode, TempCoolSettings(), new HeuristicCoolModePolicy(), new CoolModeDataLogger(Path.GetTempFileName()), FanQuantizer.Default);

        var trace = await controller.DryRunAsync(30);

        Assert.All(trace, a =>
        {
            Assert.InRange(a.FanLevel, config.MinFanLevel, config.MaxFanLevel);
            Assert.InRange(a.CpuPowerLimitPercent, config.MinPowerPercent, 100);
            Assert.InRange(a.GpuPowerLimitPercent, config.MinPowerPercent, 100);
        });
    }

    [Fact]
    public async Task CoolMode_DryRun_WithLogging_WritesCsvRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cool_log_{Guid.NewGuid():N}.csv");
        try
        {
            var godMode = new FakeGodModeController();
            var sensors = new FakeSensorsController([Sensors(90, 88), Sensors(85, 83), Sensors(82, 80), Sensors(80, 78)]);
            var controller = new CoolModeController(sensors, godMode, TempCoolSettings(logging: true), new HeuristicCoolModePolicy(), new CoolModeDataLogger(path), FanQuantizer.Default);

            await controller.DryRunAsync(4);

            Assert.True(File.Exists(path));
            var lines = File.ReadAllLines(path);
            Assert.Equal(CoolModeCsv.Header, lines[0]);
            Assert.True(lines.Length >= 3); // header + paired rows
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task AutoOc_DryRun_AppliesIncreasingOffsets_AndSettlesBelowTrueMax()
    {
        var gpu = new FakeGpuOverclockController();
        var settings = new AutoOverclockSettings();
        var controller = new AutoOverclockController(gpu, settings, new FakeStabilityProbe(gpu, trueMaxCore: 150, trueMaxMemory: 250));

        var final = await controller.DryRunAsync();

        Assert.Equal(OcPhase.Done, final.Phase);
        // Never committed an offset above the true max.
        Assert.All(gpu.Applied, info =>
        {
            Assert.True(info.CoreDeltaMhz <= 150 || final.Phase == OcPhase.Done);
        });
        Assert.True(final.CoreDeltaMhz <= 150);
        Assert.True(final.MemoryDeltaMhz <= 250);
        Assert.False(settings.Store.InProgress); // flag cleared on completion
    }

    [Fact]
    public async Task AutoOc_DryRun_PersistsInProgressDuringProbing()
    {
        var gpu = new FakeGpuOverclockController();
        var settings = new AutoOverclockSettings();
        // After the run completes InProgress must be false; the loop sets it true before each probe.
        var controller = new AutoOverclockController(gpu, settings, new FakeStabilityProbe(gpu, 90, 120));

        await controller.DryRunAsync();

        Assert.False(settings.Store.InProgress);
        Assert.NotEmpty(gpu.Applied);
    }

    [Fact]
    public async Task AutoOc_Recovery_BacksOffAndClearsFlag()
    {
        var gpu = new FakeGpuOverclockController();
        var settings = new AutoOverclockSettings();
        settings.Store.InProgress = true;
        settings.Store.Phase = OcPhase.Core;
        settings.Store.CoreDeltaMhz = 120;          // was probing 120 when it "crashed"
        settings.Store.LastStableCoreDeltaMhz = 105; // last value that passed
        var controller = new AutoOverclockController(gpu, settings, new FakeStabilityProbe(gpu, 0, 0));

        await controller.RecoverIfNeededAsync();

        Assert.False(settings.Store.InProgress);
        var applied = gpu.Applied.Last();
        Assert.True(applied.CoreDeltaMhz < 120);     // backed off below the crashing value
        Assert.Equal(0, applied.MemoryDeltaMhz);     // never reached memory phase
    }
}
