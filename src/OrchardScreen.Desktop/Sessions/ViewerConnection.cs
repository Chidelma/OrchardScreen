using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Sessions;

// The window owns pending connections until its UI accepts them. All calls run on its UI context.
internal sealed class ViewerConnection : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? attempt;
    internal SessionScope? Scope { get; private set; }
    public RfbSession? Current => Scope?.Session;
    private Task ending = Task.CompletedTask;
    public CancellationToken Stopping { get; }
    public bool IsConnecting => attempt is not null;

    public ViewerConnection(RfbSession? session = null)
    {
        Scope = session is null ? null : new(session);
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
            if (!accepted)
            {
                if (Current == next) await EndSession();
                else await next.DisposeAsync();
            }
        }
    }

    public async Task ReconnectAsync(RfbSession next, Func<CancellationToken, Task> connect, Action<RfbSession> start)
    {
        // The handshake timeout starts once the old session has finished closing.
        try { await FinishEnding(); }
        catch
        {
            await next.DisposeAsync();
            throw;
        }
        await ConnectAsync(next, connect, session =>
        {
            Scope = new(session);
            start(session);
        });
    }

    internal Task EndSession()
    {
        if (Scope is { } scope)
        {
            Scope = null;
            ending = scope.CloseAsync();
        }
        return ending;
    }

    // A failed close is reported to one caller; later reconnects do not repeat it.
    private async Task FinishEnding()
    {
        var closing = EndSession();
        try { await closing; }
        finally { if (ending == closing) ending = Task.CompletedTask; }
    }

    public ValueTask DisposeAsync()
    {
        if (!Stopping.IsCancellationRequested)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
        return new(FinishEnding());
    }
}
