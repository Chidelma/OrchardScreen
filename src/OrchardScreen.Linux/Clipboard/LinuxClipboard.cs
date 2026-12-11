using System.Security.Cryptography;
using Avalonia.Input;
using Avalonia.Input.Platform;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>The Linux clipboard in the terms the shared clipboard state uses for Windows. Linux has no clipboard
/// sequence number or change event, so this keeps its own: <see cref="Refresh"/> reads the clipboard, and counts a
/// new copy when the content differs or another app took the clipboard over. Every method except the lazy render
/// path runs on the clipboard worker; Avalonia's clipboard is used on the UI thread, which never waits for the worker.</summary>
internal sealed class LinuxClipboard(IClipboard clipboard, IUiThread? uiThread = null) : IWindowsClipboard
{
    private readonly IUiThread ui = uiThread ?? AvaloniaUiThread.Instance;
    internal static readonly DataFormat<byte[]> OwnerFormat = DataFormat.CreateBytesApplicationFormat("dev.orchardscreen.owner");
    private readonly Lock gate = new();
    private uint sequence = 1;
    private bool owned;
    private string? signature;
    private MacClipboardTransfer? published;
    private readonly Dictionary<ClipboardFlavor, TaskCompletionSource<object?>> pending = [];

    /// <summary>Asks the shared state to render a format on the worker; set by <see cref="LinuxClipboardSync"/>.</summary>
    public Func<ClipboardFlavor, Task>? RenderRequested { get; set; }

    public uint Sequence { get { lock (gate) return sequence; } }
    public bool Owned { get { lock (gate) return owned; } }
    private sealed record ClipboardRead(bool Ours, string Signature);

    /// <summary>Reads the clipboard; returns true when another app replaced the Mac's copy.</summary>
    public bool Refresh()
    {
        var read = OnUi(ReadState);
        lock (gate)
        {
            if (read.Ours) return false;
            bool lost = owned;
            if (lost) (owned, published) = (false, null);
            if (lost || read.Signature != signature) sequence++;
            signature = read.Signature;
            return lost;
        }
    }

