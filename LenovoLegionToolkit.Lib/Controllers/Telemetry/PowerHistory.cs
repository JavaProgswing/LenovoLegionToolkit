using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Controllers.Telemetry;

public readonly record struct PowerSample(DateTime Time, double Watts);

/// <summary>
/// Time-windowed ring of power samples (battery charge/discharge watts). Pure; used for rolling averages,
/// runtime estimates and the battery page sparkline. Samples older than <see cref="Retention"/> are dropped.
/// </summary>
public sealed class PowerHistory(TimeSpan retention)
{
    private readonly LinkedList<PowerSample> _samples = new();
    private readonly object _sync = new();

    public TimeSpan Retention { get; } = retention;

    public int Count
    {
        get
        {
            lock (_sync)
                return _samples.Count;
        }
    }

    public void Add(DateTime time, double watts)
    {
        lock (_sync)
        {
            // A sign flip means the charger was plugged/unplugged: older samples describe the other state.
            if (_samples.Last is { } last && Math.Sign(last.Value.Watts) != Math.Sign(watts) && watts != 0 && last.Value.Watts != 0)
                _samples.Clear();

            _samples.AddLast(new PowerSample(time, watts));

            var cutoff = time - Retention;
            while (_samples.First is { } first && first.Value.Time < cutoff)
                _samples.RemoveFirst();
        }
    }

    public void Clear()
    {
        lock (_sync)
            _samples.Clear();
    }

    /// <summary>Mean watts over the trailing window ending at <paramref name="now"/>, or null with no samples.</summary>
    public double? Average(TimeSpan window, DateTime now)
    {
        lock (_sync)
        {
            var cutoff = now - window;
            double sum = 0;
            var n = 0;
            foreach (var s in _samples)
            {
                if (s.Time < cutoff)
                    continue;
                sum += s.Watts;
                n++;
            }
            return n == 0 ? null : sum / n;
        }
    }

    public IReadOnlyList<PowerSample> Snapshot()
    {
        lock (_sync)
            return _samples.ToArray();
    }

    /// <summary>Estimated runtime for <paramref name="remainingWh"/> at an average draw (watts, sign ignored).</summary>
    public static TimeSpan? EstimateRuntime(double remainingWh, double? averageWatts)
    {
        if (averageWatts is not { } w || Math.Abs(w) < 0.5 || remainingWh <= 0)
            return null;
        return TimeSpan.FromHours(remainingWh / Math.Abs(w));
    }
}
