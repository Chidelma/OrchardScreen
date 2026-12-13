using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using OrchardScreen.Client;
using OrchardScreen.Linux.Clipboard;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Linux.Tests;

/// <summary>Runs Avalonia's headless clipboard on its own UI thread; the test thread plays the clipboard worker.</summary>
[Collection("Avalonia headless")]
public sealed class LinuxClipboardTests : IDisposable
{
    private readonly HeadlessUnitTestSession ui = HeadlessUnitTestSession.StartNew(typeof(LinuxClipboardTests));
    private readonly IClipboard clipboard;
    private readonly SessionThread thread;

    /// <summary>The headless session's thread; Avalonia's own check says true on every thread in a session.</summary>
    private sealed class SessionThread(HeadlessUnitTestSession session, int id) : IUiThread
    {
        public bool IsCurrent => Environment.CurrentManagedThreadId == id;
        // Continuations leave the session thread, so a test never ends up disposing the session from inside it.
        public Task<T> Run<T>(Func<Task<T>> work)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Dispatch(work, CancellationToken.None).ContinueWith(done =>
            {
                if (done.IsFaulted) result.TrySetException(done.Exception!.InnerExceptions);
                else if (done.IsCanceled) result.TrySetCanceled();
                else result.TrySetResult(done.Result);
            }, TaskScheduler.Default);
            return result.Task;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    public LinuxClipboardTests()
    {
        (clipboard, int id) = ui.Dispatch(() =>
        {
            var window = new Window();
            window.Show();
            return (window.Clipboard!, Environment.CurrentManagedThreadId);
        }, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        thread = new(ui, id);
    }

    private T OnUi<T>(Func<Task<T>> work, CancellationToken ct) => ui.Dispatch(work, ct).GetAwaiter().GetResult();

    [Fact(Timeout = 10000)]
    public void AMacCopyIsFetchedOnlyWhenALinuxAppPastes()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        int renders = 0;
        linux.RenderRequested = flavor => Task.Run(() =>
        {
            Interlocked.Increment(ref renders);
            linux.Render(flavor, new WindowsContent("one\r\ntwo", null));
        });
        linux.Refresh();
        uint before = linux.Sequence;

        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: false, before));
        Assert.True(linux.Owned);
        Assert.Equal(0, renders);

        Assert.Equal("one\ntwo", OnUi(() => clipboard.TryGetTextAsync(), ct));
        Assert.Equal("one\ntwo", OnUi(() => clipboard.TryGetTextAsync(), ct));
        Assert.Equal(1, renders);
        Assert.False(linux.Refresh());
        Assert.True(linux.Owned);
    }

    [Fact(Timeout = 10000)]
    public void AnotherAppsCopyEndsTheMacCopyAndCanBeRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        linux.Refresh();
        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: false, linux.Sequence));
        uint published = linux.Sequence;

        OnUi(async () => { await clipboard.SetTextAsync("from linux"); return true; }, ct);

        Assert.True(linux.Refresh());
        Assert.False(linux.Owned);
        Assert.NotEqual(published, linux.Sequence);
        var read = linux.Read(linux.Sequence);
        Assert.Equal((ClipboardClass.Text, "from linux"), (read?.Class, read?.Text));
        Assert.Null(linux.Read(linux.Sequence + 1));
    }

    [Fact(Timeout = 10000)]
    public void AnUnchangedLinuxCopyIsNotCountedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        OnUi(async () => { await clipboard.SetTextAsync("same"); return true; }, ct);
        linux.Refresh();
        uint sequence = linux.Sequence;

        Assert.False(linux.Refresh());
        Assert.Equal(sequence, linux.Sequence);
        OnUi(async () => { await clipboard.SetTextAsync("changed"); return true; }, ct);
        linux.Refresh();
        Assert.Equal(sequence + 1, linux.Sequence);
    }

    [Fact(Timeout = 10000)]
    public void PasswordsCarryTheHintAndHintedLinuxCopiesStayOnThisPc()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        linux.Refresh();
        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: true, linux.Sequence));
        Assert.Contains(MacClipboardTransfer.PasswordHint, OnUi(() => clipboard.GetDataFormatsAsync(), ct));

        OnUi(async () =>
        {
            var item = new DataTransferItem();
            item.SetText("hunter2");
            item.Set(MacClipboardTransfer.PasswordHint, "secret"u8.ToArray());
            var data = new DataTransfer();
            data.Add(item);
            await clipboard.SetDataAsync(data);
            return true;
        }, ct);
        Assert.True(linux.Refresh());
        Assert.Equal((ClipboardClass.Secret, null), (linux.Read(linux.Sequence)?.Class, linux.Read(linux.Sequence)?.Text));
    }

    [Fact(Timeout = 10000)]
    public void ARenderAfterTheMacCopiedAgainInstallsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        linux.RenderRequested = _ => Task.CompletedTask;
        linux.Refresh();
        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: false, linux.Sequence));

        Assert.Null(OnUi(() => clipboard.TryGetTextAsync(), ct));
        Assert.False(linux.Render(ClipboardFlavor.Png, new WindowsContent("text only", null)));
    }

    [Fact(Timeout = 10000)]
    public void ClearingTheMacCopyLeavesALaterLinuxCopyAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        linux.Refresh();
        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: false, linux.Sequence));
        // Another app copies while the viewer is in the background: nothing has called Refresh since.
        OnUi(async () => { await clipboard.SetTextAsync("from linux"); return true; }, ct);

        linux.ClearOwned();

        Assert.False(linux.Owned);
        Assert.Equal("from linux", OnUi(() => clipboard.TryGetTextAsync(), ct));
    }

    [Fact(Timeout = 10000)]
    public void ClearingTheMacCopyEmptiesTheClipboardItStillOwns()
    {
        var ct = TestContext.Current.CancellationToken;
        var linux = new LinuxClipboard(clipboard, thread);
        linux.RenderRequested = _ => Task.CompletedTask;
        linux.Refresh();
        Assert.True(linux.Publish(ClipboardFlavor.Text, concealed: false, linux.Sequence));

        linux.ClearOwned();

        Assert.Empty(OnUi(() => clipboard.GetDataFormatsAsync(), ct));
    }

    public void Dispose() => ui.Dispose();
}
