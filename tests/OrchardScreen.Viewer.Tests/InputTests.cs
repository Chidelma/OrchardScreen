using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;

namespace OrchardScreen.Viewer.Tests;

public class InputTests
{
    [Theory]
    [InlineData(0x02, '1')]
    [InlineData(0x10, 'q')]
    [InlineData(0x21, 'f')]
    [InlineData(0x28, '\'')]
    [InlineData(0x29, '`')]
    [InlineData(0x2b, '\\')]
    [InlineData(0x35, '/')]
    [InlineData(0x135, 0xffaf)]
    [InlineData(0x1c, 0xff0d)]
    [InlineData(0x11c, 0xff8d)]
    [InlineData(0x48, 0xffb8)]
    [InlineData(0x148, 0xff52)]
    [InlineData(0x58, 0xffc9)]
    [InlineData(0x137, 0)] // PrintScreen stays with Windows
    [InlineData(0x2ff, 0)]
    public void PhysicalUsMakeCodes(int code, int symbol) =>
        Assert.Equal((uint)symbol, PhysicalKeys.Lookup(code, ModifierLayout.Positional));

    [Theory]
    [InlineData(0x1d, 0xffe3, 0xffe3)]
    [InlineData(0x11d, 0xffe4, 0xffe4)]
    // Live Mac: Meta = Option, Super = Command.
    [InlineData(0x38, 0xffeb, 0xffe7)]
    [InlineData(0x138, 0xffec, 0xffe8)]
    [InlineData(0x15b, 0xffe7, 0xffeb)]
    [InlineData(0x15c, 0xffe8, 0xffec)]
    [InlineData(0x2a, 0xffe1, 0xffe1)]
    [InlineData(0x36, 0xffe2, 0xffe2)]
    public void ModifierTables(int code, int positional, int labels)
    {
        Assert.Equal((uint)positional, PhysicalKeys.Lookup(code, ModifierLayout.Positional));
        Assert.Equal((uint)labels, PhysicalKeys.Lookup(code, ModifierLayout.Labels));
    }

