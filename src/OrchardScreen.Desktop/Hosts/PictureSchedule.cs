namespace OrchardScreen.Desktop.Hosts;

/// <summary>One UI timer per window. Capture only after the previous encode has finished, and never
/// restart an old session's timer if the viewer reconnected while encoding.</summary>
internal sealed class PictureSchedule(Action<TimeSpan> schedule, Action stop, Func<ScreenPictures.Writer, Task> capture)
{
    internal static readonly TimeSpan First = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Next = TimeSpan.FromSeconds(30);
    private ScreenPictures.Writer? current;

    internal void Start(ScreenPictures.Writer? writer)
    {
        Stop();
        current = writer;
        if (writer != null) schedule(First);
    }

    internal void Stop()
    {
        stop();
        current?.Dispose();
        current = null;
    }

    internal async Task TickAsync()
    {
        stop();
        if (current is not { } writer) return;
        try
        {
            if (writer.CanCapture()) await capture(writer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException) { }
        finally
        {
            if (writer == current && writer.IsActive) schedule(Next);
        }
    }
}
