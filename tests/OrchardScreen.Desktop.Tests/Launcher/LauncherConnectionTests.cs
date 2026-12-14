using OrchardScreen.Client;
using OrchardScreen.Desktop.Launcher;

namespace OrchardScreen.Desktop.Tests;

public class LauncherConnectionTests
{
    [Fact]
    public async Task WritingUsageAfterTheWindowOpensCannotDisposeItsSession()
    {
        await using var launcher = new LauncherConnection();
        await using var candidate = new RfbSession(new("host", "user"));
        RfbSession? window = null;
        var recorded = false;
        void RecordUsage()
        {
            recorded = true;
            throw new IOException("Settings file cannot be written.");
        }
        Assert.True(await launcher.OpenAsync(candidate, _ => Task.CompletedTask, session => window = session, RecordUsage));
        Assert.True(recorded);
        Assert.Same(candidate, window);
        await launcher.DisposeAsync();
        // The stand-in session was never connected. Disposing it would instead throw ObjectDisposedException.
        await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.ReadMessageAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedWindowCreationReleasesCandidateAndDoesNotCountAsUsage()
    {
        await using var launcher = new LauncherConnection();
        await using var candidate = new RfbSession(new("host", "user"));
        bool recorded = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.OpenAsync(candidate,
            _ => Task.CompletedTask, _ => throw new InvalidOperationException("Viewer failed."), () => recorded = true));
        Assert.False(recorded);
        Assert.False(launcher.IsConnecting);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => candidate.ReadMessageAsync(TestContext.Current.CancellationToken));
    }
}
