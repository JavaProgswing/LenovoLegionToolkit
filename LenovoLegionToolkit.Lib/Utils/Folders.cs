using System;
using System.IO;

namespace LenovoLegionToolkit.Lib.Utils;

public static class Folders
{
    public const string AppDataOverrideEnvironmentVariable = "LENOVO_LEGION_TOOLKIT_APPDATA";

    public static string Program => AppDomain.CurrentDomain.SetupInformation.ApplicationBase ?? string.Empty;

    public static string AppData
    {
        get
        {
            // Primarily for isolated tests and portable diagnostics: never let a dry run overwrite
            // the user's real settings just because it exercises persistence code.
            var overridePath = Environment.GetEnvironmentVariable(AppDataOverrideEnvironmentVariable);
            var folderPath = string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LenovoLegionToolkit")
                : Path.GetFullPath(overridePath);
            Directory.CreateDirectory(folderPath);
            return folderPath;
        }
    }

    public static string Temp
    {
        get
        {
            var appData = Path.GetTempPath();
            var folderPath = Path.Combine(appData, "LenovoLegionToolkit");
            Directory.CreateDirectory(folderPath);
            return folderPath;
        }
    }
}
