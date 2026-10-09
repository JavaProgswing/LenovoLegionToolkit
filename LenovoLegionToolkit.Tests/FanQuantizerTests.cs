using System.Linq;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class FanQuantizerTests
{
    private static readonly FanQuantizer Q = FanQuantizer.Default; // [1400,1700,1900,2200,2500,3100,3500,4800]

    [Fact]
    public void LevelCount_MatchesSupportedSteps()
    {
        Assert.Equal(8, Q.LevelCount);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1400)]
    [InlineData(8, 4800)]
    [InlineData(99, 4800)] // clamps to top
    public void RpmForLevel_MapsAndClamps(int level, int expectedRpm)
    {
        Assert.Equal(expectedRpm, Q.RpmForLevel(level));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1400, 1)]
    [InlineData(1500, 2)] // rounds UP so cooling is never under-delivered
    [InlineData(2200, 4)]
    [InlineData(9000, 8)] // beyond max -> top level
    public void LevelForRpmAtLeast_RoundsUp(int rpm, int expectedLevel)
    {
        Assert.Equal(expectedLevel, Q.LevelForRpmAtLeast(rpm));
    }

    [Fact]
    public void NearestLevelForRpm_PicksClosest()
    {
        Assert.Equal(1, Q.NearestLevelForRpm(1450)); // closer to 1400 than 1700
        Assert.Equal(2, Q.NearestLevelForRpm(1650)); // closer to 1700
    }

    [Fact]
    public void BuildCurve_IsMonotonic_Quantized_AndReachesTop()
    {
        ushort[] floor = [0, 0, 0, 0, 0, 0, 0, 1, 3, 5];
        var table = Q.BuildCurve(startLevel: 1, topLevel: 8, floor);

        Assert.Equal(10, table.Length);
        Assert.All(table, v => Assert.InRange((int)v, 0, Q.LevelCount));
        for (var i = 1; i < table.Length; i++)
            Assert.True(table[i] >= table[i - 1], "curve must be non-decreasing");
        Assert.Equal(8, table[^1]);
    }

    [Fact]
    public void BuildCurve_RespectsFloor()
    {
        ushort[] floor = [0, 0, 0, 0, 0, 0, 0, 1, 3, 5];
        var table = Q.BuildCurve(startLevel: 1, topLevel: 3, floor);

        // Even with a low top, the hottest bins cannot drop below the machine minimum.
        Assert.True(table[8] >= 3);
        Assert.True(table[9] >= 5);
    }

    [Fact]
    public void BuildFlat_HoldsLevel_ButEscalatesToMaxAtTop()
    {
        ushort[] floor = new ushort[10];
        var table = Q.BuildFlat(5, floor);

        Assert.Equal(5, table[0]);                 // operating level in the modulation zone
        Assert.Equal(Q.LevelCount, table[^1]);     // safety backstop: hottest bin = MAX
        for (var i = 1; i < table.Length; i++)
            Assert.True(table[i] >= table[i - 1]);
    }

    // The exact dangerous case from the LOQ 15IRX9: a low operating fan level must NEVER leave the
    // hottest temperature bin slow. The fan table is the last line of defense.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void BuildCurve_LowOperatingLevel_StillMaxesHottestBin(int top)
    {
        ushort[] floor = [1, 1, 1, 1, 1, 1, 1, 1, 3, 5];
        var table = Q.BuildCurve(startLevel: 0, topLevel: top, floor);

        Assert.Equal(Q.LevelCount, table[^1]); // hottest bin pinned to MAX regardless of operating level
        for (var i = 1; i < table.Length; i++)
            Assert.True(table[i] >= table[i - 1], "curve must be non-decreasing");
    }

    [Fact]
    public void Curve_NeverExceedsRealLevels()
    {
        var table = Q.BuildCurve(0, 99, new ushort[10]);
        Assert.True(table.Max() <= Q.LevelCount);
    }

    // Calibration must actually realize the swept fan level at temperature (no escalation), unlike the
    // live cool-mode curve which always escalates to MAX at the top for safety.
    [Fact]
    public void BuildMeasurementTable_IsFlat_WithoutSafetyBackstop()
    {
        ushort[] floor = [1, 1, 1, 1, 1, 1, 1, 1, 3, 5];
        var table = Q.BuildMeasurementTable(2, floor);

        Assert.Equal(2, table[0]);                 // swept level realized in the cool bins
        Assert.True(table[^1] < Q.LevelCount);     // NOT forced to max (would be with the backstop)
        for (var i = 1; i < table.Length; i++)
            Assert.True(table[i] >= table[i - 1]);

        // The live curve at the same level DOES escalate to max - the safety contrast.
        Assert.Equal(Q.LevelCount, Q.BuildCurve(2, 2, floor)[^1]);
    }
}
