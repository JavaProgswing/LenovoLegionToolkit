using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LenovoLegionToolkit.Lib.Utils;

public enum PreviousExitKind
{
    /// <summary>No previous run recorded.</summary>
    None,

    /// <summary>Closed on request (tray/window close, Windows sign-out or shutdown).</summary>
    Clean,

    /// <summary>An unhandled exception ended it (an error report exists).</summary>
    Crashed,

    /// <summary>It stopped without recording an exit: killed, power loss, blue screen, or battery ran out.</summary>
    Unexpected
}

public sealed record PreviousExit(PreviousExitKind Kind, DateTime? StartedAt, DateTime? EndedAt, string Detail)
{
    public static readonly PreviousExit Nothing = new(PreviousExitKind.None, null, null, string.Empty);

    public bool WasUnexpected => Kind is PreviousExitKind.Crashed or PreviousExitKind.Unexpected;

    public string Describe() => Kind switch
    {
        PreviousExitKind.None => "No previous run recorded yet.",
        PreviousExitKind.Clean => $"Last run ended normally{At()}{(string.IsNullOrEmpty(Detail) ? "." : $" ({Detail}).")}",
        PreviousExitKind.Crashed => $"Last run crashed{At()}: {Detail}",
        _ => $"Last run stopped without closing{At()}. {Detail}"
    };

    private string At() => EndedAt is { } t ? $" at {t:g}" : string.Empty;
}

/// <summary>Reads lifecycle.log (written by <see cref="Log.Lifecycle"/>) and explains how the previous run ended.</summary>
public static partial class LifecycleReport
{
    public static PreviousExit AnalyzeFile(string path)
    {
        try
        {
            return File.Exists(path) ? Analyze(File.ReadAllLines(path)) : PreviousExit.Nothing;
        }
        catch
        {
            return PreviousExit.Nothing;
        }
    }

    public static PreviousExit Analyze(IReadOnlyList<string> lines)
    {
        var entries = lines.Select(Parse).OfType<Entry>().ToList();

        // Group into runs by pid, in order of appearance. A short-lived instance that only handed over to an
        // already running one says nothing about how the real instance ended, so skip those.
        var runs = new List<List<Entry>>();
        var byPid = new Dictionary<int, List<Entry>>();
        foreach (var e in entries)
        {
            if (e.Message.StartsWith("Start ", StringComparison.Ordinal) || !byPid.ContainsKey(e.Pid))
            {
                var run = new List<Entry>();
                runs.Add(run);
                byPid[e.Pid] = run;
            }
            byPid[e.Pid].Add(e);
        }

        var last = runs.LastOrDefault(r => r.Any(e => e.Message.StartsWith("Start ", StringComparison.Ordinal))
                                           && !r.Any(e => e.Message.StartsWith("Another instance is running", StringComparison.Ordinal)));
        if (last is null)
            return PreviousExit.Nothing;

        var started = last[0].Time;
        var ended = last[^1].Time;

        var crash = last.LastOrDefault(e => e.Message.StartsWith("AppDomain_UnhandledException", StringComparison.Ordinal)
                                            || e.Message.StartsWith("Application_DispatcherUnhandledException", StringComparison.Ordinal));
        var exit = last.LastOrDefault(e => e.Message.StartsWith("Exit (code", StringComparison.Ordinal));

        if (crash is not null && (exit is null || ExitCode(exit.Message) != 0))
        {
            var detail = crash.Message[(crash.Message.IndexOf(':') + 1)..].Trim();
            if (last.Any(e => e.Message.StartsWith("Crashed - relaunched", StringComparison.Ordinal)))
                detail += " (restarted automatically)";
            return new PreviousExit(PreviousExitKind.Crashed, started, crash.Time, detail);
        }

        if (exit is not null)
        {
            var reason = last.LastOrDefault(e => e.Message.StartsWith("Shutdown requested by", StringComparison.Ordinal))?.Message
                         ?? last.LastOrDefault(e => e.Message.StartsWith("Windows session ending", StringComparison.Ordinal))?.Message
                         ?? string.Empty;
            reason = Friendly(reason.Replace("Shutdown requested by ", string.Empty).TrimEnd('.'));
            var code = ExitCode(exit.Message);
            return code is 0 or null
                ? new PreviousExit(PreviousExitKind.Clean, started, exit.Time, reason)
                : new PreviousExit(PreviousExitKind.Crashed, started, exit.Time, $"exit code {code}");
        }

        if (last.Any(e => e.Message.StartsWith("Windows session ending", StringComparison.Ordinal)))
            return new PreviousExit(PreviousExitKind.Clean, started, ended, "Windows signed out or shut down");

        if (last.Any(e => e.Message.StartsWith("Restart requested by user", StringComparison.Ordinal)))
            return new PreviousExit(PreviousExitKind.Clean, started, ended, "restarted by you");

        var hint = last[^1].Message.StartsWith("Power: Suspend", StringComparison.Ordinal)
            ? "The laptop went to sleep and did not resume this run (battery ran out or a hard reset)."
            : "Something ended the process from outside (Task Manager, another tool, power loss or a system crash).";
        return new PreviousExit(PreviousExitKind.Unexpected, started, ended, hint);
    }

    /// <summary>Turn "File.Member" shutdown sources into words.</summary>
    public static string Friendly(string source) => source switch
    {
        _ when source.Contains("MainWindow_Closing", StringComparison.Ordinal) => "closed with the window's close button",
        _ when source.Contains("TrayHelper", StringComparison.Ordinal) => "closed from the tray menu",
        _ when source.Contains("RestartAppAsync", StringComparison.Ordinal) => "restarted by you",
        _ when source.Contains("UpdateWindow", StringComparison.Ordinal) => "closed to install an update",
        _ when source.Contains("UiSnapshot", StringComparison.Ordinal) => "diagnostics snapshot",
        _ when source.StartsWith("Windows session ending", StringComparison.Ordinal) => "Windows signed out or shut down",
        _ => source
    };

    private static int? ExitCode(string message)
    {
        var m = ExitCodeRegex().Match(message);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    private static Entry? Parse(string line)
    {
        var m = LineRegex().Match(line);
        if (!m.Success)
            return null;

        if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;

        return new Entry(time, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Value);
    }

    private sealed record Entry(DateTime Time, int Pid, string Message);

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[pid (\d+)\] (.*)$")]
    private static partial Regex LineRegex();

    [GeneratedRegex(@"Exit \(code (-?\d+)\)")]
    private static partial Regex ExitCodeRegex();
}
