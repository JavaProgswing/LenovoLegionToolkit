using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

public enum CharacterizationLoadTarget
{
    Cpu,
    Gpu
}

/// <summary>
/// A sustained workload used while characterizing thermals. Pluggable so the characterizer does not
/// care whether the load comes from Cinebench, a built-in stressor, or the user running their own game.
/// </summary>
public interface ICharacterizationLoad
{
    /// <summary>True if this load can actually generate work right now (e.g. the benchmark exists).</summary>
    bool IsAvailable { get; }

    /// <summary>Most recent benchmark score (pts) if the load reports one; null otherwise. Best-effort.</summary>
    int? LastScore { get; }

    Task StartAsync(CharacterizationLoadTarget target, CancellationToken token);
    Task StopAsync();
}

/// <summary>No-op load: characterization relies on the user running their own sustained load.</summary>
public sealed class NoCharacterizationLoad : ICharacterizationLoad
{
    public bool IsAvailable => false;
    public int? LastScore => null;
    public Task StartAsync(CharacterizationLoadTarget target, CancellationToken token) => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
}

/// <summary>
/// Drives Cinebench 2024/2026 headless as the characterization load. CPU passes run the multi-core CPU
/// test; GPU passes run the Redshift GPU test. The benchmark is kept alive (relaunched if it finishes)
/// for the whole pass and killed on stop, so the load is continuous regardless of the benchmark's own
/// duration handling.
/// </summary>
public sealed class CinebenchLoad : ICharacterizationLoad
{
    private readonly string? _exePath;

    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAlive;
    private Process? _process;
    private volatile int _lastScore;

    public CinebenchLoad(string? exePath) =>
        _exePath = string.IsNullOrWhiteSpace(exePath) ? CinebenchLocator.Detect() : exePath;

    /// <summary>The resolved Cinebench path (explicit or auto-detected), or null if none was found.</summary>
    public string? ResolvedPath => _exePath;

    public bool IsAvailable => !string.IsNullOrWhiteSpace(_exePath) && File.Exists(_exePath);

    public int? LastScore => _lastScore > 0 ? _lastScore : null;

    public Task StartAsync(CharacterizationLoadTarget target, CancellationToken token)
    {
        if (!IsAvailable)
            return Task.CompletedTask;

        _lastScore = 0;
        _keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = _keepAliveCts.Token;
        var args = BuildArgs(target);

        _keepAlive = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = _exePath!,
                        Arguments = args,
                        WorkingDirectory = Path.GetDirectoryName(_exePath!),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true
                    };

                    _process = Process.Start(psi);
                    if (_process is null)
                        break;

                    _process.OutputDataReceived += OnOutputLine;
                    _process.BeginOutputReadLine();

                    await _process.WaitForExitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (Log.Instance.IsTraceEnabled)
                        Log.Instance.Trace($"Cinebench load failed to (re)start.", ex);
                    break;
                }
            }
        }, ct);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        try { _keepAliveCts?.Cancel(); } catch { /* ignore */ }

        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch { /* best effort */ }

        if (_keepAlive is not null)
        {
            try { await _keepAlive.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _keepAlive = null;
        _keepAliveCts?.Dispose();
        _keepAliveCts = null;
        _process?.Dispose();
        _process = null;
    }

    // Keep one invocation busy for the entire pass (we kill it at pass end). A short minimum duration
    // would let Cinebench finish mid-sweep and the keep-alive would relaunch it, re-running warm-up/scene
    // init with the die briefly idle - which contaminates whatever point was settling. A long minimum
    // duration avoids those mid-pass gaps; the keep-alive then only matters if it actually crashes.
    private const int ContinuousMinimumDurationSeconds = 86400;

    // Cinebench prints a results line containing the score and "pts" (e.g. "CPU (Multi Core)  1234 pts").
    // Best-effort: take the largest integer on any line mentioning pts/score. Wrong/absent => score stays null.
    private void OnOutputLine(object sender, DataReceivedEventArgs e)
    {
        var line = e.Data;
        if (string.IsNullOrWhiteSpace(line))
            return;
        if (line.IndexOf("pts", StringComparison.OrdinalIgnoreCase) < 0 &&
            line.IndexOf("score", StringComparison.OrdinalIgnoreCase) < 0)
            return;

        foreach (Match m in Regex.Matches(line, @"\d{2,7}"))
            if (int.TryParse(m.Value, out var value) && value > _lastScore)
                _lastScore = value;
    }

    // CPU can run headless. Cinebench 2026's GPU test needs the UI/render stack initialized on some systems.
    // The long minimum duration keeps asingle invocation busy, and the keep-alive relaunches it if it finishes before the pass is done.
    private static string BuildArgs(CharacterizationLoadTarget target) => target switch
    {
        CharacterizationLoadTarget.Gpu => $"g_cinebenchGPUTest=true g_cinebenchMinimumTestDuration={ContinuousMinimumDurationSeconds} g_acceptLicense=true",
        _ => $"g_cinebenchCpuXTest=true g_cinebenchMinimumTestDuration={ContinuousMinimumDurationSeconds} g_acceptLicense=true"
    };
}
