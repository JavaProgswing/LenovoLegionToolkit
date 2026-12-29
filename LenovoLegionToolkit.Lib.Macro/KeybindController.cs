using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Macro.Utils;
using LenovoLegionToolkit.Lib.Settings;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace LenovoLegionToolkit.Lib.Macro;

/// <summary>
/// Global custom-keybind handler. Uses the same low-level keyboard hook as the macro system but
/// works with arbitrary keys + modifiers (not just the numpad), so it works on external keyboards
/// such as the Aula F75 - extended-flag keys are accepted via <see cref="KeyboardHookFlags"/>.
///
/// The controller is feature-agnostic: it raises <see cref="ActionTriggered"/> and the app layer
/// maps the action onto profile switching, overlay toggling, etc. Matching itself is
/// the pure, unit-tested <see cref="KeybindMatcher"/>.
/// </summary>
public class KeybindController
{
    public class ActionTriggeredEventArgs : EventArgs
    {
        public KeybindAction Action { get; init; }
    }

    private readonly HOOKPROC _kbProc;
    private readonly KeybindSettings _settings;

    private HHOOK _kbHook;
    private uint _heldKey;
    private Dictionary<Keybind, KeybindAction> _bindings = new();

    public event EventHandler<ActionTriggeredEventArgs>? ActionTriggered;

    public bool IsEnabled => _settings.Store.IsEnabled;

    /// <summary>True while the keyboard hook is installed; every key press on the system then waits for this process.</summary>
    public bool IsRunning => _kbHook != default;

    public KeybindController(KeybindSettings settings)
    {
        _settings = settings;
        _kbProc = LowLevelKeyboardProc;
        RebuildBindings();
    }

    public void Start()
    {
        if (!IsEnabled || _bindings.Count == 0 || _kbHook != default)
            return;

        RebuildBindings();
        _kbHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _kbProc, HINSTANCE.Null, 0);
    }

    public void Stop()
    {
        if (_kbHook == default)
            return;

        PInvoke.UnhookWindowsHookEx(_kbHook);
        _kbHook = default;
        _heldKey = 0;
    }

    public IReadOnlyList<KeybindBinding> GetBindings() => _settings.Store.Bindings;

    public void SetBindings(List<KeybindBinding> bindings)
    {
        _settings.Store.Bindings = bindings;
        _settings.SynchronizeStore();
        RebuildBindings();
    }

    public void SetEnabled(bool enabled)
    {
        _settings.Store.IsEnabled = enabled;
        _settings.SynchronizeStore();
    }

    private void RebuildBindings()
    {
        // Last write wins on duplicate (key, modifiers) pairs.
        _bindings = _settings.Store.Bindings
            .GroupBy(b => b.ToKeybind())
            .ToDictionary(g => g.Key, g => g.Last().Action);
    }

    /// <summary>
    /// Asked from Windows for every press rather than tracked from events: the hook never sees the key-up of
    /// Win+L or Ctrl+Alt+Del, and a "stuck" modifier made every binding stop matching.
    /// </summary>
    private static KeybindModifiers CurrentModifiers()
    {
        var result = KeybindModifiers.None;
        if (IsDown(0x11)) result |= KeybindModifiers.Ctrl;
        if (IsDown(0x12)) result |= KeybindModifiers.Alt;
        if (IsDown(0x10)) result |= KeybindModifiers.Shift;
        if (IsDown(0x5B) || IsDown(0x5C)) result |= KeybindModifiers.Win;
        return result;

        static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private unsafe LRESULT LowLevelKeyboardProc(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode != PInvoke.HC_ACTION || !IsEnabled)
            return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);

        ref var kbStruct = ref Unsafe.AsRef<KBDLLHOOKSTRUCT>((void*)lParam.Value);
        var flags = (uint)kbStruct.flags;
        var vk = kbStruct.vkCode;

        if (KeybindMatcher.IsModifier(vk))
            return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);

        if (KeyboardHookFlags.IsKeyUp(flags))
        {
            if (vk == _heldKey)
                _heldKey = 0;
        }
        else if (KeyboardHookFlags.IsActionableKeyDown(flags))
        {
            var action = KeybindMatcher.Match(_bindings, vk, CurrentModifiers());
            if (action != KeybindAction.None)
            {
                // Holding the combo repeats the key: act once, but keep swallowing the repeats.
                if (vk != _heldKey)
                    ActionTriggered?.Invoke(this, new ActionTriggeredEventArgs { Action = action });

                _heldKey = vk;
                return new LRESULT(1); // swallow so the bound combo doesn't also reach the foreground app
            }
        }

        return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);
    }
}
