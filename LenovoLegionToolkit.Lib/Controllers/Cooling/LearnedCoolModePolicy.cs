using System;
using System.IO;
using LenovoLegionToolkit.Lib.Utils;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// A tiny linear residual model: for each actuator it predicts a delta from the canonical
/// feature vector. Trained offline (see <c>tools/train_cool_model.py</c>) and exported as JSON.
/// Each weight array has <see cref="CoolModeMath.FeatureCount"/> entries.
/// </summary>
public sealed class CoolModeModel
{
    public double[] FanWeights { get; set; } = new double[CoolModeMath.FeatureCount];
    public double[] CpuWeights { get; set; } = new double[CoolModeMath.FeatureCount];
    public double[] GpuWeights { get; set; } = new double[CoolModeMath.FeatureCount];

    public bool IsValid =>
        FanWeights.Length == CoolModeMath.FeatureCount &&
        CpuWeights.Length == CoolModeMath.FeatureCount &&
        GpuWeights.Length == CoolModeMath.FeatureCount &&
        Array.TrueForAll(FanWeights, double.IsFinite) &&
        Array.TrueForAll(CpuWeights, double.IsFinite) &&
        Array.TrueForAll(GpuWeights, double.IsFinite);

    public (int fanDelta, int cpuDelta, int gpuDelta) PredictDeltas(double[] features) => (
        (int)Math.Round(CoolModeMath.Dot(FanWeights, features)),
        (int)Math.Round(CoolModeMath.Dot(CpuWeights, features)),
        (int)Math.Round(CoolModeMath.Dot(GpuWeights, features)));
}

/// <summary>
/// Learned cool-mode policy. Behavior:
/// - No model on disk (or invalid) -> delegates entirely to the heuristic fallback.
/// - Hottest die at/above critical -> defers to the heuristic so the emergency branch always wins.
/// - Otherwise predicts actuator deltas and runs them through the SAME <see cref="CoolModeMath.Clamp"/>
///   safety envelope as the heuristic.
///
/// This is the seam from the design doc: drop a trained <c>cool_model.json</c> into AppData and the
/// app uses it automatically; remove it and it falls back to the heuristic.
/// </summary>
public sealed class LearnedCoolModePolicy : ICoolModePolicy
{
    public static string DefaultModelPath => Path.Combine(Folders.AppData, "cool_model.json");

    private readonly HeuristicCoolModePolicy _fallback;
    private readonly string _modelPath;

    private CoolModeModel? _model;

    public bool HasModel => _model is not null;

    public LearnedCoolModePolicy(HeuristicCoolModePolicy fallback) : this(fallback, DefaultModelPath) { }

    public LearnedCoolModePolicy(HeuristicCoolModePolicy fallback, string modelPath)
    {
        _fallback = fallback;
        _modelPath = modelPath;
        Reload();
    }

    public void Reload()
    {
        try
        {
            if (!File.Exists(_modelPath))
            {
                _model = null;
                return;
            }

            var model = JsonConvert.DeserializeObject<CoolModeModel>(File.ReadAllText(_modelPath));
            _model = model is { IsValid: true } ? model : null;

            if (_model is null && Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool-mode model missing or invalid - using heuristic fallback.");
        }
        catch (Exception ex)
        {
            _model = null;
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to load cool-mode model - using heuristic fallback.", ex);
        }
    }

    public CoolModeActuators Decide(CoolModeReadings readings, CoolModeActuators current, CoolModeConfig config)
    {
        if (_model is not { } model)
            return _fallback.Decide(readings, current, config);

        // Safety: emergencies always go through the heuristic's hard-defensive branch.
        var hottest = Math.Max(readings.CpuTemperature, readings.GpuTemperature);
        if (hottest >= config.CriticalTemperature)
            return _fallback.Decide(readings, current, config);

        var features = CoolModeMath.Features(readings, current);
        var (fanDelta, cpuDelta, gpuDelta) = model.PredictDeltas(features);

        var next = new CoolModeActuators(
            current.FanLevel + fanDelta,
            current.CpuPowerLimitPercent + cpuDelta,
            current.GpuPowerLimitPercent + gpuDelta);

        return CoolModeMath.ApplyAdaptivePowerCeilings(readings, CoolModeMath.Clamp(next, config), config);
    }
}
