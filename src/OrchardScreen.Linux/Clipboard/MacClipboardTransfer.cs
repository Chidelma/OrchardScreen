using Avalonia.Input;
using OrchardScreen.Desktop.Clipboard;

namespace OrchardScreen.Linux.Clipboard;

/// <summary>The Mac's copy as offered to Linux apps. Data is fetched from the Mac only when an app pastes, like
/// delayed rendering on Windows, and kept for later pastes of the same copy.</summary>
internal sealed class MacClipboardTransfer : IAsyncDataTransfer, IAsyncDataTransferItem
{
    // KDE's Klipper and other clipboard managers keep entries with this hint out of their history.
    internal static readonly DataFormat<byte[]> PasswordHint = DataFormat.CreateBytesPlatformFormat("x-kde-passwordManagerHint");
    internal static readonly DataFormat<byte[]> Png = DataFormat.CreateBytesPlatformFormat("image/png");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(6);

    private readonly Func<ClipboardFlavor, Task<object?>> render;
    private readonly bool concealed;
    private readonly Dictionary<ClipboardFlavor, Task<object?>> values = [];

    public MacClipboardTransfer(ClipboardFlavor flavors, bool concealed, Func<ClipboardFlavor, Task<object?>> render)
    {
        this.render = render;
        this.concealed = concealed;
        var formats = new List<DataFormat>();
        if (flavors.HasFlag(ClipboardFlavor.Text)) formats.Add(DataFormat.Text);
        if (flavors.HasFlag(ClipboardFlavor.Png)) formats.Add(Png);
        if (concealed) formats.Add(PasswordHint);
        formats.Add(LinuxClipboard.OwnerFormat);
        Formats = formats;
    }

    /// <summary>Identifies this copy, so the viewer can tell it from a later copy by another app.</summary>
    public byte[] Id { get; } = Guid.NewGuid().ToByteArray();

    /// <summary>Installs a value rendered ahead of any paste, e.g. before the viewer closes.</summary>
    public void Fill(ClipboardFlavor flavor, object value)
    {
        lock (values) values[flavor] = Task.FromResult<object?>(value);
    }

    public IReadOnlyList<DataFormat> Formats { get; }
    public IReadOnlyList<IAsyncDataTransferItem> Items => [this];

    public async Task<object?> TryGetRawAsync(DataFormat format)
    {
        if (format == LinuxClipboard.OwnerFormat) return Id;
        if (concealed && format == PasswordHint) return "secret"u8.ToArray();
        var flavor = format == DataFormat.Text ? ClipboardFlavor.Text : format == Png ? ClipboardFlavor.Png : ClipboardFlavor.None;
        if (flavor == ClipboardFlavor.None || !Formats.Contains(format)) return null;
        Task<object?> value;
        lock (values)
        {
            if (!values.TryGetValue(flavor, out value!)) values[flavor] = value = render(flavor);
        }
        object? result;
        try { result = await value.WaitAsync(Wait); }
        catch (TimeoutException) { result = null; }
        // A failed fetch isn't kept: the next paste asks the Mac again.
        if (result is null)
            lock (values) if (values.TryGetValue(flavor, out var current) && current == value) values.Remove(flavor);
        return result;
    }

    public void Dispose() { }
}
