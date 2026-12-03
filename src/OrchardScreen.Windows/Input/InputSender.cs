using System.IO;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;

namespace OrchardScreen.Windows.Input;

// One consumer keeps keys, button transitions, scroll events and moves in order.
internal sealed class InputSender : IDisposable
{
    private readonly RfbSession session;
    private readonly Task worker;
    public InputQueue Queue { get; }

    public InputSender(RfbSession session)
    {
        this.session = session;
        Queue = new();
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
                else if (m.Kind == InputKind.DragEnter)
                {
                    // Too many names for one pasteboard: the drag doesn't start, and the drop times out as not accepted.
                    try { await session.SendDragEnterAsync(m.DragId, m.Items).ConfigureAwait(false); }
                    catch (ArgumentException) { }
                }
                else if (m.Kind == InputKind.DragCancel) await session.SendDragCancelAsync(m.DragId).ConfigureAwait(false);
                else
                {
                    var input = session.InputSize;
                    try { await SendPointer(m, input).ConfigureAwait(false); }
                    // The Mac changed its logical input bounds after this event was clamped.
                    catch (ArgumentOutOfRangeException) when (session.InputSize != input)
                    {
                        await SendPointer(m, session.InputSize).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // The session read loop owns disconnect reporting.
        }
    }

    private ValueTask SendPointer(InputMessage m, (int Width, int Height) input)
    {
        int x = Math.Clamp(m.X, 0, input.Width - 1), y = Math.Clamp(m.Y, 0, input.Height - 1);
        if (m.Kind == InputKind.DragMove) return session.SendDragPointerAsync(x, y, m.Buttons);
        if (m.Kind == InputKind.Wheel)
            return session.SendScrollAsync(x, y, m.Buttons, m.Scroll.X, m.Scroll.Y, m.Scroll.Unit, m.RefreshDragPosition);
        return session.SendPointerAsync(x, y, m.Buttons);
    }

    public void Dispose()
    {
        Queue.Add(new(InputKind.End, 0, 0, 0, 0, false));
        worker.GetAwaiter().GetResult();
    }
}
