using LenovoLegionToolkit.Lib.Macro.Utils;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class KeyboardHookFlagsTests
{
    [Fact]
    public void PlainKeyDown_IsActionable()
    {
        Assert.True(KeyboardHookFlags.IsActionableKeyDown(0));
    }

    [Fact]
    public void ExtendedKeyDown_IsActionable_RegressionForExternalKeyboards()
    {
        // Aula F75 and similar external keyboards deliver keys with the EXTENDED
        // bit set. The old `flags == 0` check dropped these; this must not.
        Assert.True(KeyboardHookFlags.IsActionableKeyDown(KeyboardHookFlags.LLKHF_EXTENDED));
    }

    [Fact]
    public void KeyUp_IsNotActionable()
    {
        Assert.False(KeyboardHookFlags.IsActionableKeyDown(KeyboardHookFlags.LLKHF_UP));
        Assert.False(KeyboardHookFlags.IsActionableKeyDown(KeyboardHookFlags.LLKHF_UP | KeyboardHookFlags.LLKHF_EXTENDED));
    }

    [Fact]
    public void InjectedKey_IsNotActionable()
    {
        Assert.False(KeyboardHookFlags.IsActionableKeyDown(KeyboardHookFlags.LLKHF_INJECTED));
        Assert.False(KeyboardHookFlags.IsActionableKeyDown(KeyboardHookFlags.LLKHF_LOWER_IL_INJECTED));
    }

    [Theory]
    [InlineData(KeyboardHookFlags.LLKHF_UP, true)]
    [InlineData(0u, false)]
    public void IsKeyUp_DecodesBit(uint flags, bool expected) => Assert.Equal(expected, KeyboardHookFlags.IsKeyUp(flags));

    [Theory]
    [InlineData(KeyboardHookFlags.LLKHF_EXTENDED, true)]
    [InlineData(0u, false)]
    public void IsExtended_DecodesBit(uint flags, bool expected) => Assert.Equal(expected, KeyboardHookFlags.IsExtended(flags));
}
