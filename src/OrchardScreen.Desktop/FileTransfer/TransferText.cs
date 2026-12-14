using System.Globalization;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.FileTransfer;

/// <summary>The words each viewer shows for a file copy to the Mac: the progress card and the final notice.</summary>
internal static class TransferText
{
    public static string Title(FileTransferState state) => state.ItemCount == 1
        ? string.Format(CultureInfo.CurrentCulture, Strings.TransferCopyingOne, state.BatchName)
        : string.Format(CultureInfo.CurrentCulture, Strings.TransferCopyingMany, state.ItemCount);

    public static string Detail(FileTransferState state)
    {
        var detail = new List<string>();
        var culture = CultureInfo.CurrentCulture;
        if (state.TotalBytes is not { } total) detail.Add(Strings.TransferPreparing);
        else
        {
            detail.Add(string.Format(culture, Strings.TransferProgress, Size(state.BytesSent), Size(total)));
            if (state.ItemCount > 1) detail.Add(string.Format(culture, Strings.TransferItem, state.ItemIndex, state.ItemCount));
        }
        if (state.QueuedCount > 0) detail.Add(string.Format(culture, Strings.TransferWaiting, state.QueuedCount));
        return string.Join(" · ", detail);
    }

    /// <summary>Percent done, or null while the total is unknown. The Mac confirms only after the last byte,
    /// so the bar waits just short of full until then.</summary>
    public static double? Percent(FileTransferState state) =>
        state.TotalBytes is > 0 and var bytes ? Math.Min(99, 100.0 * state.BytesSent / bytes) : null;

    public static string? Describe(FileTransferResult result)
    {
        var items = result.Items;
        var culture = CultureInfo.CurrentCulture;
        switch (result.Outcome)
        {
            case FileTransferOutcome.Success:
                if (items.Count != 1) return string.Format(culture, Strings.TransferCopiedMany, items.Count);
                string final = items[0].Result.FinalName is { Length: > 0 } name ? name : items[0].Name;
                return final == items[0].Name
                    ? string.Format(culture, Strings.TransferCopiedOne, final)
                    : string.Format(culture, Strings.TransferRenamed, items[0].Name, final);
            case FileTransferOutcome.PartialFailure:
                var failed = items.First(i => i.Result.Status != UploadStatus.Success);
                if (items.Count == 1)
                {
                    string message = failed.Result.Status switch
                    {
                        UploadStatus.MacError => Strings.TransferFailedMac,
                        UploadStatus.LocalError => Strings.TransferFailedLocal,
                        UploadStatus.TimedOut => Strings.TransferFailedTimeout,
                        _ => Strings.TransferFailed,
                    };
                    return string.Format(culture, message, failed.Name, failed.Result.MacError);
                }
                int copied = items.Count(i => i.Result.Status == UploadStatus.Success);
                string summary = failed.Result.Status switch
                {
                    UploadStatus.MacError => Strings.TransferPartialMac,
                    UploadStatus.LocalError => Strings.TransferPartialLocal,
                    UploadStatus.TimedOut => Strings.TransferPartialTimeout,
                    _ => Strings.TransferPartial,
                };
                return string.Format(culture, summary, copied, items.Count, failed.Name, failed.Result.MacError);
            case FileTransferOutcome.Cancelled: return Strings.TransferCancelled;
            case FileTransferOutcome.NotAccepted: return Strings.TransferNotAccepted;
            default: return null; // The ended overlay already explains a disconnect.
        }
    }

    public static string Refused => Strings.TransferRefused;

    private static string Size(long bytes)
    {
        if (bytes == 1) return Strings.TransferOneByte;
        if (bytes < 1000) return string.Format(CultureInfo.CurrentCulture, Strings.TransferBytes, bytes);
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes / 1000.0;
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1000; unit++; }
        return $"{value.ToString(value < 10 ? "0.0" : "0", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}
