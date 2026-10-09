using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CoolModeCsvTests
{
    [Fact]
    public void Header_MatchesColumnCount()
    {
        Assert.Equal(9, CoolModeCsv.Header.Split(',').Length);
    }

    [Fact]
    public void FormatRow_EmitsAllFieldsInOrder()
    {
        var sample = new CoolModeSample(
            new CoolModeReadings(78, 65, 90, 99),
            new CoolModeActuators(8, 80, 100),
            ResultCpuTemperature: 75,
            ResultGpuTemperature: 63);

        Assert.Equal("78,65,90,99,8,80,100,75,63", CoolModeCsv.FormatRow(sample));
    }

    [Fact]
    public void FormatRow_ColumnCount_MatchesHeader()
    {
        var sample = new CoolModeSample(new CoolModeReadings(1, 2, 3, 4), new CoolModeActuators(5, 6, 7), 8, 9);
        Assert.Equal(CoolModeCsv.Header.Split(',').Length, CoolModeCsv.FormatRow(sample).Split(',').Length);
    }
}
