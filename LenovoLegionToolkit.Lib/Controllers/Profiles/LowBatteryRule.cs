using System;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// Decides when the low-battery profile switch fires. It fires once per discharge: after it switched (or the
/// user was already on the target profile) it stays quiet until the charger is connected again, so picking
/// another profile by hand at 15% is respected.
/// </summary>
public sealed class LowBatteryRule
{
    public const int MinThreshold = 5;
    public const int MaxThreshold = 50;

    private bool _latched;

    public bool Latched => _latched;

    public bool ShouldSwitch(bool enabled, bool onBattery, int batteryPercent, int thresholdPercent, Guid? activeProfileId, Guid? targetProfileId)
    {
        if (!onBattery)
        {
            _latched = false;
            return false;
        }

        if (!enabled || targetProfileId is null || _latched || batteryPercent < 0)
            return false;

        if (batteryPercent > Math.Clamp(thresholdPercent, MinThreshold, MaxThreshold))
            return false;

        _latched = true;
        return activeProfileId != targetProfileId;
    }
}
