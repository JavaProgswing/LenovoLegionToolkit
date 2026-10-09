using System;
using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// One characterization observation: the actuator state held to steady state and the
/// die temperatures (and throttle flags) observed there. Throttling is detected by the
/// characterizer when a die's core clock sits well below its max while utilization is high.
/// </summary>
public readonly record struct ThermalSample(
    int CpuPowerPercent,
    int GpuPowerPercent,
    int FanLevel,
    int CpuUtilization,
    int GpuUtilization,
    int CpuTemperature,
    int GpuTemperature,
    bool CpuThrottling,
    bool GpuThrottling);

/// <summary>
/// The machine's learned thermal curve. For each die the steady-state temperature is modeled
/// as a plane over (power%, fanLevel, util%):
/// <c>T = c0 + c1*power + c2*fan + c3*util</c>, fitted by least squares from characterization
/// samples. From that plane the controller can predict where temperature "balances out", and
/// invert it to find the highest power (or lowest fan) that holds a target - i.e. act to keep
/// the die just under its learned throttle temperature instead of reacting after the fact.
///
/// Pure and JSON-serializable: trained on-device by the characterizer or offline, persisted as
/// <c>thermal_profile.json</c>, and consumed by <see cref="ThermalAwareCoolModePolicy"/>.
/// </summary>
public sealed class ThermalModel
{
    /// <summary>[bias, power%, fanLevel, util%].</summary>
    public const int FeatureCount = 4;

    public const int DefaultThrottleTemperatureC = 95;
    public const int DefaultAmbientC = 22;
    public const int MinSamplesToFit = 6;

    public double[] CpuTempCoeffs { get; set; } = [];
    public double[] GpuTempCoeffs { get; set; } = [];

    /// <summary>Lowest temperature at which the CPU was observed to throttle (clock collapse).</summary>
    public int CpuThrottleTemperature { get; set; } = DefaultThrottleTemperatureC;
    public int GpuThrottleTemperature { get; set; } = DefaultThrottleTemperatureC;

    public int AmbientTemperature { get; set; } = DefaultAmbientC;
    public int SampleCount { get; set; }

    /// <summary>
    /// A model is usable only if both planes are present, fitted from enough samples, and
    /// physically sane (temperature rises with power). Otherwise the policy falls back to the heuristic.
    /// </summary>
    public bool IsValid =>
        IsSanePlane(CpuTempCoeffs) &&
        IsSanePlane(GpuTempCoeffs) &&
        SampleCount >= MinSamplesToFit;

    private static bool IsSanePlane(double[] c) =>
        c.Length == FeatureCount &&
        c.All(double.IsFinite) &&
        c[1] is > 0.001 and < 2.0 &&     // more available power must make the die hotter
        c[2] is < -0.001 and > -20.0;   // more fan must measurably cool it

    public double PredictCpuTemperature(double powerPercent, double fanLevel, double util) =>
        Plane(CpuTempCoeffs, powerPercent, fanLevel, util);

    public double PredictGpuTemperature(double powerPercent, double fanLevel, double util) =>
        Plane(GpuTempCoeffs, powerPercent, fanLevel, util);

    public bool CpuWillThrottle(double powerPercent, double fanLevel, double util) =>
        PredictCpuTemperature(powerPercent, fanLevel, util) >= CpuThrottleTemperature;

    public bool GpuWillThrottle(double powerPercent, double fanLevel, double util) =>
        PredictGpuTemperature(powerPercent, fanLevel, util) >= GpuThrottleTemperature;

    /// <summary>Highest CPU power% whose predicted steady temperature stays at/below <paramref name="targetTemp"/>.</summary>
    public int MaxCpuPowerPercentForTarget(int targetTemp, int fanLevel, int util) =>
        InvertPower(CpuTempCoeffs, targetTemp, fanLevel, util);

    public int MaxGpuPowerPercentForTarget(int targetTemp, int fanLevel, int util) =>
        InvertPower(GpuTempCoeffs, targetTemp, fanLevel, util);

    /// <summary>Lowest fan level whose predicted steady temperature stays at/below <paramref name="targetTemp"/>.</summary>
    public int MinCpuFanLevelForTarget(int targetTemp, int powerPercent, int util, int minFan, int maxFan) =>
        InvertFan(CpuTempCoeffs, targetTemp, powerPercent, util, minFan, maxFan);

    public int MinGpuFanLevelForTarget(int targetTemp, int powerPercent, int util, int minFan, int maxFan) =>
        InvertFan(GpuTempCoeffs, targetTemp, powerPercent, util, minFan, maxFan);

    private static double Plane(double[] c, double power, double fan, double util) =>
        c.Length == FeatureCount ? c[0] + c[1] * power + c[2] * fan + c[3] * util : double.NaN;

