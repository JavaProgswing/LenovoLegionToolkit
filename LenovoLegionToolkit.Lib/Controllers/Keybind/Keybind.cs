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
    SetProfileCustom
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
