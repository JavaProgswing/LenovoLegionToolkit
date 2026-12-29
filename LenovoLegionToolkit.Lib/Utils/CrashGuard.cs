using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace LenovoLegionToolkit.Lib.Utils;

/// <summary>
/// Decides what to do with an exception that reached a global handler. The app used to shut down on every
/// UI-thread exception, including well-known transient WPF faults raised by Windows itself during display
/// reconfiguration (refresh-rate or GPU-mode switch, sleep/resume, monitor hot-plug) or when a pen/touch
/// device is enumerated. Those made the app disappear "on its own".
/// </summary>
public static class CrashGuard
{
    /// <summary>DWM_E_COMPOSITIONDISABLED - raised by WindowChrome while DWM composition is briefly off.</summary>
    public const int DwmCompositionDisabled = unchecked((int)0x80263001);

    /// <summary>UCEERR_RENDERTHREADFAILURE - WPF render thread lost its device (GPU reset / switch).</summary>
    public const int RenderThreadFailure = unchecked((int)0x88980406);

    public static bool IsBenignUiException(Exception ex)
    {
        foreach (var e in Chain(ex))
        {
            switch (e)
            {
                // Async void handlers that were cancelled (page hidden, app stopping).
                case OperationCanceledException:
                    return true;
                case COMException com when com.HResult == DwmCompositionDisabled:
                    return true;
                // WPF's WISP pen stack (Penimc) fails on tablet/pen device arrival on some systems.
                case DllNotFoundException when Mentions(e, "Penimc", "PenThreadWorker", "Stylus"):
                    return true;
                case Win32Exception or COMException when Mentions(e, "Penimc", "PenThreadWorker", "StylusWisp", "WispLogic"):
                    return true;
                // Window chrome / DWM hiccups during display changes.
                case COMException or Win32Exception when Mentions(e, "WindowChromeWorker", "DwmExtendFrameIntoClientArea", "DwmSetWindowAttribute"):
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a crashed instance may relaunch itself: at most <paramref name="maxRestarts"/> restarts inside
    /// <paramref name="window"/>, so a crash loop ends with a visible error instead of flapping forever.
    /// </summary>
    public static bool ShouldRestart(IEnumerable<DateTime> previousRestarts, DateTime now, int maxRestarts = 3, TimeSpan? window = null)
    {
        var span = window ?? TimeSpan.FromMinutes(10);
        return previousRestarts.Count(t => t <= now && now - t < span) < maxRestarts;
    }

    /// <summary>Recoverable UI fault budget: allow a few per <paramref name="window"/> before giving up.</summary>
    public static bool WithinFaultBudget(List<DateTime> faults, DateTime now, int maxFaults = 5, TimeSpan? window = null)
    {
        var span = window ?? TimeSpan.FromMinutes(2);
        faults.RemoveAll(t => now - t >= span);
        faults.Add(now);
        return faults.Count <= maxFaults;
    }

    private static readonly string RestartHistoryPath = Path.Combine(Folders.AppData, "restart_history.txt");

    public static IReadOnlyList<DateTime> ReadRestartHistory()
    {
        try
        {
            if (!File.Exists(RestartHistoryPath))
                return [];

            return File.ReadAllLines(RestartHistoryPath)
                .Select(l => long.TryParse(l, out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null)
                .OfType<DateTime>()
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static void RecordRestart(DateTime nowUtc)
    {
        try
        {
            var keep = ReadRestartHistory().Where(t => nowUtc - t < TimeSpan.FromHours(1)).Append(nowUtc);
            File.WriteAllLines(RestartHistoryPath, keep.Select(t => t.Ticks.ToString()));
        }
        catch
        {
            // Best effort only.
        }
    }

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AggregateException agg)
            {
                foreach (var inner in agg.Flatten().InnerExceptions)
                    yield return inner;
            }
            yield return e;
        }
    }

    private static bool Mentions(Exception e, params string[] needles)
    {
        var stack = e.StackTrace ?? string.Empty;
        return needles.Any(n => stack.Contains(n, StringComparison.Ordinal) || e.Message.Contains(n, StringComparison.Ordinal));
    }
}
