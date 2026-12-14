using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class TransferTextTests
{
    [Fact]
    public void TheCardNamesOneItemOrCountsSeveral()
    {
        Assert.Equal("Copying “Report.pdf” to the Mac", TransferText.Title(new("Report.pdf", 1, 1, 0, null, 0)));
        Assert.Equal("Copying 3 items to the Mac", TransferText.Title(new("Report.pdf", 2, 3, 0, null, 0)));
    }

    [Fact]
    public void TheDetailShowsProgressItemAndQueue()
    {
        Assert.Equal("Preparing…", TransferText.Detail(new("a", 1, 1, 0, null, 0)));
        Assert.Equal("2.5 MB of 10 MB · item 2 of 3 · 1 more waiting",
            TransferText.Detail(new("a", 2, 3, 2_500_000, 10_000_000, 1)));
        Assert.Equal("1 byte of 2 bytes", TransferText.Detail(new("a", 1, 1, 1, 2, 0)));
        Assert.Equal("500 bytes of 999 bytes", TransferText.Detail(new("a", 1, 1, 500, 999, 0)));
    }

    [Fact]
    public void TheBarStaysShortOfFullUntilTheMacConfirms()
    {
        Assert.Null(TransferText.Percent(new("a", 1, 1, 0, null, 0)));
        Assert.Null(TransferText.Percent(new("a", 1, 1, 0, 0, 0)));
        Assert.Equal(50, TransferText.Percent(new("a", 1, 1, 50, 100, 0)));
        Assert.Equal(99, TransferText.Percent(new("a", 1, 1, 100, 100, 0)));
    }

    [Fact]
    public void TheNoticeExplainsTheOutcome()
    {
        static FileTransferItemResult Item(string name, UploadStatus status, string? final = null, short? error = null) =>
            new(name, new(status, final, error));
        Assert.Equal("Copied “a.txt” to the Mac.",
            TransferText.Describe(new("a.txt", FileTransferOutcome.Success, [Item("a.txt", UploadStatus.Success, "a.txt")])));
        Assert.Equal("Copied “a.txt” to the Mac as “a 2.txt”.",
            TransferText.Describe(new("a.txt", FileTransferOutcome.Success, [Item("a.txt", UploadStatus.Success, "a 2.txt")])));
        Assert.Equal("Copied 1 of 2 items. Couldn't copy “b” (Mac error -36).",
            TransferText.Describe(new("a", FileTransferOutcome.PartialFailure,
                [Item("a", UploadStatus.Success), Item("b", UploadStatus.MacError, error: -36)])));
        Assert.Equal("File copy cancelled.", TransferText.Describe(new("a", FileTransferOutcome.Cancelled, [])));
        Assert.Null(TransferText.Describe(new("a", FileTransferOutcome.Disconnected, [])));
    }
}
