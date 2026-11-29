using System.IO;
using RfbDesk.Client;
using RfbDesk.Viewer.Diagnostics;
using RfbDesk.Viewer.Input;

namespace RfbDesk.Windows.Input;

// One consumer keeps keys, button transitions, wheel runs and moves in order.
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
                if (m.Kind == InputKind.Key) await session.SendKeyAsync(m.Symbol, m.Down).ConfigureAwait(false);
                else
                {
                    var frame = session.Framebuffer;
                    try { await SendPointer(m, frame).ConfigureAwait(false); }
                    // The reader resized between reading Framebuffer and the send validation.
                    catch (ArgumentOutOfRangeException) when (session.Framebuffer != frame)
                    {
                        await SendPointer(m, session.Framebuffer).ConfigureAwait(false);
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

    private ValueTask SendPointer(InputMessage m, Framebuffer frame)
    {
        int x = Math.Min(m.X, frame.Width - 1), y = Math.Min(m.Y, frame.Height - 1);
        return m.Kind == InputKind.Wheel ? session.SendScrollAsync(x, y, m.Buttons, m.Steps)
            : session.SendPointerAsync(x, y, m.Buttons);
    }

    public void Dispose()
    {
        Queue.Add(new(InputKind.End, 0, 0, 0, 0, false));
        worker.GetAwaiter().GetResult();
    }
}