    [Theory]
    [InlineData(0x21, LocalCommand.ToggleFullScreen)]
    [InlineData(0x32, LocalCommand.ShowMenu)]
    [InlineData(0x22, LocalCommand.ReleaseInput)]
    public void LocalChordConsumesPrefixesTriggerAndRepeats(int trigger, LocalCommand command)
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        LocalCommand? Key(int code, bool down) =>
            state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        foreach (int mod in new[] { 0x11d, 0x38, 0x36 }) Key(mod, true);
        Assert.Equal(command, Key(trigger, true));
        Assert.Null(Key(trigger, true));
        Key(trigger, false);
        foreach (int mod in new[] { 0x11d, 0x38, 0x36 }) Key(mod, false);
        Assert.Empty(wire);
    }

    [Fact]
    public void LayoutSwitchReleasesOldSymbolAndIgnoresHeldKeyRepeats()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Send(uint k, bool down) => wire.Add((k, down));
        state.Change(0x38, true, ModifierLayout.Positional, Send);
        state.FlushModifiers(Send);
        state.Release(Send);
        state.Change(0x38, true, ModifierLayout.Labels, Send);
        state.Change(0x38, false, ModifierLayout.Labels, Send);
        state.Change(0x38, true, ModifierLayout.Labels, Send);
        state.FlushModifiers(Send);
        state.Blur(Send);
        Assert.Equal([(0xffebu, true), (0xffebu, false), (0xffe7u, true), (0xffe7u, false)], wire);
    }

    [Fact]
    public void OrdinaryChordSendsModifiersBeforeKeyAndLocalChordReleasesSentKeys()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        LocalCommand? Key(int code, bool down = true) =>
            state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        Key(0x1d);
        Key(0x2e); // Ctrl+C
        Key(0x2e, false);
        Key(0x38);
        Key(0x2a);
        Assert.Equal(LocalCommand.ShowMenu, Key(0x32));
        Assert.Equal([(0xffe3u, true), ((uint)'c', true), ((uint)'c', false),
            (0xffebu, true), (0xffe1u, true), (0xffe1u, false), (0xffebu, false), (0xffe3u, false)], wire);
    }

    [Theory]
    [InlineData(0x02, false, false, '1')]
    [InlineData(0x02, true, false, '!')]
    [InlineData(0x02, false, true, '1')]
    [InlineData(0x1e, false, false, 'a')]
    [InlineData(0x1e, true, false, 'A')]
    [InlineData(0x1e, false, true, 'A')]
    [InlineData(0x1e, true, true, 'a')]
    [InlineData(0x28, true, false, '"')]
    [InlineData(0x29, true, false, '~')]
    [InlineData(0x2b, true, false, '|')]
    [InlineData(0x33, true, false, '<')]
    [InlineData(0x35, true, false, '?')]
    [InlineData(0x56, true, false, '>')]
    public void UsCharactersApplyShiftAndCapsLock(int code, bool shift, bool caps, char expected) =>
        Assert.Equal(expected, PhysicalKeys.UsCharacter(code, shift, caps));

    [Theory]
    [InlineData('!', 0x21)]
    [InlineData('é', 0xe9)]
    [InlineData('中', 0x1004e2d)]
    [InlineData(0x1f600, 0x101f600)]
    public void TypedCharactersBecomeLatin1OrUnicodeKeysyms(int codePoint, int keysym) =>
        Assert.Equal((uint)keysym, PhysicalKeys.Keysym(codePoint));

    [Fact]
    public void ShiftedKeySendsItsCharacterAndReleasesTheSameKeysym()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Key(int code, bool down) => state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        Key(0x2a, true);
        Key(0x02, true);
        Key(0x2a, false); // Shift released first
        Key(0x02, false);
        Key(0x02, true);
        Key(0x02, false);
        Assert.Equal([(0xffe1u, true), ((uint)'!', true), (0xffe1u, false), ((uint)'!', false),
            ((uint)'1', true), ((uint)'1', false)], wire);
    }

    [Fact]
    public void CapsLockIsLocalAndChangesLettersOnly()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Key(int code, bool down) => state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        Key(0x3a, true);
        Key(0x3a, true); // repeat does not toggle again
        Key(0x3a, false);
        Assert.True(state.CapsLock);
        Key(0x1e, true); Key(0x1e, false);
        Key(0x02, true); Key(0x02, false);
        Key(0x3a, true); Key(0x3a, false);
        Key(0x1e, true); Key(0x1e, false);
        Assert.Equal([((uint)'A', true), ((uint)'A', false), ((uint)'1', true), ((uint)'1', false),
            ((uint)'a', true), ((uint)'a', false)], wire);
    }

    [Theory]
    [InlineData(0x38, ModifierLayout.Positional)] // Alt = Command
    [InlineData(0x15b, ModifierLayout.Labels)]    // Win = Command
    [InlineData(0x1d, ModifierLayout.Positional)] // Ctrl
    public void CapsLockDoesNotTurnShortcutsIntoShiftShortcuts(int modifier, ModifierLayout layout)
    {
        var state = new KeyboardState { CapsLock = true };
        var wire = new List<(uint, bool)>();
        void Key(int code, bool down) => state.Change(code, down, layout, (k, d) => wire.Add((k, d)));
        Key(modifier, true);
        Key(0x2c, true); // Z
        Key(0x2c, false);
        Key(modifier, false);
        Key(0x2c, true);
        Assert.Contains(((uint)'z', true), wire);
        Assert.Equal(((uint)'Z', true), wire[^1]);
    }

    [Fact]
    public void RepeatFollowsShiftReleasedDuringTheRepeat()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Key(int code, bool down) => state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        Key(0x2a, true);
        Key(0x02, true);
        Key(0x02, true);
        Key(0x2a, false);
        Key(0x02, true);
        Key(0x02, false);
        Assert.Equal([(0xffe1u, true), ((uint)'!', true), ((uint)'!', true), (0xffe1u, false),
            ((uint)'!', false), ((uint)'1', true), ((uint)'1', false)], wire);
    }

    [Fact]
    public void RepeatsReachTheMacExceptForModifiers()
    {
        var state = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Key(int code, bool down) => state.Change(code, down, ModifierLayout.Positional, (k, d) => wire.Add((k, d)));
        Key(0x15b, true);
        Key(0x15b, true);
        Key(0x0e, true); // Backspace
        Key(0x0e, true);
        Key(0x0e, true);
        Key(0x0e, false);
        Key(0x15b, true);
        Key(0x15b, false);
        Assert.Equal([(0xffe7u, true), (0xff08u, true), (0xff08u, true), (0xff08u, true), (0xff08u, false),
            (0xffe7u, false)], wire);
    }

    [Fact]
    public void WheelStepsArePixelsScaledByLinesKeepingFractionsUntilReversal()
    {
        WheelAccumulator wheel = new();
        Assert.Equal(100, wheel.Add(120, 3));
        Assert.Equal(-33, wheel.Add(-120, 1)); // reversal drops the remainder; 1/3 px stays behind
        Assert.Equal(-33, wheel.Add(-120, 1));
        Assert.Equal(-34, wheel.Add(-120, 1)); // three notches at one line add up to 100 px
        Assert.Equal(0, wheel.Add(120, 0));
        // Touchpad deltas scale the same way: 12 x 10 = one notch.
        WheelAccumulator touchpad = new();
        int total = 0;
        for (int i = 0; i < 12; i++) total += touchpad.Add(10, 3);
        Assert.Equal(100, total);
    }

    [Theory]
    [InlineData(false, 2, PointerButtons.ScrollUp)]
    [InlineData(false, -2, PointerButtons.ScrollDown)]
    [InlineData(true, -2, PointerButtons.ScrollLeft)]
    [InlineData(true, 2, PointerButtons.ScrollRight)]
    public async Task WheelRunKeepsHeldButtonsAndJoinsOnlyMatchingBacklog(bool horizontal, int steps, PointerButtons bit)
    {
        var queue = new InputQueue();
        var held = PointerButtons.Left | PointerButtons.Right;
        queue.Wheel(3, 7, held, horizontal, steps);
        queue.Wheel(3, 7, held, horizontal, steps);
        queue.Wheel(3, 7, held, horizontal, 0);
        queue.Wheel(3, 7, held, horizontal, -steps);
        queue.Wheel(4, 7, held, horizontal, -steps);
        queue.Add(InputMessage.Key('a', true));
        queue.Wheel(4, 7, held, horizontal, -steps);
        var reverse = (PointerButtons)((int)bit switch { 8 => 16, 16 => 8, 32 => 64, _ => 32 });
        Assert.Equal(InputMessage.Wheel(3, 7, held | bit, 4), await queue.Next());
        Assert.Equal(InputMessage.Wheel(3, 7, held | reverse, 2), await queue.Next());
        Assert.Equal(InputMessage.Wheel(4, 7, held | reverse, 2), await queue.Next());
        Assert.Equal(InputMessage.Key('a', true), await queue.Next());
        Assert.Equal(InputMessage.Wheel(4, 7, held | reverse, 2), await queue.Next());
    }

    [Fact]
    public async Task WheelRunsPreserveDragPositionRefreshBoundaries()
    {
        var queue = new InputQueue();
        var sample = InputMessage.Wheel(3, 7, PointerButtons.Left | PointerButtons.ScrollUp, 1);
        foreach (bool refresh in new[] { false, true, true, false })
            queue.Wheel(3, 7, PointerButtons.Left, horizontal: false, steps: 1, refreshDragPosition: refresh);
        Assert.Equal(sample, await queue.Next());
        Assert.Equal(sample with { Steps = 2, RefreshDragPosition = true }, await queue.Next());
        Assert.Equal(sample, await queue.Next());
    }

    [Fact]
    public async Task MovesCollapseOnlyBetweenTransitions()
    {
        var q = new InputQueue();
        var left = PointerButtons.Left;
        InputMessage Move(int x, PointerButtons buttons = 0) => InputMessage.Pointer(x, 1, buttons, true);
        InputMessage Button(int x, PointerButtons buttons) => InputMessage.Pointer(x, 1, buttons);
        InputMessage[] events = [Move(1), Move(2), Button(3, left), Move(4, left), Move(5, left),
            Button(5, left | PointerButtons.ScrollUp), Button(5, left), InputMessage.Key(65, true),
            Move(6, left), Button(7, 0)];
        foreach (var m in events) q.Add(m);
        foreach (int i in new[] { 1, 2, 4, 5, 6, 7, 8, 9 }) Assert.Equal(events[i], await q.Next());
    }
}
