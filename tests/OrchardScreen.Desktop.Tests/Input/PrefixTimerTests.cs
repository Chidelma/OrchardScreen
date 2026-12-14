using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class PrefixTimerTests
{
    [Fact]
    public void AltHeldAfterFocusReturnsGetsANewDeadline()
    {
        var keys = new KeyboardState();
        var wire = new List<(uint, bool)>();
        void Send(uint symbol, bool down) => wire.Add((symbol, down));
        bool armed = false;
        keys.PrefixTimerChanged += restart => armed = restart;
        void Elapse()
        {
            if (armed) keys.FlushModifiers(Send);
        }

        keys.Change(PhysicalKeys.LAlt, true, ModifierLayout.Positional, Send);
        Assert.True(armed);
        keys.Blur(Send);
        Assert.False(armed);
        Elapse();
        Assert.Empty(wire);

        keys.Change(PhysicalKeys.LAlt, true, ModifierLayout.Positional, Send);
        Assert.True(armed);
        Elapse();
        Assert.False(armed);
        Assert.Equal([(0xffebu, true)], wire);
    }

    [Fact]
    public void OnlyNewPrefixKeysRestartTheTimerAndLayoutChangeCancelsIt()
    {
        var keys = new KeyboardState();
        var timer = new List<bool>();
        keys.PrefixTimerChanged += timer.Add;
        var wire = new List<(uint, bool)>();
        void Send(uint symbol, bool down) => wire.Add((symbol, down));

        keys.Change(PhysicalKeys.LCtrl, true, ModifierLayout.Positional, Send);
        keys.Change(PhysicalKeys.LCtrl, true, ModifierLayout.Positional, Send);
        keys.Change(PhysicalKeys.LShift, true, ModifierLayout.Positional, Send);
        keys.Release(Send);
        Assert.Equal([true, true, false], timer);
        Assert.Empty(wire);

        keys.Change(PhysicalKeys.LShift, false, ModifierLayout.Labels, Send);
        keys.Change(PhysicalKeys.LCtrl, false, ModifierLayout.Labels, Send);
        keys.Change(PhysicalKeys.RAlt, true, ModifierLayout.Labels, Send);
        keys.Change(0x1e, true, ModifierLayout.Labels, Send);
        Assert.Equal([true, true, false, true, false], timer);
        Assert.Equal([(0xffe8u, true), ((uint)'a', true)], wire);
    }
}
