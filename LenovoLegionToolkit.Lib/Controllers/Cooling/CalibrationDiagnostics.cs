using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Explains, in plain language, why a characterization sweep could not produce a usable thermal model.
/// The dominant real-world cause is a machine that does not honor GodMode Custom power/fan writes (or a
/// cooler pinned at its thermal limit): the actuators are written but the temperature does not move, so
/// the fitted plane is flat / non-physical and <see cref="ThermalModel.IsValid"/> rejects it. Pure, so it
/// is unit tested against real flat captures.
/// </summary>
public static class CalibrationDiagnostics
{
    public const int LoadedUtilization = 30;

    /// <summary>Minimum temperature span across the sweep for a die to count as responsive to the actuators.</summary>
    public const int MinResponseC = 3;

    /// <summary>Returns a human-readable reason the samples can't yield a valid model, or null if they look fittable.</summary>
    public static string? Explain(IReadOnlyList<ThermalSample> samples)
    {
        if (samples.Count < ThermalModel.MinSamplesToFit)
            return $"Only {samples.Count} usable points were captured (need {ThermalModel.MinSamplesToFit}+). " +
                   "Let the run finish without interrupting it.";

        var cpu = Analyze(samples, cpu: true);
        var gpu = Analyze(samples, cpu: false);

        if (!cpu.Responsive && !gpu.Responsive)
            return $"Power and fan changes barely moved temperature (CPU Δ{cpu.Span}°C, GPU Δ{gpu.Span}°C across the whole sweep)" +
                   $"{(cpu.Pinned || gpu.Pinned ? ", with the chips sitting near their thermal limit" : "")}. " +
                   "This machine likely doesn't honor GodMode Custom power/fan writes (common on LOQ), or both chips stayed at their thermal limit. " +
                   "The proactive profile can't be learned here - Cool Mode's reactive heuristic still works.";

        if (!cpu.Responsive)
            return $"CPU temperature barely moved across the sweep (Δ{cpu.Span}°C){(cpu.Pinned ? ", pinned at its thermal limit" : "")}. " +
                   "CPU power/fan writes may be ignored on this machine, or its configurable CPU power range is too narrow.";

        if (!gpu.Responsive)
            return $"GPU temperature barely moved across the sweep (Δ{gpu.Span}°C){(gpu.Pinned ? ", pinned at its thermal limit" : "")}. " +
                   "GPU power writes may be ignored on this machine, or its configurable GPU power range is too narrow.";

        return null; // both dies responded - any invalidity is for some other reason.
    }

    private readonly record struct Die(int Span, bool Responsive, bool Pinned);

    private static Die Analyze(IReadOnlyList<ThermalSample> samples, bool cpu)
    {
        var temps = samples
            .Where(s => (cpu ? s.CpuUtilization : s.GpuUtilization) >= LoadedUtilization)
            .Select(s => cpu ? s.CpuTemperature : s.GpuTemperature)
            .Where(t => t > 0)
            .ToList();

        if (temps.Count < 2)
            return new Die(0, false, false);

        var span = temps.Max() - temps.Min();
        var throttled = samples.Count(s => cpu ? s.CpuThrottling : s.GpuThrottling);
        var pinned = temps.Min() >= 90 || throttled >= temps.Count;
        return new Die(span, span >= MinResponseC, pinned);
    }
}
