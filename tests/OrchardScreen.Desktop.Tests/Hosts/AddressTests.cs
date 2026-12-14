using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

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

    [Fact]
    public void FindsTheNewestSavedLoginForANearbyMacByNameOrAddress()
    {
        var mac = new NearbyMac("Studio Mac", "Studio.local", 5900, new[] { System.Net.IPAddress.Parse("192.168.1.20") });
        var byName = new SavedHost("studio.local.", 5900, "alice", DateTimeOffset.UnixEpoch);
        var byAddress = new SavedHost("192.168.1.20", 5900, "bob", DateTimeOffset.UnixEpoch.AddDays(1));
        var otherPort = byAddress with { Port = 5901, LastConnected = DateTimeOffset.UnixEpoch.AddDays(2) };
        var otherMac = byAddress with { Host = "192.168.1.21", LastConnected = DateTimeOffset.UnixEpoch.AddDays(3) };

        Assert.Equal(byAddress, HostStore.FindSaved((SavedHost[])[byName, byAddress, otherPort, otherMac], mac));
        Assert.Equal(byName, HostStore.FindSaved((SavedHost[])[byName, otherPort, otherMac], mac));
        Assert.Null(HostStore.FindSaved((SavedHost[])[otherPort, otherMac], mac));
    }

    [Theory]
    [InlineData("")]
    [InlineData("vnc://")]
    [InlineData("mac mini")]
    [InlineData("mac:0")]
    public void RejectsAddressesThatCannotConnect(string text) =>
        Assert.False(HostStore.TryParseAddress(text, out _, out _));
}
