using Avalonia.Input;
using Avalonia.Platform.Storage;
using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Linux;

internal sealed partial class RemoteView
{
    // File copy: dropped files and folders go to where they land on the Mac, through the shared upload queue.
    private DropDrag? drop;
    // The files of the drag now over the view, still being read; X11 learns whether a drop is welcome only from
    // the answer to each position, so the view says yes while they're read and the drop waits for them.
    private Task<UploadSource[]>? selecting;
    private FileTransfers? transfers;
    private int dragGeneration;
    public event Action<FileTransferState?>? TransferChanged;
    public event Action<FileTransferResult>? TransferCompleted;
    public event Action? DropRefused;

    public void CancelTransfers() => transfers?.Cancel();

    private async void OnDragEnter(object? source, DragEventArgs e)
    {
        int generation = ++dragGeneration;
        selecting = null;
        e.DragEffects = DragDropEffects.None;
        if (drop is null || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items) return;
        if (session?.CanReceiveFiles != true)
        {
            DropRefused?.Invoke();
            return;
        }
        var target = drop;
        // Only files on this computer can be read; items from a remote or virtual location have no path.
        var paths = items.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 0) return;
        // A slow or sleeping drive must not stall the UI thread.
        var pending = selecting = SelectAsync(paths);
        e.DragEffects = Inside(e) ? DragDropEffects.Copy : DragDropEffects.None;
        var selected = await pending;
        // A newer drag, a drop, or a detach and reattach happened meanwhile.
        if (generation != dragGeneration || target != drop) return;
        selecting = null;
        target.Enter(selected);
    }

    private static async Task<UploadSource[]> SelectAsync(string[] paths)
    {
        try { return await Task.Run(() => UploadSources.Select(paths)); }
        catch (Exception error) when (UploadSources.IsSourceError(error)) { return []; }
    }

    private bool Inside(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        return InputView().Map(position.X, position.Y, clamp: false, out _, out _);
    }

    private void OnDragOver(object? source, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.None;
        if (drop is { Accepting: true }) DragAt(e);
        else if (selecting is not null && Inside(e)) e.DragEffects = DragDropEffects.Copy;
    }

    private void DragAt(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        var view = InputView();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        e.DragEffects = inside ? DragDropEffects.Copy : DragDropEffects.None;
        drop!.Over(inside, x, y, view.Region);
    }

    private async void OnDrop(object? source, DragEventArgs e)
    {
        int generation = ++dragGeneration;
        var pending = selecting;
        selecting = null;
        if (drop is not { } target) return;
        var position = e.GetPosition(this);
        var view = InputView();
        bool inside = view.Map(position.X, position.Y, clamp: false, out int x, out int y);
        if (target.Accepting || pending is null || !inside)
        {
            e.DragEffects = inside && target.Accepting ? DragDropEffects.Copy : DragDropEffects.None;
            target.Drop(inside, x, y, view.Region);
            return;
        }
        // Dropped before the files were read: send the drop where it landed once they are.
        e.DragEffects = DragDropEffects.Copy;
        var selected = await pending;
        if (generation != dragGeneration || target != drop) return;
        if (target.Enter(selected)) target.Drop(true, x, y, view.Region);
    }
}
