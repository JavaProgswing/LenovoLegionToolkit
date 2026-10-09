using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Settings;
using Newtonsoft.Json;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class ThermalCharacterizerTests
{
    [Fact]
    public void EstimatePointCount_CountsBothPasses_OverDistinctFans()
    {
        var config = new ThermalCharacterizationConfig { FanLevels = [3, 5, 8], PowerLevels = [100, 75, 55] };
        Assert.Equal(2 * 3 * 3, config.EstimatePointCount());
    }

    [Fact]
    public void EstimatePointCount_DeduplicatesFanLevels()
    {
        var config = new ThermalCharacterizationConfig { FanLevels = [5, 5, 8], PowerLevels = [100] };
        Assert.Equal(2 * 2 * 1, config.EstimatePointCount());
    }

    [Fact]
    public void EstimateDuration_ScalesWithPointsAndSettleTime()
    {
        var config = new ThermalCharacterizationConfig
        {
            FanLevels = [3, 5],
            PowerLevels = [100, 75],
            SettleTime = TimeSpan.FromSeconds(45)
        };
        Assert.Equal(TimeSpan.FromSeconds(8 * 45), config.EstimateDuration());
    }

    private static SensorsData Loaded() => new(
        new SensorData(90, 100, 4000, 5000, -1, -1, 75, 100, 3000, 5000),
        new SensorData(80, 100, 1800, 2500, 8000, 12000, 65, 100, 3000, 5000));

    private static ThermalCharacterizer Build(out FakeGodModeController godMode, out ThermalCharacterizationSettings settings, out string profilePath)
    {
        godMode = new FakeGodModeController();
        settings = new ThermalCharacterizationSettings();
        profilePath = Path.Combine(Path.GetTempPath(), $"thermal_prof_{Guid.NewGuid():N}.json");

        var sensors = new FakeSensorsController([Loaded()]);
        var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), profilePath);

        return new ThermalCharacterizer(sensors, godMode, FanQuantizer.Default, policy, settings)
        {
            ProfilePath = profilePath,
            RecoverySnapshotPath = profilePath + ".recovery"
        };
    }

    [Fact]
    public async Task DryRun_SweepsFullGrid_RestoresAndRecordsRun()
    {
        var characterizer = Build(out var godMode, out var settings, out var profilePath);
        try
        {
            var model = await characterizer.DryRunAsync();

            // 2 passes (CPU+GPU) x 3 fan levels x 3 power levels.
            Assert.Equal(18, model.SampleCount);
            Assert.False(settings.Store.InProgress);          // cleared in finally
            Assert.NotNull(settings.Store.LastRunUtc);
            Assert.Equal(18, settings.Store.LastSampleCount);
            Assert.True(godMode.ApplyCount > 0);              // applied operating points + restore
        }
        finally { if (File.Exists(profilePath)) File.Delete(profilePath); }
    }

    [Fact]
    public async Task DryRun_NotRunningAfterCompletion()
    {
        var characterizer = Build(out _, out _, out var profilePath);
        try
        {
            await characterizer.DryRunAsync();
            Assert.False(characterizer.IsRunning);
        }
        finally { if (File.Exists(profilePath)) File.Delete(profilePath); }
    }

    [Fact]
    public async Task Completed_IsRaisedAfterCalibrationStateIsCleared()
    {
        var characterizer = Build(out _, out var settings, out var profilePath);
        bool? inProgressWhenCompleted = null;
        characterizer.Completed += (_, _) => inProgressWhenCompleted = settings.Store.InProgress;
        try
        {
            await characterizer.DryRunAsync();
            Assert.False(inProgressWhenCompleted);
        }
        finally { if (File.Exists(profilePath)) File.Delete(profilePath); }
    }

    [Fact]
    public async Task DryRun_InterleavesEveryFanPowerPair()
    {
        var characterizer = Build(out _, out _, out var profilePath);
        var points = new List<(int fan, int power)>();
        characterizer.Progress += (_, p) =>
        {
            if (p.Target == CharacterizationLoadTarget.Cpu)
                points.Add((p.FanLevel, p.PowerPercent));
        };
        try
        {
            await characterizer.DryRunAsync();

            Assert.Equal(9, points.Count);
            Assert.Equal(9, points.Distinct().Count());
            Assert.Equal((3, 100), points[0]);
            Assert.Equal((5, 75), points[1]);
            Assert.Equal((8, 55), points[2]);
        }
        finally { if (File.Exists(profilePath)) File.Delete(profilePath); }
    }

    [Fact]
    public async Task DryRun_AvailableLoadWithUtilization_CompletesFullSweep()
    {
        // Available load + adequate utilization: the warm-up wait and per-point load gate must not
        // block a healthy run - the full grid is still sampled.
        var characterizer = Build(out var godMode, out var settings, out var profilePath);
        try
        {
            var model = await characterizer.DryRunAsync(new FakeCharacterizationLoad(), validateLoad: true);

            Assert.Equal(18, model.SampleCount);
            Assert.False(characterizer.IsRunning);
            Assert.False(settings.Store.InProgress);
            Assert.True(godMode.ApplyCount > 0);
        }
        finally { if (File.Exists(profilePath)) File.Delete(profilePath); }
    }

    [Fact]
    public async Task DryRun_AvailableLoadWithoutUtilization_FailsAfterTwoPointsAndRestores()
    {
        var low = new SensorsData(
            new SensorData(5, 100, 3000, 5000, -1, -1, 60, 100, 2000, 5000),
            new SensorData(4, 100, 1200, 2500, 5000, 12000, 55, 100, 2000, 5000));
        var sensors = new FakeSensorsController([low]);
        var godMode = new FakeGodModeController();
        var settings = new ThermalCharacterizationSettings();
        var profilePath = Path.Combine(Path.GetTempPath(), $"thermal_prof_{Guid.NewGuid():N}.json");
        var recoveryPath = profilePath + ".recovery";
        var policy = new ThermalAwareCoolModePolicy(new HeuristicCoolModePolicy(), profilePath);
        var characterizer = new ThermalCharacterizer(sensors, godMode, FanQuantizer.Default, policy, settings)
        {
            ProfilePath = profilePath,
            RecoverySnapshotPath = recoveryPath
        };
        var progress = 0;
        characterizer.Progress += (_, _) => progress++;

        try
        {
            var model = await characterizer.DryRunAsync(new FakeCharacterizationLoad(), validateLoad: true);

            Assert.False(model.IsValid);
            Assert.Equal(2, progress);
            Assert.False(settings.Store.InProgress);
            Assert.False(settings.Store.LastRunSucceeded);
            Assert.Contains("CPU workload stayed below", settings.Store.LastError);
            Assert.False(File.Exists(recoveryPath));
            Assert.True(godMode.ApplyCount >= 3); // two operating points plus restore
        }
        finally
        {
            if (File.Exists(profilePath)) File.Delete(profilePath);
            if (File.Exists(recoveryPath)) File.Delete(recoveryPath);
        }
    }

    [Fact]
    public async Task RecoverIfNeeded_RestoresDurableSnapshotAndClearsInterruptedState()
    {
        var characterizer = Build(out var godMode, out var settings, out var profilePath);
        var recoveryPath = profilePath + ".recovery";
        var original = godMode.State;
        settings.Store.InProgress = true;
        File.WriteAllText(recoveryPath, JsonConvert.SerializeObject(original));

        try
        {
            var recovered = await characterizer.RecoverIfNeededAsync();

            Assert.True(recovered);
            Assert.False(settings.Store.InProgress);
            Assert.False(settings.Store.LastRunSucceeded);
            Assert.Contains("restored on startup", settings.Store.LastError);
            Assert.Equal(original.ActivePresetId, godMode.State.ActivePresetId);
            Assert.False(File.Exists(recoveryPath));
            Assert.True(godMode.ApplyCount > 0);
        }
        finally
        {
            if (File.Exists(profilePath)) File.Delete(profilePath);
            if (File.Exists(recoveryPath)) File.Delete(recoveryPath);
        }
    }
}
