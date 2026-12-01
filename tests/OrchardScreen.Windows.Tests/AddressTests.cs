namespace OrchardScreen.Windows.Tests;

public class AddressTests
{
    [Theory]
    [InlineData("mac-mini.local", "mac-mini.local", 5900)]
    [InlineData(" 192.168.1.20:5901 ", "192.168.1.20", 5901)]
    [InlineData("[fe80::1]:5902", "fe80::1", 5902)]
    // macOS shows the address under Screen Sharing as a vnc:// URL, so a pasted one must work.
    [InlineData("vnc://Mac-mini.local/", "Mac-mini.local", 5900)]
    [InlineData("VNC://192.168.1.7:5901", "192.168.1.7", 5901)]
    public void AcceptsTypedAndPastedAddresses(string text, string host, int port)
    {
        Assert.True(HostStore.TryParseAddress(text, out string parsedHost, out int parsedPort));
        Assert.Equal((host, port), (parsedHost, parsedPort));
    }

    [Theory]
    [InlineData("")]
    [InlineData("vnc://")]
    [InlineData("mac mini")]
    [InlineData("mac:0")]
    public void RejectsAddressesThatCannotConnect(string text) =>
        Assert.False(HostStore.TryParseAddress(text, out _, out _));
}
