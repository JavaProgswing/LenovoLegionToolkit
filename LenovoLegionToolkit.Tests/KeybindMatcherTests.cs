using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class KeybindMatcherTests
{
    [Theory]
    [InlineData(0x11u, KeybindModifiers.Ctrl)]   // VK_CONTROL
    [InlineData(0xA2u, KeybindModifiers.Ctrl)]   // VK_LCONTROL
    [InlineData(0xA3u, KeybindModifiers.Ctrl)]   // VK_RCONTROL (extended on external kbds)
    [InlineData(0xA5u, KeybindModifiers.Alt)]    // VK_RMENU
    [InlineData(0xA1u, KeybindModifiers.Shift)]  // VK_RSHIFT
    [InlineData(0x5Cu, KeybindModifiers.Win)]    // VK_RWIN
    [InlineData(0x4Du, KeybindModifiers.None)]   // 'M' - not a modifier
    public void ToModifier_CollapsesLeftRightVariants(uint vk, KeybindModifiers expected)
        => Assert.Equal(expected, KeybindMatcher.ToModifier(vk));

    [Fact]
    public void Match_ReturnsBoundAction_OnExactModifierMatch()
    {
        var bindings = new Dictionary<Keybind, KeybindAction>
        {
            [new Keybind(0x4D, KeybindModifiers.Ctrl | KeybindModifiers.Alt)] = KeybindAction.CyclePowerMode
        };

        Assert.Equal(KeybindAction.CyclePowerMode,
            KeybindMatcher.Match(bindings, 0x4D, KeybindModifiers.Ctrl | KeybindModifiers.Alt));
    }

    [Fact]
    public void Match_IsExact_DifferentModifiersDoNotMatch()
    {
        var bindings = new Dictionary<Keybind, KeybindAction>
        {
            [new Keybind(0x4D, KeybindModifiers.Ctrl)] = KeybindAction.SetPerformance
        };

        Assert.Equal(KeybindAction.None,
            KeybindMatcher.Match(bindings, 0x4D, KeybindModifiers.Ctrl | KeybindModifiers.Shift));
    }

    [Fact]
    public void Match_ModifierKeyItself_NeverTriggers()
    {
        var bindings = new Dictionary<Keybind, KeybindAction>
        {
            [new Keybind(0xA3, KeybindModifiers.None)] = KeybindAction.ToggleOverlay
        };

        Assert.Equal(KeybindAction.None, KeybindMatcher.Match(bindings, 0xA3, KeybindModifiers.None));
    }

    [Fact]
    public void Match_Unbound_ReturnsNone()
    {
        var bindings = new Dictionary<Keybind, KeybindAction>();
        Assert.Equal(KeybindAction.None, KeybindMatcher.Match(bindings, 0x70, KeybindModifiers.None));
    }
}
