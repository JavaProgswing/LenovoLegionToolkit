using System;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// Decides which profile to apply when the app starts. Plug/unplug events only fire on a change, so a laptop
/// that boots on battery never raised one and kept whatever profile was active before the shutdown.
/// </summary>
public static class StartupProfileRule
{
    /// <param name="autoSwitch">The "switch automatically" setting.</param>
    /// <param name="onBattery">Power source right now.</param>
    /// <param name="lastOnBattery">Power source when the app last looked, before this start. Null = never recorded.</param>
    /// <param name="signIn">True when Windows just started the app at sign-in, false for a manual start or app restart.</param>
    public static Guid? Choose(bool autoSwitch, bool onBattery, bool? lastOnBattery, bool signIn, Guid? activeId, Guid? acId, Guid? batteryId)
    {
        if (!autoSwitch)
            return null;

        // The charger was connected or removed while the app was not running.
        if (lastOnBattery != onBattery)
            return onBattery ? batteryId : acId;

        // Same source, app merely restarted: the hardware still has its state and a manual pick is respected.
        if (!signIn)
            return null;

        // Booting on battery always starts on the battery profile. Booting on the charger keeps the last pick,
        // but writes it again because a cold boot can reset the firmware's mode.
        return onBattery ? batteryId : activeId;
    }
}
