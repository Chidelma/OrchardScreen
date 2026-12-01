using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows.Tests;

public class WheelSettingsTests
{
    [Theory]
    [InlineData(true, 0u, 0)]
    [InlineData(true, 7u, 7)]
    [InlineData(true, 101u, 100)]
    [InlineData(true, uint.MaxValue, 10)]
    [InlineData(false, 0u, 3)]
    public void UsesSystemScrollAmountWhenAvailable(bool success, uint value, int expected) =>
        Assert.Equal(expected, WindowKeyboard.NormalizeWheelSetting(success, value));
}
