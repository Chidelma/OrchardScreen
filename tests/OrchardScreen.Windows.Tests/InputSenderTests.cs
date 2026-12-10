using System.Security.Cryptography;
using OrchardScreen.Client;
using OrchardScreen.Client.Tests;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows.Tests;

public class InputSenderTests
{
    [Fact(Timeout = 20000)]
    public async Task InputQueuedBehindAWriteThePeerNeverReadsEndsWhenTheSessionCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = await StalledPeer.Start(ct);
        var push = peer.Session.PublishClipboardAsync(new PasteboardItem[] { new("public.png", RandomNumberGenerator.GetBytes(8 << 20)) }, true, ct).AsTask();
        await Task.Delay(1000, ct);
        Assert.False(push.IsCompleted);
        var sender = new InputSender(peer.Session, () => default);
        sender.Queue.Add(new(InputKind.Key, 0, 0, 0, 0x61, false));
        var written = sender.Close();
        await Task.Delay(500, ct);
        Assert.False(written.IsCompleted);
        await peer.Session.DisposeAsync();
        await written.WaitAsync(TimeSpan.FromSeconds(2), ct);
    }
}
