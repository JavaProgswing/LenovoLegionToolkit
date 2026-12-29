using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.AutoOverclock;

/// <summary>
/// Holds a freshly applied GPU overclock offset for a dwell window and reports whether it
/// survived. Pluggable so a heavier probe (e.g. driving a real 3D/compute workload and reading
/// driver error counters) can replace the default without touching the tuner or controller.
/// </summary>
public interface IGpuStabilityProbe
{
    Task<OcProbeResult> ProbeAsync(TimeSpan dwell, CancellationToken token);
}

/// <summary>
/// Default probe: watches the GPU over the dwell window. If a sensor read throws, the GPU powers
/// off, or its core clock collapses while under load, the offset is judged unstable. This catches
/// TDR/driver-reset style failures. It does NOT generate load itself - for a meaningful result the
/// user should be running their game/benchmark during the run (the controller surfaces this).
/// </summary>
public class SensorWatchStabilityProbe(ISensorsController sensorsController) : IGpuStabilityProbe
{
    private const int LoadUtilizationThreshold = 30;
    private const int ClockCollapseThreshold = 200; // MHz

    public async Task<OcProbeResult> ProbeAsync(TimeSpan dwell, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var elapsed = TimeSpan.Zero;

        while (elapsed < dwell)
        {
            if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                break;
            elapsed += TimeSpan.FromSeconds(1);

            try
            {
                var data = await sensorsController.GetDataAsync().ConfigureAwait(false);
                var gpu = data.GPU;

                // Under real load the core clock should be well above idle. A collapse to near
                // zero while utilization is high is a strong instability/reset signal.
                if (gpu.Utilization >= LoadUtilizationThreshold && gpu.CoreClock is >= 0 and < ClockCollapseThreshold)
                    return OcProbeResult.Unstable;
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Stability probe read failed - treating as unstable.", ex);
                return OcProbeResult.Unstable;
            }
        }

        return OcProbeResult.Stable;
    }
}