    private async Task<ClipboardRead> ReadState()
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return new(false, "");
        var formats = data.Formats;
        if (formats.Contains(OwnerFormat) && await data.TryGetValueAsync(OwnerFormat) is { } id)
        {
            MacClipboardTransfer? current;
            lock (gate) current = published;
            if (current is not null && id.AsSpan().SequenceEqual(current.Id)) return new(true, "");
        }
        string? text = formats.Contains(DataFormat.Text) ? await data.TryGetTextAsync() : null;
        byte[]? png = text is null && formats.Contains(MacClipboardTransfer.Png) ? await data.TryGetValueAsync(MacClipboardTransfer.Png) : null;
        string digest = Convert.ToHexString(SHA256.HashData(text is not null ? System.Text.Encoding.UTF8.GetBytes(text) : png ?? []));
        return new(false, $"{string.Join(',', formats)}|{digest}");
    }

    /// <summary>The copy as the shared state pushes it, with the same classes as Windows: a password manager's copy
    /// is secret, and copied files are unsupported, so the Mac gets the reminder to drag them instead.</summary>
    public WindowsSnapshot? Read(uint expectedSequence)
    {
        if (Sequence != expectedSequence || Owned) return null;
        var snapshot = OnUi(() => Snapshot(expectedSequence));
        return Sequence == expectedSequence ? snapshot : null;
    }

    private async Task<WindowsSnapshot?> Snapshot(uint sequence)
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return new(sequence, ClipboardClass.Empty);
        var formats = data.Formats;
        if (formats.Contains(MacClipboardTransfer.PasswordHint)) return new(sequence, ClipboardClass.Secret);
        if (formats.Contains(DataFormat.File)) return new(sequence, ClipboardClass.Unsupported);
        if (formats.Contains(DataFormat.Text))
            return await data.TryGetTextAsync() is { } text ? new(sequence, ClipboardClass.Text, Text: text) : null;
        if (!formats.Contains(MacClipboardTransfer.Png)) return new(sequence, ClipboardClass.Empty);
        if (await data.TryGetValueAsync(MacClipboardTransfer.Png) is not { } png) return null;
        return png.Length > ClipboardFormats.PngLimit
            ? new(sequence, ClipboardClass.Image, OversizedPngBytes: png.Length)
            : new(sequence, ClipboardClass.Image, Png: png);
    }

    public bool Publish(ClipboardFlavor formats, bool concealed, uint expectedSequence)
    {
        lock (gate)
        {
            if (sequence != expectedSequence) return false;
            pending.Clear();
        }
        var transfer = new MacClipboardTransfer(formats, concealed, RequestRender);
        try { OnUi(() => clipboard.SetDataAsync(transfer)); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException) { return false; }
        lock (gate)
        {
            (published, owned) = (transfer, true);
            sequence++;
        }
        return true;
    }

    // Runs on the UI thread when a Linux app pastes; the worker answers through Render.
    private Task<object?> RequestRender(ClipboardFlavor flavor)
    {
        var value = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) pending[flavor] = value;
        var rendering = RenderRequested?.Invoke(flavor) ?? Task.CompletedTask;
        // A render that installed nothing (the Mac copied again, or the fetch failed) answers with no data.
        rendering.ContinueWith(_ => value.TrySetResult(null), TaskScheduler.Default);
        return value.Task;
    }

    public bool Render(ClipboardFlavor format, WindowsContent content)
    {
        if (format == ClipboardFlavor.Dib) return true; // Linux apps take PNG; there is no DIB to offer.
        var value = Value(format, content);
        TaskCompletionSource<object?>? request;
        lock (gate)
        {
            if (!owned || value is null) return false;
            pending.Remove(format, out request);
        }
        request?.TrySetResult(value);
        return true;
    }

    public bool RenderAll(ClipboardFlavor formats, WindowsContent content)
    {
        MacClipboardTransfer? transfer;
        lock (gate) transfer = owned ? published : null;
        if (transfer is null) return false;
        foreach (var format in new[] { ClipboardFlavor.Text, ClipboardFlavor.Png })
            if ((formats & format) != 0 && Value(format, content) is { } value) transfer.Fill(format, value);
        // Lets a clipboard manager keep the copy once this viewer closes.
        try { OnUi(() => clipboard.FlushAsync()); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException) { }
        return true;
    }

    public void ClearOwned()
    {
        MacClipboardTransfer? transfer;
        lock (gate)
        {
            if (!owned) return;
            (transfer, owned, published) = (published, false, null);
        }
        // Another app may have copied since the last Refresh; only the Mac's own copy is cleared.
        try { OnUi(async () => { if (await Holds(transfer)) await clipboard.ClearAsync(); }); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException) { }
    }

    /// <summary>Whether the system clipboard still holds this copy. Runs on the UI thread.</summary>
    private async Task<bool> Holds(MacClipboardTransfer? transfer)
    {
        if (transfer is null) return false;
        using var data = await clipboard.TryGetDataAsync();
        return data is not null && data.Formats.Contains(OwnerFormat) &&
            await data.TryGetValueAsync(OwnerFormat) is { } id && id.AsSpan().SequenceEqual(transfer.Id);
    }

    /// <summary>The value a Linux app receives: text with Linux line endings, or the PNG bytes.</summary>
    private static object? Value(ClipboardFlavor format, WindowsContent content) => format switch
    {
        ClipboardFlavor.Text => content.Text?.Replace("\r\n", "\n"),
        ClipboardFlavor.Png => content.Bitmap?.Png,
        _ => null,
    };

    private void OnUi(Func<Task> work) => OnUi(async () =>
    {
        await work();
        return true;
    });

    // Blocking is safe only off the UI thread: the UI thread never waits for the clipboard worker.
    private T OnUi<T>(Func<Task<T>> work)
    {
        if (ui.IsCurrent) throw new InvalidOperationException("The clipboard worker must not run on the UI thread.");
        return ui.Run(work).GetAwaiter().GetResult();
    }
}
