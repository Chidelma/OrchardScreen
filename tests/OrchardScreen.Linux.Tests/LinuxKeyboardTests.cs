using OrchardScreen.Linux;

namespace OrchardScreen.Linux.Tests;

public class LinuxKeyboardTests
{
    // X keysyms for the two shift levels of one key, and their characters as libxkbcommon converts them.
    private static readonly Dictionary<ulong, uint> Characters = new()
    {
        ['a'] = 'a', ['A'] = 'A', ['1'] = '1', ['!'] = '!', ['&'] = '&',
        [0xfc] = 'ü', [0xdc] = 'Ü', [0x6c6] = 'ф', [0x6e6] = 'Ф', [0xfe51] = 0, // dead_acute
    };

    private static uint? Choose(ulong plain, ulong shifted, bool shift, bool capsLock) =>
        LinuxKeyboard.Choose(level => level == 0 ? plain : shifted, sym => Characters.GetValueOrDefault(sym), shift, capsLock);

    [Fact]
    public void TheLayoutDecidesTheCharacter()
    {
        // The AZERTY key in the US Q position types a.
        Assert.Equal((uint)'a', Choose('a', 'A', shift: false, capsLock: false));
        // The AZERTY key in the US 1 position types & and, shifted, 1.
        Assert.Equal((uint)'&', Choose('&', '1', shift: false, capsLock: false));
        Assert.Equal((uint)'1', Choose('&', '1', shift: true, capsLock: false));
    }

    [Fact]
    public void NonAsciiCharactersUseLatin1OrUnicodeKeysyms()
    {
        Assert.Equal(0xfcu, Choose(0xfc, 0xdc, shift: false, capsLock: false));
        Assert.Equal(0x01000000u | 'ф', Choose(0x6c6, 0x6e6, shift: false, capsLock: false));
    }

    [Theory]
    [InlineData(false, false, 'a')]
    [InlineData(true, false, 'A')]
    [InlineData(false, true, 'A')]
    [InlineData(true, true, 'a')]
    public void CapsLockAffectsLettersAndShiftInvertsIt(bool shift, bool capsLock, char expected) =>
        Assert.Equal((uint)expected, Choose('a', 'A', shift, capsLock));

    [Fact]
    public void CapsLockLeavesOtherKeysAlone() =>
        Assert.Equal((uint)'&', Choose('&', '1', shift: false, capsLock: true));

    [Fact]
    public void DeadAndUnmappedKeysFallBackToUs()
    {
        Assert.Null(Choose(0xfe51, 0xfe51, shift: false, capsLock: false));
        Assert.Null(Choose(0, 0, shift: false, capsLock: false));
    }
}
