using OrchardScreen.Client;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Desktop.Tests;

public class ViewerConnectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingOrClosingTheLauncherDuringAHandshakeDoesNotOpenAViewer(bool close)
    {
        await using var launcher = new ViewerConnection();
        await using var candidate = new RfbSession(new("host", "user"));
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RfbSession? opened = null;
        var connecting = launcher.ConnectAsync(candidate, _ => handshake.Task, session => opened = session);

        if (close) await launcher.DisposeAsync();
        else launcher.CancelConnect();
        handshake.SetResult();
        await connecting;

        Assert.Null(opened);
        await AssertDisposed(candidate);
    }

    [Fact]
    public async Task TheLauncherTransfersOneSessionAndKeepsNoOwnershipAfterOpeningTheViewer()
    {
        await using var launcher = new ViewerConnection();
        await using var first = new RfbSession(new("host", "user"));
        await using var duplicate = new RfbSession(new("host", "user"));
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new List<RfbSession>();
        var connecting = launcher.ConnectAsync(first, _ => handshake.Task, opened.Add);

        Assert.False(await launcher.ConnectAsync(duplicate, _ => Task.CompletedTask, opened.Add));
        await AssertDisposed(duplicate);
        handshake.SetResult();
        Assert.True(await connecting);
        Assert.Same(first, Assert.Single(opened));
        await launcher.DisposeAsync();
        // An unconnected test session still rejects reads as uninitialized until its viewer disposes it.
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.ReadMessageAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ClosingWhileAReconnectCompletesDiscardsTheLateSession()
    {
        await using var first = new RfbSession(new("host", "user"));
        await using var next = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken attempt = default;
        var reconnect = connection.ReconnectAsync(next, ct =>
        {
            attempt = ct;
            return handshake.Task;
        }, _ => Assert.Fail("A closed viewer must not start a reader."));

        await connection.DisposeAsync();
        Assert.True(attempt.IsCancellationRequested);
        handshake.SetResult();
        await reconnect;
        Assert.Null(connection.Current);
        await AssertDisposed(next);
    }

    [Fact]
    public async Task FailedViewerStartupDoesNotPublishItsPartiallyAttachedSession()
    {
        await using var first = new RfbSession(new("host", "user"));
        await using var next = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connection.ReconnectAsync(next, _ => Task.CompletedTask, _ => throw new InvalidOperationException("Attach failed.")));

        Assert.Null(connection.Current);
        await AssertDisposed(first);
        await AssertDisposed(next);
    }

    [Fact]
    public async Task ReconnectReleasesThePreviousSessionAndCloseReleasesTheReplacement()
    {
        await using var first = new RfbSession(new("host", "user"));
        await using var next = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        await connection.ReconnectAsync(next, _ => Task.CompletedTask, _ => { });

        Assert.Same(next, connection.Current);
        Assert.False(connection.Stopping.IsCancellationRequested);
        await AssertDisposed(first);
        await connection.DisposeAsync();
        Assert.True(connection.Stopping.IsCancellationRequested);
        Assert.Null(connection.Current);
        await AssertDisposed(next);
    }

    [Fact]
    public async Task AFailedHandshakeReleasesTheCandidateAndAllowsAnotherAttempt()
    {
        await using var first = new RfbSession(new("host", "user"));
        await using var failed = new RfbSession(new("host", "user"));
        await using var next = new RfbSession(new("host", "user"));
        await using var connection = new ViewerConnection(first);
        var error = new IOException("The peer closed the connection.");
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() =>
            connection.ReconnectAsync(failed, _ => Task.FromException(error), _ => Assert.Fail("A failed handshake cannot start a viewer."))));
        await AssertDisposed(failed);

        await connection.ReconnectAsync(next, _ => Task.CompletedTask, _ => { });
        Assert.Same(next, connection.Current);
    }

    private static Task AssertDisposed(RfbSession session) =>
        Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadMessageAsync(TestContext.Current.CancellationToken));
}
