using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CoolModeLogParseTests
{
    [Fact]
    public void ParseThermalSamples_MapsColumns_SkipsHeaderAndJunk()
    {
        var lines = new[]
        {
            CoolModeCsv.Header,
            "90,88,80,70,5,100,90,86,84",   // valid
            "85,80,50,40,6,80,100,82,79",   // valid
            "garbage,row",                  // too few cols
            "",                             // blank
            "1,2,x,4,5,6,7,8,9"             // non-numeric util -> skipped
        };

        var samples = CoolModeCsv.ParseThermalSamples(lines);

        Assert.Equal(2, samples.Count);

        var s = samples[0];
        Assert.Equal(100, s.CpuPowerPercent);   // p[5]
        Assert.Equal(90, s.GpuPowerPercent);    // p[6]
        Assert.Equal(5, s.FanLevel);            // p[4]
        Assert.Equal(80, s.CpuUtilization);     // p[2]
        Assert.Equal(70, s.GpuUtilization);     // p[3]
        Assert.Equal(86, s.CpuTemperature);     // result CPU temp p[7]
        Assert.Equal(84, s.GpuTemperature);     // result GPU temp p[8]
        Assert.False(s.CpuThrottling);          // passive log -> unknown
    }

    [Fact]
    public void ParseThermalSamples_DropsRowsWithNoValidResultTemp()
    {
        var samples = CoolModeCsv.ParseThermalSamples(new[] { "90,88,80,70,5,100,90,0,-1" });
        Assert.Empty(samples);
    }
}
