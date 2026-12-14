using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Launcher;

namespace OrchardScreen.Desktop.Tests;

public class LauncherFormTests
{
    private static readonly SavedHost Original = new("mac", 5900, "alice", DateTimeOffset.UnixEpoch);
    private static readonly SavedHost OtherAccount = Original with { User = "bob" };

    [Theory]
    [InlineData("  ", "", "", nameof(LoginField.Address), "Enter your Mac's address, such as mac-mini.local or 192.168.1.20.")]
    [InlineData("mac:0", "alice", "pw", nameof(LoginField.Address), "Enter a valid address, such as mac-mini.local, 192.168.1.20, or mac-mini.local:5900.")]
    [InlineData("mac", " ", "", nameof(LoginField.Username), "Enter your Mac username and password.")]
    [InlineData("mac", "", "pw", nameof(LoginField.Username), "Enter your Mac username.")]
    [InlineData("mac", "alice", "", nameof(LoginField.Password), "Enter your password.")]
    public void ValidationReportsTheFirstInvalidField(string address, string user, string password, string field, string message)
    {
        Assert.Null(LauncherForm.Validate(address, user, password, out var error));
        Assert.Equal(field, error.Field.ToString());
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void ValidationParsesTheAddressAndTrimsTheUsernameButAcceptsSpacesInThePassword()
    {
        var host = LauncherForm.Validate(" vnc://mac:5901/ ", " alice ", " ", out _);
        Assert.NotNull(host);
        Assert.Equal("mac", host.Host);
        Assert.Equal(5901, host.Port);
        Assert.Equal("alice", host.User);
    }

    [Fact]
    public void SigningInWithAnotherAccountPreservesTheCardAndSubmittedPasswordChoice()
    {
        var form = new LauncherForm(Original, Editing: false);
        var submitted = form.Submit(OtherAccount, rememberPassword: false);

        // The launcher was cleared and another login was prepared while the handshake was pending.
        form = default;
        var next = form.Submit(OtherAccount, rememberPassword: true);

        Assert.True(next.RememberPassword);
        Assert.False(submitted.RememberPassword);
        Assert.Null(submitted.ReplacedHost);
    }

    [Fact]
    public void ANearbyMacWithoutACardNamesItInTheHeaderAndReplacesNothing()
    {
        var form = new LauncherForm(null, Editing: false, NearbyName: "Studio Mac");
        Assert.False(form.IsEmpty);
        Assert.Equal("Sign in to Studio Mac", form.Header);
        Assert.Null(form.Submit(Original, rememberPassword: true).ReplacedHost);
        Assert.True(default(LauncherForm).IsEmpty);
        Assert.Equal("Add a Mac", default(LauncherForm).Header);
    }

    [Fact]
    public void EditingReplacesOnlyTheOriginalCardWhenItsKeyChanges()
    {
        var form = new LauncherForm(Original, Editing: true);
        Assert.Equal(Original, form.Submit(OtherAccount, rememberPassword: true).ReplacedHost);
        Assert.Null(form.Submit(Original with { Name = "Mac mini" }, rememberPassword: true).ReplacedHost);
    }
}
