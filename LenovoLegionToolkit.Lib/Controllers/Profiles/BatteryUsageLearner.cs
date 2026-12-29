using System;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>What a profile was seen drawing from the battery, and for how many minutes it was watched.</summary>
public sealed record BatteryUsage(double Watts, double Minutes);

/// <summary>
/// Learns how much power each profile really uses on this laptop with this user's apps, from one reading per
/// minute. Only observes; it never changes a setting. The result is shown as "about 5h 40m on a full charge".
/// </summary>
public sealed class BatteryUsageLearner
{
    /// <summary>Below this, one long compile or video call would pass for the profile's normal draw.</summary>
    public const double MinMinutesToShow = 20;

    /// <summary>Old habits fade: after this many minutes a new reading always counts for 1/300.</summary>
    private const double MemoryMinutes = 300;

    /// <summary>Fans, clocks and the GPU need a moment to settle after a switch or after unplugging.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    /// <summary>A longer pause between readings means the laptop was asleep.</summary>
    private static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(3);

    private Guid? _profileId;
    private DateTime _since;
    private DateTime _last;

    /// <param name="batteryWatts">Battery power, negative while discharging.</param>
    /// <returns>The new value to remember for the profile, or null when this reading does not count.</returns>
    public BatteryUsage? Observe(Guid? profileId, bool onBattery, double batteryWatts, DateTime now, BatteryUsage? known)
    {
        if (!onBattery || profileId is null)
        {
            _profileId = null;
            return null;
        }

        if (_profileId != profileId || now - _last > MaxGap || now < _last)
        {
            _profileId = profileId;
            _since = now;
            _last = now;
            return null;
        }

        var minutes = (now - _last).TotalMinutes;
        _last = now;

        var draw = -batteryWatts;
        if (now - _since < SettleTime || minutes <= 0 || draw is not (> 1 and < 300))
            return null;

        if (known is null || known.Minutes <= 0)
            return new BatteryUsage(draw, minutes);

        // A plain average at first, a slowly moving one later.
        var weight = minutes / Math.Min(known.Minutes + minutes, MemoryMinutes);
        return new BatteryUsage(known.Watts + (draw - known.Watts) * weight, known.Minutes + minutes);
    }

    /// <summary>Runtime on a full charge, or null while too little is known.</summary>
    public static TimeSpan? FullChargeRuntime(BatteryUsage? usage, double fullChargeWattHours) =>
        usage is { Watts: > 0, Minutes: >= MinMinutesToShow } && fullChargeWattHours > 0
            ? TimeSpan.FromHours(fullChargeWattHours / usage.Watts)
            : null;
}
