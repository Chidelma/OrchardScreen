using RfbDesk.App.Remote;
using RfbDesk.Protocol;

namespace RfbDesk.App.Tests;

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
    [InlineData(0x2ff, 0)]
    public void PhysicalUsMakeCodes(int code, int symbol) =>
        Assert.Equal((uint)symbol, PhysicalKeys.Lookup(code, ModifierLayout.Positional));

    [Theory]
    [InlineData(0x1d, 0xffe3, 0xffe3)]
    [InlineData(0x11d, 0xffe4, 0xffe4)]
    [InlineData(0x38, 0xffeb, 0xffe9)]
    [InlineData(0x138, 0xffec, 0xffea)]
    [InlineData(0x15b, 0xffe9, 0xffeb)]
    [InlineData(0x15c, 0xffea, 0xffec)]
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
        Assert.Equal([(0xffebu, true), (0xffebu, false), (0xffe9u, true), (0xffe9u, false)], wire);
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

    [Fact]
    public void WheelFractionsReverseAndKeepRemainder()
    {
        WheelAccumulator wheel = new();
        Assert.Equal(0, wheel.Add(90));
        Assert.Equal(0, wheel.Add(-30));
        Assert.Equal(-1, wheel.Add(-100));
        Assert.Equal(-2, wheel.Add(-230));
        Assert.Equal(0, wheel.Add(119));
        Assert.Equal(1, wheel.Add(1));
    }

    [Theory]
    [InlineData(false, 2, PointerButtons.ScrollUp)]
    [InlineData(false, -2, PointerButtons.ScrollDown)]
    [InlineData(true, -2, PointerButtons.ScrollLeft)]
    [InlineData(true, 2, PointerButtons.ScrollRight)]
    public async Task WheelPulsesKeepHeldButtons(bool horizontal, int steps, PointerButtons bit)
    {
        var queue = new InputQueue();
        var held = PointerButtons.Left | PointerButtons.Right;
        queue.Wheel(3, 7, held, horizontal, steps);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(InputMessage.Pointer(3, 7, held | bit), await queue.Next());
            Assert.Equal(InputMessage.Pointer(3, 7, held), await queue.Next());
        }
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
