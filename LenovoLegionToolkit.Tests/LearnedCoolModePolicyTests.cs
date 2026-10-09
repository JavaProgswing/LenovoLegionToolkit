using System.IO;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Newtonsoft.Json;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class LearnedCoolModePolicyTests
{
    private static readonly CoolModeConfig Config = new();

    private static string WriteModel(CoolModeModel model)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cool_model_{System.Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonConvert.SerializeObject(model));
        return path;
    }

    [Fact]
    public void NoModelFile_DelegatesToHeuristic()
    {
        var fallback = new HeuristicCoolModePolicy();
        var policy = new LearnedCoolModePolicy(fallback, Path.Combine(Path.GetTempPath(), "does_not_exist.json"));

        Assert.False(policy.HasModel);

        var current = new CoolModeActuators(4, 100, 100);
        var readings = new CoolModeReadings(90, 90, 80, 80);

        Assert.Equal(fallback.Decide(readings, current, Config), policy.Decide(readings, current, Config));
    }

    [Fact]
    public void ZeroModel_HoldsCurrent_AfterClamp()
    {
        var path = WriteModel(new CoolModeModel()); // all-zero weights
        try
        {
            var policy = new LearnedCoolModePolicy(new HeuristicCoolModePolicy(), path);
            Assert.True(policy.HasModel);

            var current = new CoolModeActuators(6, 80, 80);
            var readings = new CoolModeReadings(70, 70, 50, 50);

            // Zero deltas -> unchanged (already within clamp bounds).
            Assert.Equal(current, policy.Decide(readings, current, Config));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Prediction_IsClampedToSafetyEnvelope()
    {
        // Absurd weights that would push way past bounds; clamp must contain them.
        var model = new CoolModeModel
        {
            FanWeights = [1000, 0, 0, 0, 0, 0, 0, 0],   // bias pushes fan +1000
            CpuWeights = [-1000, 0, 0, 0, 0, 0, 0, 0],  // bias pushes cpu power -1000
            GpuWeights = [-1000, 0, 0, 0, 0, 0, 0, 0]
        };
        var path = WriteModel(model);
        try
        {
            var policy = new LearnedCoolModePolicy(new HeuristicCoolModePolicy(), path);
            var current = new CoolModeActuators(5, 90, 90);
            var readings = new CoolModeReadings(70, 70, 50, 50);

            var next = policy.Decide(readings, current, Config);

            Assert.Equal(Config.MaxFanLevel, next.FanLevel);
            Assert.Equal(Config.MinPowerPercent, next.CpuPowerLimitPercent);
            Assert.Equal(Config.MinPowerPercent, next.GpuPowerLimitPercent);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Critical_AlwaysUsesHeuristicEmergency_EvenWithModel()
    {
        // Model says "do nothing"; critical temp must still force the emergency branch.
        var path = WriteModel(new CoolModeModel());
        try
        {
            var fallback = new HeuristicCoolModePolicy();
            var policy = new LearnedCoolModePolicy(fallback, path);

            var current = new CoolModeActuators(5, 100, 100);
            var readings = new CoolModeReadings(Config.CriticalTemperature + 1, 80, 100, 100);

            var next = policy.Decide(readings, current, Config);

            Assert.Equal(Config.MaxFanLevel, next.FanLevel);
            Assert.True(next.CpuPowerLimitPercent < 100);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InvalidModel_FallsBackGracefully()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bad_{System.Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{ not valid json");
        try
        {
            var policy = new LearnedCoolModePolicy(new HeuristicCoolModePolicy(), path);
            Assert.False(policy.HasModel);
        }
        finally { File.Delete(path); }
    }
}
