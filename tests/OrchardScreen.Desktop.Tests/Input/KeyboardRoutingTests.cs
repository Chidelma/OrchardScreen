using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class KeyboardRoutingTests
{
    [Fact]
    public void AltReleaseEndsSwitcherEvenWhenWindowsReportedAltDownBeforeHookSawTheKey()
    {
        var routing = new WindowsKeyRouting();
        Assert.Equal(KeyDestination.StartWindowsSwitcher, routing.Route(0x0f, true, true, false));
        Assert.Equal(KeyDestination.Windows, routing.Route(PhysicalKeys.LAlt, false, false, false));
        Assert.Equal(KeyDestination.Remote, routing.Route(0x1e, true, false, false));
    }

    [Fact]
    public void BothAltsKeepSwitcherLocalUntilTheLastRelease()
    {
        var routing = new WindowsKeyRouting();
        routing.Reset(leftAltDown: true);
        Assert.Equal(KeyDestination.StartWindowsSwitcher, routing.Route(0x0f, true, true, false));
        Assert.Equal(KeyDestination.Windows, routing.Route(PhysicalKeys.RAlt, true, true, false));
        Assert.Equal(KeyDestination.Windows, routing.Route(PhysicalKeys.LAlt, false, true, false));
        Assert.Equal(KeyDestination.Windows, routing.Route(0x14d, true, true, false)); // right arrow
        Assert.Equal(KeyDestination.Windows, routing.Route(PhysicalKeys.RAlt, false, false, false));
        Assert.Equal(KeyDestination.Remote, routing.Route(0x1e, true, false, false));
    }

    [Fact]
    public void AltPassedInWindowedModeGetsItsLocalReleaseAfterSwitchingToFullScreen()
    {
        var routing = new WindowsKeyRouting();
        Assert.Equal(KeyDestination.Both, routing.Route(PhysicalKeys.LAlt, true, false, false));
        Assert.Equal(KeyDestination.Remote, routing.Route(0x0f, true, true, true));
        Assert.Equal(KeyDestination.Both, routing.Route(PhysicalKeys.LAlt, false, false, true));
        Assert.Equal(KeyDestination.Remote, routing.Route(PhysicalKeys.LAlt, true, false, true));
    }

    [Theory]
    [InlineData(PhysicalKeys.LWin)]
    [InlineData(PhysicalKeys.RWin)]
    public void LocalShortcutWithExtraWindowsKeyReachesRemote(int windowsKey)
    {
        var keyboard = new KeyboardState();
        var wire = new List<(uint Key, bool Down)>();
        foreach (int modifier in new[] { windowsKey, PhysicalKeys.LCtrl, PhysicalKeys.RAlt, PhysicalKeys.LShift })
            keyboard.Change(modifier, true, ModifierLayout.Positional, (key, down) => wire.Add((key, down)));

        var action = keyboard.Change(0x21, true, ModifierLayout.Positional, (key, down) => wire.Add((key, down)));

        Assert.Null(action);
        Assert.Equal(((uint)'F', true), wire[^1]);
    }

    [Fact]
    public void BlurReleasesRemainingKeysInReversePressOrderAfterEarlierKeyWasReleased()
    {
        var keyboard = new KeyboardState();
        var wire = new List<(uint Key, bool Down)>();
        void Send(uint key, bool down) => wire.Add((key, down));
        void Key(int code, bool down = true) => keyboard.Change(code, down, ModifierLayout.Positional, Send);
        Key(PhysicalKeys.LCtrl);
        Key(PhysicalKeys.LAlt);
        Key(0x1e); // A
        Key(PhysicalKeys.LCtrl, false);
        Key(PhysicalKeys.LShift);

        wire.Clear();
        keyboard.Blur(Send);

        Assert.Equal([(0xffe1u, false), ((uint)'a', false), (0xffebu, false)], wire);
    }

    [Fact]
    public void BlurReleasesAChangedRepeatBeforeItsNewModifier()
    {
        var keyboard = new KeyboardState();
        var wire = new List<(uint Key, bool Down)>();
        void Send(uint key, bool down) => wire.Add((key, down));
        keyboard.Change(0x1e, true, ModifierLayout.Positional, Send);
        keyboard.Change(PhysicalKeys.LShift, true, ModifierLayout.Positional, Send);
        keyboard.Change(0x1e, true, ModifierLayout.Positional, Send); // switches from 'a' to 'A'
        wire.Clear();
        keyboard.Blur(Send);
        Assert.Equal([((uint)'A', false), (0xffe1u, false)], wire);
    }
}
