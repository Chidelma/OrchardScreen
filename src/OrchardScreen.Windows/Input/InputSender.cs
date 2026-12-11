using System.IO;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;

namespace OrchardScreen.Windows.Input;

// One consumer keeps keys, button transitions, scroll events and moves in order.
internal sealed class InputSender
{
    private readonly RfbSession session;
    private readonly FileTransfers? transfers;
    private readonly Func<PresentationRegion> presentedRegion;
    private readonly Task worker;
    public InputQueue Queue { get; }

    public InputSender(RfbSession session, Func<PresentationRegion> presentedRegion, FileTransfers? transfers = null)
    {
        this.session = session;
        this.transfers = transfers;
        this.presentedRegion = presentedRegion;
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
                else if (m.Kind == InputKind.DragCancel) await session.SendDragCancelAsync(m.DragId).ConfigureAwait(false);
                else if (m.Global is { } point)
                {
                    ValueTask write;
                    try { write = SendGlobal(m, point); }
                    // A global message can outlive the combined coordinates it requires.
                    catch (InvalidOperationException error) when (error is not ObjectDisposedException) { continue; }
                    await write.ConfigureAwait(false);
                }
                // A plain move from a superseded picture is dropped. Button, wheel and drag events still go out
                // where the user aimed in the picture they saw, so a press already sent always gets its release.
                else if (m.Kind == InputKind.DragMove && m.DragId != 0)
                {
                    bool writable = m.Region.LogicalWidth > 0;
                    if (writable) await SendPointer(m).ConfigureAwait(false);
                    transfers?.OnRelease(m.DragId, written: writable);
                }
                else if (m.Region.LogicalWidth <= 0 || m.Kind == InputKind.Move && m.Region != presentedRegion()) continue;
                else if (m.Kind == InputKind.DragEnter)
                {
                    // Too many names for one pasteboard: the drag doesn't start, and the drop times out as not accepted.
                    try { await session.SendDragEnterAsync(m.DragId, m.Items).ConfigureAwait(false); }
                    catch (ArgumentException) { }
                }
                else await SendPointer(m).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // The session read loop owns disconnect reporting.
        }
        finally { transfers?.Detach(); }
    }

    private ValueTask SendGlobal(InputMessage m, GlobalPoint point) => m.Kind switch
    {
        InputKind.Wheel => session.SendGlobalScrollAsync(point, m.Buttons, m.Scroll.X, m.Scroll.Y, m.Scroll.Unit, m.RefreshDragPosition),
        InputKind.DragMove => session.SendGlobalDragPointerAsync(point, m.Buttons),
        _ => session.SendGlobalPointerAsync(point, m.Buttons)
    };

    private ValueTask SendPointer(InputMessage m)
    {
        if (m.Kind == InputKind.DragMove) return session.SendDragPointerAsync(m.X, m.Y, m.Buttons, region: m.Region);
        if (m.Kind == InputKind.Wheel)
            return session.SendScrollAsync(m.X, m.Y, m.Buttons, m.Scroll.X, m.Scroll.Y, m.Scroll.Unit, m.RefreshDragPosition, region: m.Region);
        return session.SendPointerAsync(m.X, m.Y, m.Buttons, region: m.Region);
    }

    /// <summary>Ends the queue after the messages already added. The task completes once they are written.</summary>
    public Task Close()
    {
        Queue.Add(new(InputKind.End, 0, 0, 0, 0, false));
        return worker;
    }
}
