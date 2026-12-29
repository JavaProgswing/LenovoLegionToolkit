namespace LenovoLegionToolkit.Lib.Macro.Utils;

/// <summary>
/// Decodes the <c>flags</c> field of <c>KBDLLHOOKSTRUCT</c> (the LLKHF_* bits).
///
/// Fixes external-keyboard handling: the original macro hook used a raw
/// <c>flags == 0</c> check, which rejected any key that had the EXTENDED bit
/// set. Many external keyboards (e.g. the Aula F75) deliver their keys with
/// the EXTENDED flag set, so those keys never matched while the built-in
/// laptop keyboard (flags == 0) worked. Masking the individual bits instead of
/// comparing the whole field to zero keeps the original intent (act only on a
/// non-injected key-down) while accepting extended keys.
/// </summary>
public static class KeyboardHookFlags
{
    public const uint LLKHF_EXTENDED = 0x01;
    public const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    public const uint LLKHF_INJECTED = 0x10;
    public const uint LLKHF_ALTDOWN = 0x20;
    public const uint LLKHF_UP = 0x80;

    public static bool IsKeyUp(uint flags) => (flags & LLKHF_UP) != 0;

    public static bool IsInjected(uint flags) => (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;

    public static bool IsExtended(uint flags) => (flags & LLKHF_EXTENDED) != 0;

    public static bool IsAltDown(uint flags) => (flags & LLKHF_ALTDOWN) != 0;

    /// <summary>
    /// True for a physical key-down event the app should act on: not a key-up
    /// and not synthetically injected. Extended keys (external keyboards) are
    /// accepted - this is the behavior the old <c>flags == 0</c> check dropped.
    /// </summary>
    public static bool IsActionableKeyDown(uint flags) => !IsKeyUp(flags) && !IsInjected(flags);
}
