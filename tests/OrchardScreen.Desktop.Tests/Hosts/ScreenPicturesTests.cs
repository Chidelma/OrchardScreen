using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

[Collection(nameof(ScreenPicturesTests))]
public sealed class ScreenPicturesTests : IDisposable
{
    private static readonly SavedHost Mini = new("mac-mini.local", 5900, "falco", DateTimeOffset.UnixEpoch);
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"orchardscreen-pictures-{Guid.NewGuid():N}");
    private readonly string original = ScreenPictures.Folder;

    public ScreenPicturesTests() => ScreenPictures.Folder = folder;

    public void Dispose()
    {
        ScreenPictures.Folder = original;
        ScreenPictures.SetEnabled(true);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public async Task FinishingAnOldCaptureCannotWriteOrRescheduleAfterReconnect()
    {
        var encoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<TimeSpan> delays = [];
        var pictures = new PictureSchedule(delays.Add, () => { }, async writer =>
        {
            await encoded.Task;
            writer.Save([1]);
        });
        try
        {
            pictures.Start(new(Mini));
            var pending = pictures.TickAsync();
            pictures.Start(new(Mini));
            encoded.SetResult();
            await pending;
            Assert.Null(ScreenPictures.Find(Mini));
            Assert.Equal([PictureSchedule.First, PictureSchedule.First], delays);

            await pictures.TickAsync();
            Assert.NotNull(ScreenPictures.Find(Mini));
            Assert.Equal(TimeSpan.FromSeconds(30), delays.Last());
        }
        finally { pictures.Stop(); }
    }

    [Fact]
    public void SavedPictureIsFoundUnderAHashedNameAndDeleted()
    {
        Assert.Null(ScreenPictures.Find(Mini));
        using var writer = new ScreenPictures.Writer(Mini);
        writer.Save([1, 2, 3]);

        string path = Assert.IsType<string>(ScreenPictures.Find(Mini));
        Assert.DoesNotContain("falco", path);
        Assert.Null(ScreenPictures.Find(Mini with { User = "FALCO" }));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));

        ScreenPictures.Delete(Mini);
        Assert.Null(ScreenPictures.Find(Mini));
    }

    [Fact]
    public void TurningOffDeletesEveryPicture()
    {
        using var first = new ScreenPictures.Writer(Mini);
        using var second = new ScreenPictures.Writer(Mini with { Host = "studio.local" });
        first.Save([1]);
        second.Save([2]);
        File.WriteAllBytes(ScreenPictures.PathFor(Mini) + ".tmp", [3]);

        ScreenPictures.SetEnabled(false);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void UnixPicturesArePrivate()
    {
        if (OperatingSystem.IsWindows()) return;
        using var writer = new ScreenPictures.Writer(Mini);
        writer.Save([1]);
        const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(file | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        Assert.Equal(file, File.GetUnixFileMode(ScreenPictures.PathFor(Mini)));
    }

    [Fact]
    public void FailedMoveRemovesTemporaryPicture()
    {
        string path = ScreenPictures.PathFor(Mini);
        Directory.CreateDirectory(path);
        using var writer = new ScreenPictures.Writer(Mini);
        // Windows reports a directory in the way as access denied.
        var error = Record.Exception(() => writer.Save([1]));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void ForgetDeletesLeftoverTemporaryPicture()
    {
        Directory.CreateDirectory(folder);
        string temporary = ScreenPictures.PathFor(Mini) + ".tmp";
        File.WriteAllBytes(temporary, [1]);
        ScreenPictures.Delete(Mini);
        Assert.False(File.Exists(temporary));
    }

    [Theory]
    [InlineData("forget")]
    [InlineData("end")]
    [InlineData("reconnect")]
    public async Task LateCaptureCannotWriteAfterInvalidation(string action)
    {
        using var writer = new ScreenPictures.Writer(Mini);
        var encoded = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SaveAsync() => writer.Save(await encoded.Task);
        var saving = SaveAsync();
        switch (action)
        {
            case "forget": ScreenPictures.Delete(Mini); break;
            default: writer.Dispose(); break;
        }
        using var next = action == "reconnect" ? new ScreenPictures.Writer(Mini) : null;
        encoded.SetResult([1]);
        await saving;
        Assert.Null(ScreenPictures.Find(Mini));
        Assert.False(writer.CanCapture());

        using var replacement = next ?? new ScreenPictures.Writer(Mini);
        replacement.Save([2]);
        writer.Save([3]);
        Assert.Equal([2], File.ReadAllBytes(ScreenPictures.PathFor(Mini)));
    }

    [Fact]
    public void TurningOffPausesSessionsAndTurningOnResumesThem()
    {
        using var writer = new ScreenPictures.Writer(Mini);
        Assert.True(writer.CanCapture());
        ScreenPictures.SetEnabled(false);
        Assert.False(writer.CanCapture());
        writer.Save([1]);
        Assert.False(Directory.Exists(folder));

        ScreenPictures.SetEnabled(true);
        Assert.True(writer.IsActive);
        writer.Save([2]);
        Assert.Equal([2], File.ReadAllBytes(ScreenPictures.PathFor(Mini)));
    }

    [Fact]
    public void AForgottenLoginGetsNoWriter()
    {
        Assert.Null(ScreenPictures.Start(Mini, [Mini with { User = "other" }]));
        using var writer = ScreenPictures.Start(Mini, [Mini with { Name = "renamed" }]);
        Assert.NotNull(writer);
    }

    [Fact]
    public void ForgetInvalidatesAllWritersForJustThatLogin()
    {
        var other = Mini with { User = "FALCO" };
        using var first = new ScreenPictures.Writer(Mini);
        using var second = new ScreenPictures.Writer(Mini with { Name = "renamed" });
        using var third = new ScreenPictures.Writer(other);
        first.Save([1]);
        third.Save([2]);
        ScreenPictures.Delete(Mini);
        Assert.False(first.CanCapture());
        Assert.False(second.CanCapture());
        Assert.Null(ScreenPictures.Find(Mini));
        Assert.Equal([2], File.ReadAllBytes(ScreenPictures.PathFor(other)));
        Assert.True(third.CanCapture());
    }

    [Fact]
    public void ShrinkFitsTheLimitAndAveragesPixels()
    {
        int width = 1280, height = 800, stride = width * 4 + 64;
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixels[y * stride + x * 4 + 2] = (byte)(x % 2 == 0 ? 200 : 100);

        var (w, h, shrunk) = ScreenPictures.Shrink(pixels, width, height, stride);

        Assert.Equal((640, 400), (w, h));
        Assert.Equal(w * h * 4, shrunk.Length);
        Assert.Equal(150, shrunk[2]);
        Assert.Equal(255, shrunk[3]);
    }

    [Fact]
    public void ShrinkKeepsASmallPictureAndRepacksItsRows()
    {
        var pixels = new byte[] { 1, 2, 3, 0, 9, 9, 9, 9, 4, 5, 6, 0, 9, 9, 9, 9 };

        var (w, h, shrunk) = ScreenPictures.Shrink(pixels, 1, 2, 8);

        Assert.Equal((1, 2), (w, h));
        Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255], shrunk);
    }
}
