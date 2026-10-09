using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Maps between the EC's abstract fan levels and the machine's actual supported RPM steps, and
/// builds the 10-point fan table the GodMode controller writes.
///
/// The fan controller only realizes a handful of discrete speeds, so a fan "level" N (1-based)
/// corresponds to <see cref="SupportedRpm"/>[N-1]; level 0 is off. There is no point asking for a
/// level outside that set - the EC would just round it - so every curve this builds is quantized
/// to a real level and is monotonic non-decreasing across the temperature bins.
/// </summary>
public sealed class FanQuantizer
{
    /// <summary>Default steps for this chassis (ascending RPM). Level i (1-based) -> SupportedRpm[i-1].</summary>
    public static readonly FanQuantizer Default = new([1400, 1700, 1900, 2200, 2500, 3100, 3500, 4800]);

    public IReadOnlyList<int> SupportedRpm { get; }

    /// <summary>Number of non-zero levels (e.g. 8). Valid levels are 0 (off)..LevelCount.</summary>
    public int LevelCount => SupportedRpm.Count;

    public FanQuantizer(IReadOnlyList<int> supportedRpm)
    {
        if (supportedRpm is null || supportedRpm.Count == 0)
            throw new ArgumentException("At least one supported RPM step is required.", nameof(supportedRpm));

        SupportedRpm = supportedRpm.Distinct().OrderBy(r => r).ToArray();
    }

    /// <summary>RPM realized by a level (0 = off, clamped into range).</summary>
    public int RpmForLevel(int level)
    {
        if (level <= 0)
            return 0;
        return SupportedRpm[Math.Clamp(level, 1, LevelCount) - 1];
    }

    /// <summary>Smallest level whose RPM is at least <paramref name="rpm"/> (rounds up so cooling is never under-delivered).</summary>
    public int LevelForRpmAtLeast(int rpm)
    {
        if (rpm <= 0)
            return 0;
        for (var i = 0; i < LevelCount; i++)
            if (SupportedRpm[i] >= rpm)
                return i + 1;
        return LevelCount;
    }

    /// <summary>Level whose RPM is closest to <paramref name="rpm"/>.</summary>
    public int NearestLevelForRpm(int rpm)
    {
        if (rpm <= 0)
            return 0;
        var best = 1;
        var bestDist = int.MaxValue;
        for (var i = 0; i < LevelCount; i++)
        {
            var dist = Math.Abs(SupportedRpm[i] - rpm);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i + 1;
            }
        }
        return best;
    }

    /// <summary>The temperature bin (0..9) by which the operating level is reached; above it the curve
    /// escalates to maximum fan as a hard thermal backstop.</summary>
    public const int OperatingKneeBin = 7;

    /// <summary>
    /// Build a 10-point fan-level curve. Across the lower (cooler) bins it ramps from
    /// <paramref name="startLevel"/> up to <paramref name="topLevel"/> (the level Cool Mode wants at the
    /// target temperature). Across the hottest bins it then escalates to <see cref="LevelCount"/> (MAX),
    /// no matter how low the operating level is.
    ///
    /// SAFETY: the fan table is the last line of defense - whatever Cool Mode or a bad/learned model
    /// chooses, the hottest temperature bin always commands maximum fan. A low operating level can never
    /// leave fans slow while the die is at its hottest. Output is monotonic, never below the machine's
    /// <paramref name="floor"/> table, and every point is a real level in [0, LevelCount].
    /// </summary>
    public ushort[] BuildCurve(int startLevel, int topLevel, IReadOnlyList<ushort> floor)
    {
        var start = Math.Clamp(startLevel, 0, LevelCount);
        var top = Math.Clamp(topLevel, start, LevelCount);
        const int last = 9;

        var table = new ushort[10];
        var prev = 0;
        for (var i = 0; i < table.Length; i++)
        {
            // Lower bins ramp start -> top (the modulation zone); hottest bins ramp top -> MAX (backstop).
            double ramp = i <= OperatingKneeBin
                ? start + (top - start) * (i / (double)OperatingKneeBin)
                : top + (LevelCount - top) * ((i - OperatingKneeBin) / (double)(last - OperatingKneeBin));

            var floored = floor is not null && i < floor.Count ? Math.Min((int)floor[i], LevelCount) : 0;
            var level = Math.Max(Math.Max((int)Math.Round(ramp), floored), prev); // monotonic + respect floor
            level = Math.Clamp(level, 0, LevelCount);
            table[i] = (ushort)level;
            prev = level;
        }
        return table;
    }

    /// <summary>Holds <paramref name="level"/> through the modulation zone but still escalates to MAX at the
    /// hottest bins (see <see cref="BuildCurve"/>) - "flat" never means slow fans at high temperature.</summary>
    public ushort[] BuildFlat(int level, IReadOnlyList<ushort> floor) => BuildCurve(level, level, floor);

    /// <summary>
    /// A truly flat table at <paramref name="level"/> with NO safety escalation, for the supervised
    /// characterization sweep ONLY: the swept fan level must actually be realized at the (hot) operating
    /// temperature for its cooling effect to be measurable - the escalating backstop would otherwise force
    /// max fan and hide the effect. Live Cool Mode never uses this; it always uses <see cref="BuildCurve"/>.
    /// Still respects the machine's minimum floor and stays monotonic.
    /// </summary>
    public ushort[] BuildMeasurementTable(int level, IReadOnlyList<ushort> floor)
    {
        var lvl = Math.Clamp(level, 0, LevelCount);
        var table = new ushort[10];
        var prev = 0;
        for (var i = 0; i < table.Length; i++)
        {
            var floored = floor is not null && i < floor.Count ? Math.Min((int)floor[i], LevelCount) : 0;
            var v = Math.Clamp(Math.Max(Math.Max(lvl, floored), prev), 0, LevelCount);
            table[i] = (ushort)v;
            prev = v;
        }
        return table;
    }
}
