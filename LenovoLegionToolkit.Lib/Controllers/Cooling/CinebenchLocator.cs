using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Best-effort discovery of a Cinebench.exe to use as the characterization load. Cinebench ships as a
/// portable zip (no installer/registry entry), so this checks, in order: a running Cinebench process,
/// then common extract locations (Downloads / Desktop / Program Files), one folder deep.
/// </summary>
public static class CinebenchLocator
{
    public static string? Detect()
    {
        return FromRunningProcess() ?? FromKnownRoots();
    }

    private static string? FromRunningProcess()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("Cinebench"))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        return path;
                }
                catch { /* access denied / bitness mismatch - skip */ }
                finally { p.Dispose(); }
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static string? FromKnownRoots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>
        {
            Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(profile, "Desktop"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            profile
        };

        foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)).Distinct())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;

                // Directly under the root.
                var direct = Path.Combine(root, "Cinebench.exe");
                if (File.Exists(direct))
                    return direct;

                // One folder deep, in any "Cinebench*" directory (e.g. Cinebench2026_win_x86_64).
                foreach (var dir in Directory.EnumerateDirectories(root, "Cinebench*"))
                {
                    var exe = Path.Combine(dir, "Cinebench.exe");
                    if (File.Exists(exe))
                        return exe;
                }
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Cinebench scan failed for {root}.", ex);
            }
        }

        return null;
    }
}
