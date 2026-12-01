using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Sessions;

// The window owns pending connections until its UI accepts them. All calls run on its UI context.
internal sealed class ViewerConnection : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? attempt;
    public RfbSession? Current { get; private set; }
    public CancellationToken Stopping { get; }
    public bool IsConnecting => attempt is not null;

    public ViewerConnection(RfbSession? session = null)
    {
        Current = session;
        Stopping = lifetime.Token;
    }

    public void CancelConnect() => attempt?.Cancel();

    public async Task<bool> ConnectAsync(RfbSession next, Func<CancellationToken, Task> connect, Action<RfbSession> accept)
    {
        if (IsConnecting || Stopping.IsCancellationRequested)
        {
            await next.DisposeAsync();
            return false;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Stopping);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        attempt = cancel;
        bool accepted = false;
        try
        {
            await connect(timeout.Token);
            // Cancel and close may have run while the completed handshake was waiting for the UI.
            timeout.Token.ThrowIfCancellationRequested();
            accept(next);
            accepted = true;
            return true;
        }
        catch (Exception) when (cancel.IsCancellationRequested) { return false; }
        finally
        {
            attempt = null;
            if (!accepted) await next.DisposeAsync();
        }
    }

    public async Task ReconnectAsync(RfbSession next, Func<CancellationToken, Task> connect, Action<RfbSession> start)
    {
        var previous = Current;
        bool connected = await ConnectAsync(next, connect, session =>
        {
            start(session);
            Stopping.ThrowIfCancellationRequested();
            Current = session;
        });
        if (connected && previous is not null) await previous.DisposeAsync();
    }

    public ValueTask DisposeAsync()
    {
        if (Stopping.IsCancellationRequested) return ValueTask.CompletedTask;
        var previous = Current;
        Current = null;
        lifetime.Cancel();
        lifetime.Dispose();
        return previous?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
