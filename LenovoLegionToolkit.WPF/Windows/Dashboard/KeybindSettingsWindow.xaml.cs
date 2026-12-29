using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Macro;
using LenovoLegionToolkit.WPF.Utils;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class KeybindSettingsWindow
{
    private readonly KeybindController _controller = IoCContainer.Resolve<KeybindController>();
    private readonly List<KeybindBinding> _bindings;

    private bool _recording;
    private uint _capturedVk;
    private KeybindModifiers _capturedModifiers;

    public KeybindSettingsWindow()
    {
        InitializeComponent();

        _bindings = _controller.GetBindings().ToList();
        _enableCheckBox.IsChecked = _controller.IsEnabled;

        _actionComboBox.ItemsSource = KeybindActions.Selectable.Select(a => new Choice<KeybindAction>(a, KeybindActions.DisplayName(a))).ToArray();
        _actionComboBox.SelectedIndex = 0;

        RefreshList();
        UpdateStatus();
    }

    private void RefreshList()
    {
        var selected = _bindingsList.SelectedIndex;
        _bindingsList.ItemsSource = _bindings.Select(Describe).ToArray();
        _bindingsList.SelectedIndex = selected < _bindings.Count ? selected : -1;
    }

    private static string Describe(KeybindBinding b) => $"{Combo(b.Modifiers, b.VirtualKey)}  →  {KeybindActions.DisplayName(b.Action)}";

    private static string Combo(KeybindModifiers mods, uint vk)
    {
        var parts = new List<string>();
        if (mods.HasFlag(KeybindModifiers.Ctrl)) parts.Add("Ctrl");
        if (mods.HasFlag(KeybindModifiers.Alt)) parts.Add("Alt");
        if (mods.HasFlag(KeybindModifiers.Shift)) parts.Add("Shift");
        if (mods.HasFlag(KeybindModifiers.Win)) parts.Add("Win");
        parts.Add(KeyInterop.KeyFromVirtualKey((int)vk).ToString());
        return string.Join("+", parts);
    }

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        _recording = true;
        _recordButton.Content = "Press a key…";
        _statusText.Text = "Listening for a key combo…";
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_recording)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);

        // Wait for a non-modifier key to complete the combo.
        if (KeybindMatcher.IsModifier(vk))
        {
            e.Handled = true;
            return;
        }

        var modifiers = ToModifiers(Keyboard.Modifiers);
        _recording = false;
        _recordButton.Content = "Record key";
        e.Handled = true;

        if (!KeybindMatcher.CanBind(vk, modifiers))
        {
            _capturedVk = 0;
            _statusText.Text = $"{Combo(modifiers, vk)} is needed for typing. Add Ctrl, Alt or Win.";
            return;
        }

        _capturedVk = vk;
        _capturedModifiers = modifiers;
        _statusText.Text = $"{Combo(modifiers, vk)} recorded. Now press Add.";
    }

    private static KeybindModifiers ToModifiers(ModifierKeys mods)
    {
        var result = KeybindModifiers.None;
        if (mods.HasFlag(ModifierKeys.Control)) result |= KeybindModifiers.Ctrl;
        if (mods.HasFlag(ModifierKeys.Alt)) result |= KeybindModifiers.Alt;
        if (mods.HasFlag(ModifierKeys.Shift)) result |= KeybindModifiers.Shift;
        if (mods.HasFlag(ModifierKeys.Windows)) result |= KeybindModifiers.Win;
        return result;
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capturedVk == 0 || _actionComboBox.SelectedItem is not Choice<KeybindAction> { Value: var action })
        {
            _statusText.Text = "Record a key and pick an action first.";
            return;
        }

        // Replace any existing binding for the same key+modifiers.
        _bindings.RemoveAll(b => b.VirtualKey == _capturedVk && b.Modifiers == _capturedModifiers);
        _bindings.Add(new KeybindBinding(_capturedVk, _capturedModifiers, action));

        _capturedVk = 0;
        _capturedModifiers = KeybindModifiers.None;
        RefreshList();
        UpdateStatus();
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        var index = _bindingsList.SelectedIndex;
        if (index < 0 || index >= _bindings.Count)
            return;

        _bindings.RemoveAt(index);
        RefreshList();
        UpdateStatus();
    }

    private void UpdateStatus() => _statusText.Text = _bindings.Count switch { 0 => "Pick an action, record a key, then press Add.", 1 => "1 shortcut.", var n => $"{n} shortcuts." };

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        // Forgetting to press Add after recording a key is easy - take it along.
        if (_capturedVk != 0)
            AddButton_Click(sender, e);

        _controller.SetBindings(_bindings.ToList());
        _controller.SetEnabled(_enableCheckBox.IsChecked ?? false);

        _controller.Stop();
        _controller.Start();

        Close();
    }
}