    // power = (target - c0 - c2*fan - c3*util) / c1, valid only if c1 > 0.
    private static int InvertPower(double[] c, int target, int fan, int util)
    {
        if (c.Length != FeatureCount || c[1] <= 1e-6)
            return 100; // can't reason about power -> don't constrain it here.
        var power = (target - c[0] - c[2] * fan - c[3] * util) / c[1];
        return (int)Math.Clamp(Math.Floor(power), 0, 100);
    }

    // fan = (target - c0 - c1*power - c3*util) / c2, valid only if c2 < 0 (more fan -> cooler).
    private static int InvertFan(double[] c, int target, int power, int util, int minFan, int maxFan)
    {
        if (c.Length != FeatureCount || c[2] >= -1e-6)
            return maxFan; // fan has no learned cooling effect -> be safe, ask for max.
        var fan = (target - c[0] - c[1] * power - c[3] * util) / c[2];
        return (int)Math.Clamp(Math.Ceiling(fan), minFan, maxFan);
    }

    /// <summary>
    /// Fit a model from characterization samples. Each die's temperature plane is a least-squares
    /// fit; the throttle temperature is the coolest temperature at which that die was seen
    /// throttling (falling back to a safe default); ambient is the coolest temperature observed.
    /// Returns a model with empty coeffs (=> <see cref="IsValid"/> false) if it cannot fit.
    /// </summary>
    public static ThermalModel Fit(IReadOnlyList<ThermalSample> samples)
    {
        var model = new ThermalModel { SampleCount = samples.Count };
        if (samples.Count < MinSamplesToFit)
            return model;

        model.CpuTempCoeffs = FitPlane(samples, s => (s.CpuPowerPercent, s.FanLevel, s.CpuUtilization, s.CpuTemperature)) ?? [];
        model.GpuTempCoeffs = FitPlane(samples, s => (s.GpuPowerPercent, s.FanLevel, s.GpuUtilization, s.GpuTemperature)) ?? [];

        var cpuThrottle = samples.Where(s => s.CpuThrottling).Select(s => s.CpuTemperature).ToList();
        var gpuThrottle = samples.Where(s => s.GpuThrottling).Select(s => s.GpuTemperature).ToList();
        model.CpuThrottleTemperature = cpuThrottle.Count > 0 ? cpuThrottle.Min() : DefaultThrottleTemperatureC;
        model.GpuThrottleTemperature = gpuThrottle.Count > 0 ? gpuThrottle.Min() : DefaultThrottleTemperatureC;

        var temps = samples.SelectMany(s => new[] { s.CpuTemperature, s.GpuTemperature }).Where(t => t > 0).ToList();
        model.AmbientTemperature = temps.Count > 0 ? Math.Min(DefaultAmbientC, temps.Min()) : DefaultAmbientC;

        return model;
    }

    private static double[]? FitPlane(
        IReadOnlyList<ThermalSample> samples,
        Func<ThermalSample, (int power, int fan, int util, int temp)> select)
    {
        var rows = new List<double[]>(samples.Count);
        var ys = new List<double>(samples.Count);
        foreach (var s in samples)
        {
            var (power, fan, util, temp) = select(s);
            if (temp <= 0)
                continue; // skip invalid sensor reads
            rows.Add([1.0, power, fan, util]);
            ys.Add(temp);
        }

        return rows.Count >= MinSamplesToFit ? LeastSquares.Solve(rows, ys, FeatureCount) : null;
    }
}

/// <summary>Tiny ordinary-least-squares solver (normal equations + Gaussian elimination). No deps.</summary>
internal static class LeastSquares
{
    /// <summary>Solve argmin_w ||Xw - y||^2 for an n-feature design matrix. Returns null if singular.</summary>
    public static double[]? Solve(IReadOnlyList<double[]> x, IReadOnlyList<double> y, int n)
    {
        // Normal equations: (XtX) w = Xt y
        var ata = new double[n, n];
        var atb = new double[n];

        for (var r = 0; r < x.Count; r++)
        {
            var row = x[r];
            var yr = y[r];
            for (var i = 0; i < n; i++)
            {
                atb[i] += row[i] * yr;
                for (var j = 0; j < n; j++)
                    ata[i, j] += row[i] * row[j];
            }
        }

        return GaussianSolve(ata, atb, n);
    }

    private static double[]? GaussianSolve(double[,] a, double[] b, int n)
    {
        for (var col = 0; col < n; col++)
        {
            // Partial pivot.
            var pivot = col;
            for (var r = col + 1; r < n; r++)
                if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col]))
                    pivot = r;

            if (Math.Abs(a[pivot, col]) < 1e-12)
                return null; // singular / rank-deficient

            if (pivot != col)
            {
                for (var c = 0; c < n; c++)
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }

            for (var r = 0; r < n; r++)
            {
                if (r == col)
                    continue;
                var factor = a[r, col] / a[col, col];
                for (var c = col; c < n; c++)
                    a[r, c] -= factor * a[col, c];
                b[r] -= factor * b[col];
            }
        }

        var w = new double[n];
        for (var i = 0; i < n; i++)
            w[i] = b[i] / a[i, i];
        return w;
    }
}
