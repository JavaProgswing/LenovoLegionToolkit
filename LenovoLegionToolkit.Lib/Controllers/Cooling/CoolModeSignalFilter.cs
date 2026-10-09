using System;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Smooths die temperatures and estimates their trend so the policy can react to where the
/// temperature is heading instead of where it is. Sensor readings on these machines jump by several
/// degrees between samples (boost bursts), which made the plain loop chase noise.
///
/// Safety property: the effective temperature fed to the policy is never lower than the raw reading.
/// Prediction only ever adds anticipation while a die is heating, so the critical-temperature branch
/// still fires on the raw value and cooling can never be delayed by the filter.
/// </summary>
public sealed class CoolModeSignalFilter
{
    private readonly double _alpha;
    private readonly double _slopeAlpha;

    private double? _cpuEma;
    private double? _gpuEma;

    /// <summary>Smoothed heating rate in °C/s (positive = heating).</summary>
    public double CpuSlope { get; private set; }

    public double GpuSlope { get; private set; }

    public CoolModeSignalFilter(double alpha = 0.5, double slopeAlpha = 0.35)
    {
        _alpha = Math.Clamp(alpha, 0.05, 1);
        _slopeAlpha = Math.Clamp(slopeAlpha, 0.05, 1);
    }

    public void Reset()
    {
        _cpuEma = null;
        _gpuEma = null;
        CpuSlope = 0;
        GpuSlope = 0;
    }

    /// <param name="raw">Raw sensor reading this tick.</param>
    /// <param name="dtSeconds">Seconds since the previous update.</param>
    /// <param name="lookaheadSeconds">How far ahead to project a rising temperature.</param>
    /// <param name="maxLookaheadC">Upper bound on the anticipation added, in °C.</param>
    public CoolModeReadings Update(CoolModeReadings raw, double dtSeconds, double lookaheadSeconds, int maxLookaheadC = 4)
    {
        var dt = Math.Max(0.1, dtSeconds);

        var cpu = Step(raw.CpuTemperature, ref _cpuEma, CpuSlope, dt, out var cpuSlope);
        CpuSlope = cpuSlope;
        var gpu = Step(raw.GpuTemperature, ref _gpuEma, GpuSlope, dt, out var gpuSlope);
        GpuSlope = gpuSlope;

        return raw with
        {
            CpuTemperature = Effective(raw.CpuTemperature, cpu, CpuSlope, lookaheadSeconds, maxLookaheadC),
            GpuTemperature = Effective(raw.GpuTemperature, gpu, GpuSlope, lookaheadSeconds, maxLookaheadC)
        };
    }

    private double? Step(int raw, ref double? ema, double previousSlope, double dt, out double slope)
    {
        if (raw < 0)
        {
            slope = 0;
            return ema;
        }

        if (ema is not { } last)
        {
            ema = raw;
            slope = 0;
            return ema;
        }

        var next = last + _alpha * (raw - last);
        var instantSlope = (next - last) / dt;
        slope = previousSlope + _slopeAlpha * (instantSlope - previousSlope);
        ema = next;
        return next;
    }

    private static int Effective(int raw, double? ema, double slope, double lookahead, int maxLookahead)
    {
        if (raw < 0 || ema is null || slope <= 0)
            return raw;

        // The smoothed slope says "heating"; project from the raw value (the EMA lags while rising).
        var anticipation = Math.Min(slope * Math.Max(0, lookahead), maxLookahead);
        return raw + (int)Math.Round(anticipation);
    }
}
