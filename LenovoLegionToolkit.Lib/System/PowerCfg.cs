using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.System;

/// <summary>
/// Thin wrapper over <c>powercfg</c> for the few processor / energy-saver values the power profiles
/// touch. Works on the active scheme only. Values are plain power-setting indexes (no firmware writes).
/// </summary>
public static partial class PowerCfg
{
    public const string SubProcessor = "SUB_PROCESSOR";
    public const string PerfBoostMode = "PERFBOOSTMODE";
    public const string SubEnergySaver = "SUB_ENERGYSAVER";
    public const string EnergySaverBatteryThreshold = "ESBATTTHRESHOLD";

    /// <summary>Boost mode values: 0 = disabled, 2 = aggressive (Windows default on most plans).</summary>
    public const int BoostDisabled = 0;
    public const int BoostAggressive = 2;

    public static async Task<(int Ac, int Dc)?> QueryAsync(string subgroup, string setting)
    {
        try
        {
            var (exitCode, output) = await CMD.RunAsync("powercfg", $"/qh SCHEME_CURRENT {subgroup} {setting}").ConfigureAwait(false);
            return exitCode == 0 ? ParseCurrentIndexes(output) : null;
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"powercfg query failed. [subgroup={subgroup}, setting={setting}]", ex);
            return null;
        }
    }

    public static async Task<bool> SetAsync(string subgroup, string setting, int? ac, int? dc)
    {
        try
        {
            var ok = true;
            if (ac is { } acValue)
                ok &= (await CMD.RunAsync("powercfg", $"/setacvalueindex SCHEME_CURRENT {subgroup} {setting} {acValue}").ConfigureAwait(false)).Item1 == 0;
            if (dc is { } dcValue)
                ok &= (await CMD.RunAsync("powercfg", $"/setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dcValue}").ConfigureAwait(false)).Item1 == 0;

            var (exitCode, _) = await CMD.RunAsync("powercfg", "/setactive SCHEME_CURRENT").ConfigureAwait(false);
            return ok && exitCode == 0;
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"powercfg set failed. [subgroup={subgroup}, setting={setting}, ac={ac}, dc={dc}]", ex);
            return false;
        }
    }

    /// <summary>
    /// powercfg /qh prints the current AC and DC indexes as the last two hex numbers. Matching on the
    /// numbers rather than the English labels keeps this working on localized Windows.
    /// </summary>
    public static (int Ac, int Dc)? ParseCurrentIndexes(string output)
    {
        var matches = HexRegex().Matches(output);
        if (matches.Count < 2)
            return null;

        var ac = int.Parse(matches[^2].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var dc = int.Parse(matches[^1].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (ac, dc);
    }

    [GeneratedRegex("0x([0-9a-fA-F]{1,8})")]
    private static partial Regex HexRegex();
}
