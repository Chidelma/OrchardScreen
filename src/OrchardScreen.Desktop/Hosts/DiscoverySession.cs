using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Desktop.Hosts;

/// <summary>The launcher calls Start and StopAsync from its UI thread. Each completed round
/// publishes both card lists together on a worker thread.</summary>
internal sealed class DiscoverySession(
    Func<CancellationToken, Task<IReadOnlyList<NearbyMac>>> nearby,
    Func<CancellationToken, Task<IReadOnlyList<NearbyMac>>> tailscale,
    TimeSpan interval)
{
    private CancellationTokenSource? stop;
    private Task running = Task.CompletedTask;

    internal DiscoverySession() : this(ct => NearbyMacBrowser.BrowseAsync(NearbyMacBrowser.AnswerWindow, ct),
        TailscaleMacFinder.FindAsync, TimeSpan.FromSeconds(30)) { }

    internal event Action<IReadOnlyList<NearbyMac>, IReadOnlyList<NearbyMac>>? Changed;

    internal void Start()
    {
        if (stop is not null) return;
        stop = new();
        var token = stop.Token;
        var previous = running;
        running = Task.Run(async () =>
        {
            await previous;
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var lists = await Task.WhenAll(Round(nearby, token), Round(tailscale, token));
                    token.ThrowIfCancellationRequested();
                    Changed?.Invoke(lists[0], TailscaleMacFinder.Without(lists[1], lists[0]));
                    if (!await timer.WaitForNextTickAsync(token)) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    // Without a usable network the launcher still works by address; the next round tries again.
    private static async Task<IReadOnlyList<NearbyMac>> Round(Func<CancellationToken, Task<IReadOnlyList<NearbyMac>>> find,
        CancellationToken ct)
    {
        try { return await find(ct); }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested) { return []; }
    }

    internal async Task StopAsync()
    {
        var stopping = stop;
        var work = running;
        stop = null;
        stopping?.Cancel();
        try { await work; }
        finally { stopping?.Dispose(); }
    }
}
