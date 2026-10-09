using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CalibrationDiagnosticsTests
{
    // The exact unusable capture from a LOQ 15IRX9: actuators swept, temperatures flat.
    private static List<ThermalSample> FlatCapture() =>
    [
        new(100, 100, 3, 93, 4, 98, 77, true, false),
        new(75, 100, 5, 91, 7, 97, 78, true, false),
        new(55, 100, 8, 96, 7, 98, 77, true, false),
        new(100, 100, 5, 95, 5, 97, 78, true, false),
        new(75, 100, 8, 94, 2, 98, 76, true, false),
        new(55, 100, 3, 90, 3, 97, 78, true, false),
        new(100, 100, 8, 97, 3, 98, 77, true, false),
        new(75, 100, 3, 89, 3, 98, 79, true, false),
        new(55, 100, 5, 89, 2, 97, 79, true, false),
        new(100, 100, 3, 17, 97, 96, 87, false, false),
        new(100, 75, 5, 6, 58, 92, 86, false, false),
        new(100, 55, 8, 19, 94, 95, 86, false, false),
        new(100, 100, 5, 17, 96, 96, 87, false, true),
        new(100, 75, 8, 18, 94, 96, 87, false, false),
        new(100, 55, 3, 6, 63, 94, 86, false, true),
        new(100, 100, 8, 16, 92, 95, 87, false, false),
        new(100, 75, 3, 42, 96, 97, 86, true, true),
        new(100, 55, 5, 7, 74, 92, 87, false, false),
    ];

    [Fact]
    public void Explain_FlatCapture_ReportsNonResponsiveActuators()
    {
        var reason = CalibrationDiagnostics.Explain(FlatCapture());

        Assert.NotNull(reason);
        Assert.Contains("barely moved", reason);
        Assert.Contains("doesn't honor GodMode", reason);
        // It is the unusable model the characterizer would also reject.
        Assert.False(ThermalModel.Fit(FlatCapture()).IsValid);
    }

    [Fact]
    public void Explain_TooFewSamples_SaysSo()
    {
        var reason = CalibrationDiagnostics.Explain([new ThermalSample(100, 100, 5, 90, 90, 80, 75, false, false)]);
        Assert.NotNull(reason);
        Assert.Contains("usable points", reason);
    }

    [Fact]
    public void Explain_ResponsiveSweep_ReturnsNull()
    {
        var samples = new List<ThermalSample>();
        foreach (var power in new[] { 55, 75, 100 })
        foreach (var fan in new[] { 3, 5, 8 })
        {
            var cpuTemp = 60 + (int)(0.3 * power) - 2 * fan;
            var gpuTemp = 55 + (int)(0.3 * power) - 2 * fan;
            samples.Add(new ThermalSample(power, power, fan, 90, 90, cpuTemp, gpuTemp, false, false));
        }

        Assert.Null(CalibrationDiagnostics.Explain(samples));
    }
}
