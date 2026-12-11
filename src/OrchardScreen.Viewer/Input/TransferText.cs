using System.Globalization;
using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Input;

/// <summary>The words each viewer shows for a file copy to the Mac: the progress card and the final notice.</summary>
internal static class TransferText
{
    public static string Title(FileTransferState state) =>
        state.ItemCount == 1 ? $"Copying “{state.BatchName}” to the Mac" : $"Copying {state.ItemCount} items to the Mac";

    public static string Detail(FileTransferState state)
    {
        var detail = new List<string>();
        if (state.TotalBytes is not { } total) detail.Add("Preparing…");
        else
        {
            detail.Add($"{Size(state.BytesSent)} of {Size(total)}");
            if (state.ItemCount > 1) detail.Add($"item {state.ItemIndex} of {state.ItemCount}");
        }
        if (state.QueuedCount > 0) detail.Add($"{state.QueuedCount} more waiting");
        return string.Join(" · ", detail);
    }

    /// <summary>Percent done, or null while the total is unknown. The Mac confirms only after the last byte,
    /// so the bar waits just short of full until then.</summary>
    public static double? Percent(FileTransferState state) =>
        state.TotalBytes is > 0 and var bytes ? Math.Min(99, 100.0 * state.BytesSent / bytes) : null;

    public static string? Describe(FileTransferResult result)
    {
        var items = result.Items;
        switch (result.Outcome)
        {
            case FileTransferOutcome.Success:
                if (items.Count != 1) return $"Copied {items.Count} items to the Mac.";
                string final = items[0].Result.FinalName is { Length: > 0 } name ? name : items[0].Name;
                return final == items[0].Name ? $"Copied “{final}” to the Mac." : $"Copied “{items[0].Name}” to the Mac as “{final}”.";
            case FileTransferOutcome.PartialFailure:
                var failed = items.First(i => i.Result.Status != UploadStatus.Success);
                int copied = items.Count(i => i.Result.Status == UploadStatus.Success);
                string reason = Reason(failed.Result);
                return items.Count == 1 ? $"Couldn't copy “{failed.Name}” to the Mac{reason}."
                    : $"Copied {copied} of {items.Count} items. Couldn't copy “{failed.Name}”{reason}.";
            case FileTransferOutcome.Cancelled: return "Copying to the Mac was cancelled.";
            case FileTransferOutcome.NotAccepted: return "Nothing on the Mac accepted the files. Drop them on a Finder window or the desktop.";
            default: return null; // The ended overlay already explains a disconnect.
        }
    }

    public const string Refused = "This Mac doesn't accept files copied from another computer.";

    private static string Reason(UploadResult result) => result.Status switch
    {
        UploadStatus.MacError => $" (Mac error {result.MacError})",
        UploadStatus.LocalError => " because it couldn't be read on this PC",
        UploadStatus.TimedOut => " because the Mac stopped responding",
        _ => "",
    };

    private static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return unit == 0 ? $"{bytes} bytes" : $"{value.ToString(value < 10 ? "0.0" : "0", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}
