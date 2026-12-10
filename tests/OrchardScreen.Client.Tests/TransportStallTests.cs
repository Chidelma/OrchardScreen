using System.Security.Cryptography;
using OrchardScreen.Client;

namespace OrchardScreen.Client.Tests;

// A peer that stops reading leaves writes blocked until the session closes the socket.
public class TransportStallTests
{
    private static async Task Blocked(Func<long> progress, Task task, CancellationToken ct)
    {
        long before;
        do { before = progress(); await Task.Delay(500, ct); } while (progress() != before);
        Assert.False(task.IsCompleted);
    }

    [Fact(Timeout = 20000)]
    public async Task DisposeEndsAClipboardPushBlockedOnTheSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = await StalledPeer.Start(ct);
        var push = peer.Session.PublishClipboardAsync([new("public.png", RandomNumberGenerator.GetBytes(8 << 20))], true, ct).AsTask();
        await Task.Delay(1000, ct);
        Assert.False(push.IsCompleted);
        await peer.Session.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => push.WaitAsync(TimeSpan.FromSeconds(2), ct));
    }

    [Fact(Timeout = 20000)]
    public async Task DisposeEndsAnUploadBlockedOnTheSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = await StalledPeer.Start(ct);
        var data = RandomNumberGenerator.GetBytes(8 << 20);
        long sent = 0;
        var upload = peer.Session.UploadAsync("/tmp", [new(0, "big.bin", false, data.Length, null, null, null, null, null,
            () => new MemoryStream(data))], p => Volatile.Write(ref sent, p.BytesSent), ct);
        await Blocked(() => Volatile.Read(ref sent), upload, ct);
        await peer.Session.DisposeAsync();
        var result = await upload.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(UploadStatus.Disconnected, result.Status);
    }
}
