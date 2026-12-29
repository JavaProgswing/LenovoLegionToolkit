using System;
using System.Collections.Generic;

namespace LenovoLegionToolkit.Lib.Controllers.Keybind;

[Flags]
public enum KeybindModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8
}

/// <summary>
/// Stored by name, so members are never removed: an unknown name would make the whole settings file unreadable.
/// Actions from the old adaptive Cool Mode live on through <see cref="KeybindActions.Current"/>.
/// </summary>
public enum KeybindAction
{
    None,
    CyclePowerMode,
    SetQuiet,
    SetBalance,
    SetPerformance,
    SetGodMode,
    ToggleCoolMode,
    ToggleOverlay,
    NextGodModePreset,
    SetCoolBalanced,
    SetCoolCpu,
    SetCoolGpu,
    SetPerformanceBalanced,
    SetPerformanceCpu,
    SetPerformanceGpu,
    CycleProfile,
    SetProfilePerformance,
    SetProfileBalanced,
    SetProfileQuiet,
    SetProfileCool,
    SetProfileBatterySaver,
    SetProfileCustom,
    PeekOverlay
}

public static class KeybindActions
{
    /// <summary>What an action does today. Bindings made for the old Cool Mode variants pick the matching profile.</summary>
    public static KeybindAction Current(KeybindAction action) => action switch
    {
        KeybindAction.SetCoolBalanced or KeybindAction.SetCoolCpu or KeybindAction.SetCoolGpu => KeybindAction.SetProfileCool,
        KeybindAction.SetPerformanceBalanced or KeybindAction.SetPerformanceCpu or KeybindAction.SetPerformanceGpu => KeybindAction.SetProfilePerformance,
        _ => action
    };

    public static string DisplayName(KeybindAction action) => Current(action) switch
    {
        KeybindAction.CycleProfile => "Next mode",
        KeybindAction.SetProfilePerformance => "Mode: Performance",
        KeybindAction.SetProfileBalanced => "Mode: Balanced",
        KeybindAction.SetProfileQuiet => "Mode: Quiet",
        KeybindAction.SetProfileCool => "Mode: Cool",
        KeybindAction.SetProfileBatterySaver => "Mode: Battery saver",
        KeybindAction.SetProfileCustom => "Mode: Custom",
        KeybindAction.ToggleCoolMode => "Cool on / off",
        KeybindAction.ToggleOverlay => "Show / hide overlay",
        KeybindAction.PeekOverlay => "Peek at overlay",
        KeybindAction.NextGodModePreset => "Next Custom preset",
        KeybindAction.CyclePowerMode => "Lenovo power mode: next",
        KeybindAction.SetQuiet => "Lenovo power mode: Quiet",
        KeybindAction.SetBalance => "Lenovo power mode: Balance",
        KeybindAction.SetPerformance => "Lenovo power mode: Performance",
        KeybindAction.SetGodMode => "Lenovo power mode: Custom",
        _ => action.ToString()
    };

    /// <summary>Actions offered in the UI, most useful first.</summary>
    public static readonly KeybindAction[] Selectable =
    [
        KeybindAction.CycleProfile,
        KeybindAction.SetProfilePerformance,
        KeybindAction.SetProfileBalanced,
        KeybindAction.SetProfileQuiet,
        KeybindAction.SetProfileCool,
        KeybindAction.SetProfileBatterySaver,
        KeybindAction.SetProfileCustom,
        KeybindAction.ToggleCoolMode,
        KeybindAction.ToggleOverlay,
        KeybindAction.PeekOverlay,
        KeybindAction.NextGodModePreset,
        KeybindAction.CyclePowerMode,
        KeybindAction.SetQuiet,
        KeybindAction.SetBalance,
        KeybindAction.SetPerformance,
        KeybindAction.SetGodMode
    ];
}

public readonly record struct Keybind(uint VirtualKey, KeybindModifiers Modifiers);

/// <summary>Serialization-friendly binding (flat fields, no struct dictionary keys).</summary>
public readonly record struct KeybindBinding(uint VirtualKey, KeybindModifiers Modifiers, KeybindAction Action)
{
    public Keybind ToKeybind() => new(VirtualKey, Modifiers);
}

/// <summary>
/// Pure helpers for the global-keybind feature. Kept separate from the keyboard
/// hook so the matching logic - including the left/right modifier handling that
/// trips up external keyboards - can be unit tested without any OS hook.
/// </summary>
public static class KeybindMatcher
{
    /// <summary>
    /// Maps a virtual-key code to the modifier it represents, collapsing the
    /// generic, left and right variants. The right-hand modifiers (e.g.
    /// VK_RCONTROL 0xA3, VK_RMENU 0xA5) arrive as EXTENDED keys from external
    /// keyboards; mapping all variants keeps modifier tracking correct there.
    /// </summary>
    public static KeybindModifiers ToModifier(uint virtualKey) => virtualKey switch
    {
        0x11 or 0xA2 or 0xA3 => KeybindModifiers.Ctrl,  // VK_CONTROL / L / R
        0x12 or 0xA4 or 0xA5 => KeybindModifiers.Alt,   // VK_MENU / L / R
        0x10 or 0xA0 or 0xA1 => KeybindModifiers.Shift, // VK_SHIFT / L / R
        0x5B or 0x5C => KeybindModifiers.Win,           // VK_LWIN / VK_RWIN
        _ => KeybindModifiers.None
    };

    /// <summary>
    /// A bound key no longer reaches other apps, so a key that is needed for typing or navigating must be combined
    /// with Ctrl, Alt or Win. Function, media, Pause and Scroll Lock keys may be used alone.
    /// </summary>
    public static bool CanBind(uint virtualKey, KeybindModifiers modifiers) =>
        (modifiers & (KeybindModifiers.Ctrl | KeybindModifiers.Alt | KeybindModifiers.Win)) != 0
        || virtualKey is >= 0x70 and <= 0x87 or >= 0xA6 and <= 0xB7 or 0x13 or 0x91;

    public static bool IsModifier(uint virtualKey) => ToModifier(virtualKey) != KeybindModifiers.None;

    /// <summary>
    /// Returns the action bound to (virtualKey, modifiers), or
    /// <see cref="KeybindAction.None"/> if nothing matches. Modifier match is exact
    /// so Ctrl+M and Ctrl+Shift+M are distinct bindings.
    /// </summary>
    public static KeybindAction Match(
        IReadOnlyDictionary<Keybind, KeybindAction> bindings,
        uint virtualKey,
        KeybindModifiers modifiers)
    {
        if (IsModifier(virtualKey))
            return KeybindAction.None;

        return bindings.TryGetValue(new Keybind(virtualKey, modifiers), out var action)
            ? action
            : KeybindAction.None;
    }
}
