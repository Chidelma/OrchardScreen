using System.Net;
using System.Threading.Channels;
using OrchardScreen.Client.Discovery;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

public class DiscoverySessionTests
{
    private static readonly NearbyMac Nearby = new("Desk", "desk.local", 5900, [IPAddress.Loopback]);
    private static readonly NearbyMac Tailnet = new("Studio", "studio.tail.ts.net", 5900, [IPAddress.Parse("100.64.0.1")], NearbySource.Tailscale);

    [Fact(Timeout = 10000)]
    public async Task ReplacesBothListsWhenARoundFinishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var updates = Channel.CreateUnbounded<(IReadOnlyList<NearbyMac> Local, IReadOnlyList<NearbyMac> Tailnet)>();
        int round = 0;
        var session = new DiscoverySession(_ => Task.FromResult<IReadOnlyList<NearbyMac>>(++round == 1 ? [Nearby] : []),
            _ => Task.FromResult<IReadOnlyList<NearbyMac>>([Nearby with { Source = NearbySource.Tailscale }, Tailnet]),
            TimeSpan.FromMilliseconds(10));
        session.Changed += (local, tailnet) => updates.Writer.TryWrite((local, tailnet));
        session.Start();
        try
        {
            var first = await updates.Reader.ReadAsync(ct);
            Assert.Equal([Nearby], first.Local);
            Assert.Equal([Tailnet], first.Tailnet);
            var next = await updates.Reader.ReadAsync(ct);
            Assert.Empty(next.Local);
            Assert.Equal(2, next.Tailnet.Count);
        }
        finally { await session.StopAsync(); }
    }

    [Fact(Timeout = 10000)]
    public async Task RapidReopenWaitsForTheHiddenRoundToStop()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int rounds = 0;
        var session = new DiscoverySession(async token =>
        {
            Assert.True(Thread.CurrentThread.IsThreadPoolThread);
            if (Interlocked.Increment(ref rounds) == 1)
            {
                using var registration = token.Register(() => cancelled.SetResult());
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }
            return [];
        }, _ =>
        {
            Assert.True(Thread.CurrentThread.IsThreadPoolThread);
            return Task.FromResult<IReadOnlyList<NearbyMac>>([]);
        }, TimeSpan.FromDays(1));
        session.Changed += (_, _) => published.SetResult();
        session.Start();
        await entered.Task.WaitAsync(ct);
        var stopping = session.StopAsync();
        session.Start();
        await cancelled.Task.WaitAsync(ct);
        Assert.False(stopping.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref rounds));
        release.SetResult();
        await stopping;
        await published.Task.WaitAsync(ct);
        await session.StopAsync();
        Assert.Equal(2, rounds);
    }

    [Fact(Timeout = 10000)]
    public async Task AFailedRoundDoesNotEndDiscovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var updates = Channel.CreateUnbounded<IReadOnlyList<NearbyMac>>();
        int round = 0;
        var session = new DiscoverySession(_ => Interlocked.Increment(ref round) == 1
                ? throw new System.Net.NetworkInformation.NetworkInformationException()
                : Task.FromResult<IReadOnlyList<NearbyMac>>([Nearby]),
            _ => Task.FromResult<IReadOnlyList<NearbyMac>>([]), TimeSpan.FromMilliseconds(10));
        session.Changed += (local, _) => updates.Writer.TryWrite(local);
        session.Start();
        try
        {
            // The failed round shows no Macs; the next one finds them.
            Assert.Empty(await updates.Reader.ReadAsync(ct));
            Assert.Equal([Nearby], await updates.Reader.ReadAsync(ct));
        }
        finally { await session.StopAsync(); }
        session.Start();
        Assert.Equal([Nearby], await updates.Reader.ReadAsync(ct));
        await session.StopAsync();
    }
}
