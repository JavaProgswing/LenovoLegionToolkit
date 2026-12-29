using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace LenovoLegionToolkit.Lib.Utils;

public class Log
{
    private static Log? _instance;
    public static Log Instance
    {
        get
        {
            _instance ??= new Log();
            return _instance;
        }
    }

    private readonly object _lock = new();
    private readonly string _folderPath;
    private readonly string _logPath;

    public bool IsTraceEnabled { get; set; }

    public string LogPath => _logPath;

    private Log()
    {
        _folderPath = Path.Combine(Folders.AppData, "log");
        Directory.CreateDirectory(_folderPath);
        _logPath = Path.Combine(_folderPath, $"log_{DateTime.UtcNow:yyyy_MM_dd_HH_mm_ss}.txt");
    }

    public void ErrorReport(string header, Exception ex)
    {
        // Must never throw: it runs inside the global crash handlers (a full disk used to kill the handler too).
        try
        {
            var errorReportPath = Path.Combine(_folderPath, $"error_{DateTime.UtcNow:yyyy_MM_dd_HH_mm_ss_fff}.txt");
            File.AppendAllLines(errorReportPath, [header, Serialize(ex)]);
        }
        catch
        {
            // Ignored.
        }

        Lifecycle($"{header}: {ex.GetType().Name}: {ex.Message}");
    }

    private const long LifecycleMaxBytes = 512 * 1024;

    public string LifecyclePath => Path.Combine(_folderPath, "lifecycle.log");

    /// <summary>
    /// Always-on, tiny log of start/exit/crash/session events (independent of --trace), so an app that
    /// "just closed" leaves a reason behind. Capped at 512 KB with one rotated copy. Never throws.
    /// </summary>
    public void Lifecycle(string message)
    {
        try
        {
            lock (_lock)
            {
                var path = LifecyclePath;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > LifecycleMaxBytes)
                    File.Move(path, path + ".1", true);

                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [pid {Environment.ProcessId}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Ignored.
        }
    }

    public void Trace(FormattableString message,
        Exception? ex = null,
        [CallerFilePath] string? file = null,
        [CallerLineNumber] int lineNumber = -1,
        [CallerMemberName] string? caller = null)
    {
        if (!IsTraceEnabled)
            return;

        LogInternal(_logPath, message, ex, file, lineNumber, caller);
    }

    private void LogInternal(string path,
        FormattableString message,
        Exception? ex,
        string? file,
        int lineNumber,
        string? caller)
    {
        lock (_lock)
        {
            var lines = new List<string>
            {
                $"[{DateTime.UtcNow:dd/MM/yyyy HH:mm:ss.fff}] [{Environment.CurrentManagedThreadId}] [{Path.GetFileName(file)}#{lineNumber}:{caller}] {message}"
            };
            if (ex is not null)
                lines.Add(Serialize(ex));

#if DEBUG
            foreach (var line in lines)
                Debug.WriteLine(line);
#endif

            File.AppendAllLines(path, lines);
        }
    }

    private static string Serialize(Exception ex) => new StringBuilder()
        .AppendLine("=== Exception ===")
        .AppendLine(ex.ToString())
        .AppendLine()
        .AppendLine("=== Exception demystified ===")
        .AppendLine(ex.ToStringDemystified())
        .ToString();
}
