using OrchardScreen.Linux;

namespace OrchardScreen.Linux.Tests;

public class DesktopAnimationsTests
{
    [Theory]
    [InlineData("false\n", false)]
    [InlineData("true\n", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public void OnlyAnExplicitFalseTurnsAnimationsOff(string? output, bool enabled) =>
        Assert.Equal(enabled, DesktopAnimations.Parse(output));
}
