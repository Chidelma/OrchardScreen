using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Linux.Tests;

public class CredentialStoreTests
{
    // A read can wait a minute for the keyring to be unlocked, e.g. for an Edit the user then cancelled. A Forget made
    // meanwhile must not wait behind it, since quitting waits only for changes.
    [Fact]
    public async Task ForgetDoesNotWaitForAPendingRead()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Needs a shell script on PATH.");
            return;
        }
        string directory = Directory.CreateTempSubdirectory("orchard-keyring").FullName;
        string cleared = Path.Combine(directory, "cleared");
        string tool = Path.Combine(directory, "secret-tool");
        File.WriteAllText(tool, $"#!/bin/sh\ncase \"$1\" in\n  lookup) sleep 30 ;;\n  clear) touch '{cleared}' ;;\nesac\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", $"{directory}:{path}");
        try
        {
            // If the fake tool were gone, a real keyring would still hold no login for this made-up Mac.
            var host = new SavedHost($"{Guid.NewGuid():N}.invalid", 5900, "test", DateTimeOffset.UnixEpoch);
            _ = CredentialStore.ReadAsync(host);
            await CredentialStore.DeleteAsync(host).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await CredentialStore.Changes.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(File.Exists(cleared));
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }
}
