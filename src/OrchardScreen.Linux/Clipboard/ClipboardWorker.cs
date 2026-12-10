using System.Collections.Concurrent;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>The one thread that runs every call into the shared clipboard state, as the Windows app's clipboard
/// window thread does. Work may block this thread while it waits for the Mac or for the UI thread, never the reverse.</summary>
internal sealed class ClipboardWorker
{
    private readonly BlockingCollection<Action> queue = [];
    private readonly Thread thread;

    public ClipboardWorker()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "OrchardScreen clipboard" };
        thread.Start();
    }

    public bool IsCurrent => Thread.CurrentThread == thread;

    public Task Invoke(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            queue.Add(() =>
            {
                try
                {
                    work();
                    done.TrySetResult();
                }
                catch (Exception error) { done.TrySetException(error); }
            });
        }
        catch (InvalidOperationException) { done.TrySetException(new ObjectDisposedException(nameof(ClipboardWorker))); }
        return done.Task;
    }

    private void Run()
    {
        foreach (var work in queue.GetConsumingEnumerable()) work();
    }

    /// <summary>Finishes the queued work, then ends the thread.</summary>
    public Task Stop()
    {
        queue.CompleteAdding();
        return Task.Run(thread.Join);
    }
}
