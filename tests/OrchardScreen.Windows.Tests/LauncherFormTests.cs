namespace OrchardScreen.Windows.Tests;

public class LauncherFormTests
{
    private static readonly SavedHost Original = new("mac", 5900, "alice", DateTimeOffset.UnixEpoch);
    private static readonly SavedHost OtherAccount = Original with { User = "bob" };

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
        Assert.Equal("New connection", default(LauncherForm).Header);
    }

    [Fact]
    public void EditingReplacesOnlyTheOriginalCardWhenItsKeyChanges()
    {
        var form = new LauncherForm(Original, Editing: true);
        Assert.Equal(Original, form.Submit(OtherAccount, rememberPassword: true).ReplacedHost);
        Assert.Null(form.Submit(Original with { Name = "Mac mini" }, rememberPassword: true).ReplacedHost);
    }
}
