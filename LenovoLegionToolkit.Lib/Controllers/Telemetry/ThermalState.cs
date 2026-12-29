namespace LenovoLegionToolkit.Lib.Controllers.Telemetry;

public static class ThermalState
{
    /// <summary>Assumed limit when the current mode doesn't tell us its own.</summary>
    public const int DefaultLimit = 95;

    /// <summary>
    /// True when a chip is held back by heat: busy, at its temperature limit and well below its top clock.
    /// A low clock alone proves nothing - every quiet or battery mode lowers it on purpose.
    /// </summary>
    public static bool IsThrottling(SensorData die, int? temperatureLimit) =>
        die.Utilization >= 50
        && die.Temperature >= (temperatureLimit ?? DefaultLimit) - 2
        && die.CoreClock > 0
        && die.MaxCoreClock > 0
        && die.CoreClock < die.MaxCoreClock * 85 / 100;
}
