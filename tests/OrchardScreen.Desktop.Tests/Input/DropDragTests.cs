using OrchardScreen.Client;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Desktop.Tests;

public class DropDragTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private readonly InputQueue input = new();
    public void Dispose() => root.Delete(true);

    private async Task<InputMessage[]> Drain()
    {
        input.Add(new(InputKind.End, 0, 0, 0, 0, false));
        var messages = new List<InputMessage>();
        while (await input.Next() is { Kind: not InputKind.End } message) messages.Add(message);
        return messages.ToArray();
    }

    [Fact]
    public void EnterUsesPreviouslySelectedSourcesWithoutReopeningThem()
    {
        string path = Path.Combine(root.FullName, "selected.txt");
        File.WriteAllText(path, "selected");
        var selected = UploadSources.Select([path]);
        File.Delete(path);
        var drag = new DropDrag(() => true, input, (_, _) => Assert.Fail("Unexpected upload"));
        Assert.True(drag.Enter(selected));
    }

    [Fact]
    public async Task EnterFromBorderMovesPressesThenReleasesAtDropAndRegistersSources()
    {
        uint id = 0;
        IReadOnlyList<UploadSource> registered = [];
        var drag = new DropDrag(() => true, input, (n, s) => { id = n; registered = s; });
        Assert.True(drag.Enter(UploadSources.Select([root.FullName])));
        drag.Over(false, -1, -1);
        Assert.Empty(await Drain());
        drag.Over(true, 1, 2);
        drag.Over(true, 2, 3);
        drag.Over(false, 30, 40);
        drag.Over(true, 4, 5);
        drag.Drop(true, 6, 7);
        drag.Leave();
        var messages = await Drain();
        Assert.NotEqual(0u, id);
        Assert.Equal(root.FullName, Assert.Single(registered).Path);
        Assert.Equal([InputKind.DragMove, InputKind.DragEnter, InputKind.DragMove, InputKind.DragMove, InputKind.DragMove],
            messages.Select(m => m.Kind));
        Assert.Equal(id, messages[1].DragId);
        Assert.Equal(id, messages[^1].DragId);
        Assert.All(messages.Where(m => m.Kind == InputKind.DragMove).SkipLast(1), m => Assert.Equal(0u, m.DragId));
        Assert.Equal(new DragItem(root.Name, true), Assert.Single(messages[1].Items));
        Assert.Equal([(1, 2, PointerButtons.None), (1, 2, PointerButtons.Left), (4, 5, PointerButtons.Left), (6, 7, PointerButtons.None)],
            messages.Where(m => m.Kind == InputKind.DragMove).Select(m => (m.X, m.Y, m.Buttons)));
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("outside")]
    [InlineData("detach")]
    public async Task ExitCancelsAndReleasesAtLastInsidePosition(string how)
    {
        var drag = new DropDrag(() => true, input, (_, _) => Assert.Fail("Unexpected upload"));
        Assert.True(drag.Enter(UploadSources.Select([root.FullName])));
        drag.Over(true, 15, 6);
        drag.Over(false, 99, 19);
        if (how == "outside") drag.Drop(false, 99, 19);
        if (how == "leave") drag.Leave();
        if (how == "detach") drag.Detach();
        drag.Leave();
        var messages = await Drain();
        Assert.Equal([InputKind.DragMove, InputKind.DragEnter, InputKind.DragMove, InputKind.DragCancel, InputKind.DragMove],
            messages.Select(m => m.Kind));
        Assert.Equal(messages[1].DragId, messages[3].DragId);
        Assert.Equal((15, 6, PointerButtons.None), (messages[^1].X, messages[^1].Y, messages[^1].Buttons));
        if (how == "detach") Assert.False(drag.Enter(UploadSources.Select([root.FullName])));
    }

    [Fact]
    public async Task UnsupportedEmptyOrNeverInsideProduceNoInput()
    {
        bool supported = false;
        var drag = new DropDrag(() => supported, input, (_, _) => Assert.Fail("Unexpected upload"));
        Assert.False(drag.Enter(UploadSources.Select([root.FullName])));
        drag.Over(true, 1, 1);
        supported = true;
        Assert.False(drag.Enter([]));
        Assert.True(drag.Enter(UploadSources.Select([root.FullName])));
        drag.Drop(false, -1, -1);
        drag.Detach();
        Assert.Empty(await Drain());
    }

    [Fact]
    public async Task DropCanBeFirstInsideEventAndNextEnterPreservesPreviousRelease()
    {
        List<uint> ids = [];
        var drag = new DropDrag(() => true, input, (id, _) => ids.Add(id));
        for (int i = 1; i <= 2; i++)
        {
            drag.Enter(UploadSources.Select([root.FullName]));
            drag.Drop(true, i, i);
        }
        Assert.NotEqual(ids[0], ids[1]);
        var messages = await Drain();
        Assert.Equal(8, messages.Length);
        Assert.Equal((1, PointerButtons.None), (messages[3].X, messages[3].Buttons));
        Assert.Equal((2, PointerButtons.None), (messages[4].X, messages[4].Buttons));
    }

    [Fact]
    public async Task OnlyAdjacentDragMotionWithSameButtonsCoalesces()
    {
        input.Add(InputMessage.DragMove(1, 1, 0));
        input.Add(InputMessage.DragMove(2, 2, 0));
        input.Add(InputMessage.Pointer(3, 3, 0, move: true));
        input.Add(InputMessage.DragMove(4, 4, PointerButtons.Left));
        input.Add(InputMessage.DragMove(5, 5, 0));
        input.Add(InputMessage.Key(10, true));
        input.Add(InputMessage.DragMove(6, 6, 0));
        Assert.Equal([2, 3, 4, 5, 0, 6], (await Drain()).Select(m => m.X));
    }

    [Fact]
    public void ScanIncludesEmptyFoldersAndSkipsLinksInPreorder()
    {
        var sub = root.CreateSubdirectory("sub");
        sub.CreateSubdirectory("empty");
        File.WriteAllBytes(Path.Combine(sub.FullName, "a"), [1, 2, 3]);
        if (!OperatingSystem.IsWindows()) // Creating a symlink on Windows can require elevation.
        {
            string link = Path.Combine(sub.FullName, "back");
            Directory.CreateSymbolicLink(link, root.FullName);
            Assert.Empty(UploadSources.Select([link]));
        }
        var entries = UploadSources.Scan(Assert.Single(UploadSources.Select([root.FullName])), TestContext.Current.CancellationToken);
        Assert.Equal([0, 1, 2, 2], entries.Select(e => e.Depth));
        Assert.Equal([root.Name, "sub"], entries.Take(2).Select(e => e.Name));
        Assert.Equal(["a", "empty"], entries.Skip(2).Select(e => e.Name).Order());
        Assert.Equal(3, entries.Count(e => e.IsDirectory));
        Assert.Equal(3, entries.Sum(e => e.Length));
        var file = Assert.Single(entries, e => !e.IsDirectory);
        Assert.NotNull(file.Created);
        Assert.NotNull(file.Accessed);
        Assert.Equal(file.Modified, file.AttributesModified);
        Assert.Null(file.Backup);
        using var stream = file.OpenRead!();
        Assert.Equal(3, stream.Length);
    }
}
