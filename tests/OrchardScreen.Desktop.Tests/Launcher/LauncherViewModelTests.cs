using System.Net;
using System.Security.Authentication;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Launcher;

namespace OrchardScreen.Desktop.Tests;

public class LauncherViewModelTests
{
    private static readonly SavedHost Saved = new("mini.local", 5900, "alice", DateTimeOffset.Now, "Studio");
    private static readonly NearbyMac Mini = new("Studio", "mini.local", 5900, [IPAddress.Parse("192.168.1.4")]);

    [Fact]
    public async Task CancelKeepsTheFormAndARejectedPasswordCanBeEditedAfterTheAttempt()
    {
        var vm = new LauncherViewModel(new(), picture: _ => null) { Form = new(Saved, true) };
        await using var connection = vm.Connection;
        vm.ShowSaved([Saved]);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        static void Unexpected() => Assert.Fail("No window was opened.");
        var current = vm.RunLoginAsync(Saved, true, () => cancelled.Task, Unexpected);
        Assert.Equal(new LoginProgress(true, true, Saved.DisplayName), vm.Progress);
        Assert.Null(await vm.RunLoginAsync(Saved, false, () => Task.FromResult(true), Unexpected));
        cancelled.SetResult(false);
        Assert.Null(await current);
        Assert.False(vm.Progress.Busy);
        Assert.False(vm.ShowLoginHint);
        Assert.Same(Saved, vm.Form.Host);

        var failure = await vm.RunLoginAsync(Saved, true, () => throw new AuthenticationException(), Unexpected);
        Assert.True(failure?.FocusPassword);
        Assert.False(vm.Progress.Busy);
        Assert.Equal(vm.Form.Header, vm.LoginTitle);
    }

    [Fact]
    public async Task DiscoveryUpdatesTheOpenPageWithoutReplacingUnchangedCards()
    {
        var vm = new LauncherViewModel(new(), picture: _ => null);
        await using var connection = vm.Connection;
        vm.ShowSaved([Saved]);
        vm.Navigate(LauncherPage.Nearby);
        Assert.True(vm.IsEmpty);
        List<string?> changed = [];
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.Discover([Mini], []);
        var groups = vm.Groups;
        Assert.Same(Saved, Assert.Single(Assert.Single(groups).Cards).Host);
        Assert.Contains(nameof(vm.Groups), changed);
        Assert.Contains(nameof(vm.IsEmpty), changed);
        changed.Clear();
        vm.Discover([Mini with { Addresses = [.. Mini.Addresses] }], []);
        Assert.Same(groups, vm.Groups);
        Assert.Empty(changed);
        vm.Search("   absent ");
        Assert.True(vm.IsEmpty);
        Assert.Equal(MacCatalog.Empty(LauncherPage.Nearby, true), vm.EmptyText);
        vm.Navigate(LauncherPage.All);
        Assert.True(vm.IsEmpty);
        vm.Search(null);
        Assert.Single(Assert.Single(vm.Groups).Cards);
    }

    [Fact]
    public async Task ReturningToTheLauncherRereadsPicturesAndForgettingRemovesTheLogin()
    {
        int reads = 0;
        var vm = new LauncherViewModel(new(Layout: LauncherLayout.List), picture: _ => (++reads).ToString());
        await using var connection = vm.Connection;
        vm.ShowSaved([Saved]);
        Assert.Equal(LauncherLayout.List, vm.Layout);
        Assert.Equal("1", vm.Groups[0].Cards[0].PicturePath);
        vm.ShowSaved([Saved]);
        Assert.Equal("2", vm.Groups[0].Cards[0].PicturePath);
        vm.ShowSaved([]);
        Assert.False(vm.HasSavedLogins);
        Assert.True(vm.IsEmpty);
        var disabled = new LauncherViewModel(new(SaveScreenPictures: false), picture: _ => (++reads).ToString());
        await using var other = disabled.Connection;
        disabled.ShowSaved([Saved]);
        Assert.Null(disabled.Groups[0].Cards[0].PicturePath);
        Assert.Equal(2, reads);
    }
}
