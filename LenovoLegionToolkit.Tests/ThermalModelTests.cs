using System;
using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class ThermalModelTests
{
    // Ground-truth planes the synthetic samples are generated from.
    private static double CpuTruth(int p, int f, int u) => 35 + 0.30 * p - 2.0 * f + 0.10 * u;
    private static double GpuTruth(int p, int f, int u) => 33 + 0.35 * p - 2.0 * f + 0.08 * u;

    private static List<ThermalSample> Samples()
    {
        // Independent variation in power, fan and util so the 4-parameter fit is full rank.
        var grid = new (int p, int f, int u)[]
        {
            (100, 2, 90), (100, 5, 60), (70, 8, 90), (70, 2, 60),
            (40, 5, 90), (40, 8, 60), (100, 8, 80), (40, 2, 70)
        };

        var list = new List<ThermalSample>();
        foreach (var (p, f, u) in grid)
        {
            var cpuTemp = (int)Math.Round(CpuTruth(p, f, u));
            var gpuTemp = (int)Math.Round(GpuTruth(p, f, u));
            // Flag the hottest CPU point as throttling so the throttle temperature can be learned.
            var cpuThrottle = p == 100 && f == 2;
            list.Add(new ThermalSample(p, p, f, u, u, cpuTemp, gpuTemp, cpuThrottle, false));
        }
        return list;
    }

    [Fact]
    public void Fit_RecoversPlane_AndIsValid()
    {
        var model = ThermalModel.Fit(Samples());

        Assert.True(model.IsValid);
        Assert.Equal(8, model.SampleCount);

        // Predictions match the ground-truth plane within rounding noise.
        var predicted = model.PredictCpuTemperature(80, 4, 75);
        Assert.True(Math.Abs(predicted - CpuTruth(80, 4, 75)) < 1.0, $"predicted={predicted}");
    }

    [Fact]
    public void Fit_LearnsThrottleTemperature_FromFlaggedSamples()
    {
        var model = ThermalModel.Fit(Samples());
        // Only the (100,2,90) point was flagged: throttle temp == its CPU temperature.
        Assert.Equal((int)Math.Round(CpuTruth(100, 2, 90)), model.CpuThrottleTemperature);
        // No GPU throttling flagged -> safe default.
        Assert.Equal(ThermalModel.DefaultThrottleTemperatureC, model.GpuThrottleTemperature);
    }

    [Fact]
    public void MaxPowerForTarget_HoldsAtOrBelowTarget()
    {
        var model = ThermalModel.Fit(Samples());
        const int target = 60;
        const int fan = 4;
        const int util = 75;

        var power = model.MaxCpuPowerPercentForTarget(target, fan, util);

        Assert.InRange(power, 0, 100);
        Assert.True(model.PredictCpuTemperature(power, fan, util) <= target + 1.0);
    }

    [Fact]
    public void MinFanForTarget_HoldsAtOrBelowTarget()
    {
        var model = ThermalModel.Fit(Samples());
        const int target = 70;
        const int power = 100;
        const int util = 75;

        var fan = model.MinCpuFanLevelForTarget(target, power, util, minFan: 0, maxFan: 10);

        Assert.InRange(fan, 0, 10);
        Assert.True(model.PredictCpuTemperature(power, fan, util) <= target + 1.0);
    }

    [Fact]
    public void Fit_TooFewSamples_NotValid()
    {
        var model = ThermalModel.Fit(new List<ThermalSample> { new(100, 100, 5, 90, 90, 80, 75, false, false) });
        Assert.False(model.IsValid);
    }

    [Fact]
    public void EmptyModel_NotValid()
    {
        Assert.False(new ThermalModel().IsValid);
    }

    [Fact]
    public void ModelWithoutLearnedFanCooling_IsRejected()
    {
        var model = new ThermalModel
        {
            CpuTempCoeffs = [30, 0.2, 0.1, 0.1],
            GpuTempCoeffs = [30, 0.2, -1, 0.1],
            SampleCount = 20
        };

        Assert.False(model.IsValid);
    }
}
