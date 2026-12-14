using Avalonia.Input;
using OrchardScreen.Linux;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Linux.Tests;

public class KeyCodesTests
{
    [Theory]
    [InlineData(PhysicalKey.A, 'a')]
    [InlineData(PhysicalKey.Q, 'q')]
    [InlineData(PhysicalKey.M, 'm')]
    [InlineData(PhysicalKey.Digit1, '1')]
    [InlineData(PhysicalKey.Digit0, '0')]
    [InlineData(PhysicalKey.Backquote, '`')]
    [InlineData(PhysicalKey.Backslash, '\\')]
    [InlineData(PhysicalKey.Slash, '/')]
    [InlineData(PhysicalKey.Space, ' ')]
    public void CharacterKeysSendTheirUsKeysym(PhysicalKey key, char expected) =>
        Assert.Equal(expected, PhysicalKeys.Lookup(KeyCodes.Set1(key), ModifierLayout.Positional));

    [Theory]
    [InlineData(PhysicalKey.Escape, 0xff1bu)]
    [InlineData(PhysicalKey.Enter, 0xff0du)]
    [InlineData(PhysicalKey.NumPadEnter, 0xff8du)]
    [InlineData(PhysicalKey.F1, 0xffbeu)]
    [InlineData(PhysicalKey.F12, 0xffc9u)]
    [InlineData(PhysicalKey.F13, 0xffcau)]
    [InlineData(PhysicalKey.ArrowUp, 0xff52u)]
    [InlineData(PhysicalKey.ArrowLeft, 0xff51u)]
    [InlineData(PhysicalKey.Home, 0xff50u)]
    [InlineData(PhysicalKey.Delete, 0xffffu)]
    [InlineData(PhysicalKey.NumPad7, 0xffb7u)]
    [InlineData(PhysicalKey.NumPadDivide, 0xffafu)]
    public void NamedKeysSendTheirKeysym(PhysicalKey key, uint expected) =>
        Assert.Equal(expected, PhysicalKeys.Lookup(KeyCodes.Set1(key), ModifierLayout.Positional));

    [Theory]
    [InlineData(PhysicalKey.AltLeft, ModifierLayout.Positional, 0xffebu)]
    [InlineData(PhysicalKey.MetaLeft, ModifierLayout.Positional, 0xffe7u)]
    [InlineData(PhysicalKey.AltLeft, ModifierLayout.Labels, 0xffe7u)]
    [InlineData(PhysicalKey.MetaRight, ModifierLayout.Labels, 0xffecu)]
    [InlineData(PhysicalKey.ControlRight, ModifierLayout.Positional, 0xffe4u)]
    public void ModifiersFollowTheChosenLayout(PhysicalKey key, ModifierLayout layout, uint expected) =>
        Assert.Equal(expected, PhysicalKeys.Lookup(KeyCodes.Set1(key), layout));

    [Fact]
    public void UnknownKeysAreIgnored()
    {
        Assert.Equal(0, KeyCodes.Set1(PhysicalKey.None));
        Assert.Equal(0, KeyCodes.Set1(PhysicalKey.LaunchMail));
    }

    [Theory]
    [InlineData(PhysicalKey.F, LocalCommand.ToggleFullScreen)]
    [InlineData(PhysicalKey.M, LocalCommand.ShowMenu)]
    [InlineData(PhysicalKey.G, LocalCommand.ReleaseInput)]
    public void ViewerShortcutsStayOnThisPc(PhysicalKey key, LocalCommand expected)
    {
        var keys = new KeyboardState();
        var sent = new List<(uint, bool)>();
        foreach (var modifier in new[] { PhysicalKey.ControlLeft, PhysicalKey.AltLeft, PhysicalKey.ShiftLeft })
            Assert.Null(keys.Change(KeyCodes.Set1(modifier), true, ModifierLayout.Positional, (s, d) => sent.Add((s, d))));

        Assert.Equal(expected, keys.Change(KeyCodes.Set1(key), true, ModifierLayout.Positional, (s, d) => sent.Add((s, d))));
        Assert.Empty(sent);
    }

    [Fact]
    public void ShiftedCharactersReachTheMacAsTheirShiftedKeysym()
    {
        var keys = new KeyboardState();
        var sent = new List<(uint Symbol, bool Down)>();
        keys.Change(KeyCodes.Set1(PhysicalKey.ShiftLeft), true, ModifierLayout.Positional, (s, d) => sent.Add((s, d)));
        keys.Change(KeyCodes.Set1(PhysicalKey.Digit1), true, ModifierLayout.Positional, (s, d) => sent.Add((s, d)));

        Assert.Equal([(0xffe1u, true), ('!', true)], sent);
    }
}
