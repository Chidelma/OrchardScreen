using System.IO;
using RfbDesk.Protocol;

namespace RfbDesk.App.Remote;

// One consumer keeps keys, button transitions, wheel pairs and moves in order.
internal sealed class InputSender : IDisposable
{
    private readonly RfbSession session;
    private readonly Task worker;
    private readonly PerfCounters? perf;
    public InputQueue Queue { get; }

    public InputSender(RfbSession session, PerfCounters? perf)
    {
        this.session = session;
        this.perf = perf;
        Queue = new(measure: perf is not null);
        worker = Task.Run(Send);
    }

    private async Task Send()
    {
        try
        {
            while (true)
            {
                var m = await Queue.Next().ConfigureAwait(false);
                if (m.Kind == InputKind.End) return;
                if (m.Kind == InputKind.Key)
                    await session.SendKeyAsync(m.Symbol, m.Down).ConfigureAwait(false);
                else
                {
                    var frame = session.Framebuffer;
                    try
                    {
                        await session.SendPointerAsync(Math.Min(m.X, frame.Width - 1),
                            Math.Min(m.Y, frame.Height - 1), m.Buttons).ConfigureAwait(false);
                    }
                    catch (ArgumentOutOfRangeException) when (session.Framebuffer != frame)
                    {
                        // The reader resized between reading Framebuffer and the send validation.
                        var resized = session.Framebuffer;
                        await session.SendPointerAsync(Math.Min(m.X, resized.Width - 1),
                            Math.Min(m.Y, resized.Height - 1), m.Buttons).ConfigureAwait(false);
                    }
                }
                perf?.Written(m);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // The session read loop owns disconnect reporting.
        }
    }

    public void Dispose()
    {
        Queue.Add(new(InputKind.End, 0, 0, 0, 0, false));
        worker.GetAwaiter().GetResult();
    }
}
