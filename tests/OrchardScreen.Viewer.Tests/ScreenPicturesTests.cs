using OrchardScreen.Viewer.Hosts;

namespace OrchardScreen.Viewer.Tests;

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
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void SavedPictureIsFoundUnderAHashedNameAndDeleted()
    {
        Assert.Null(ScreenPictures.Find(Mini));
        ScreenPictures.Save(Mini, [1, 2, 3]);

        string path = Assert.IsType<string>(ScreenPictures.Find(Mini));
        Assert.DoesNotContain("falco", path);
        Assert.Equal(path, ScreenPictures.Find(Mini with { User = "FALCO" }));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));

        ScreenPictures.Delete(Mini);
        Assert.Null(ScreenPictures.Find(Mini));
    }

    [Fact]
    public void DeleteAllRemovesEveryPicture()
    {
        ScreenPictures.Save(Mini, [1]);
        ScreenPictures.Save(Mini with { Host = "studio.local" }, [2]);

        ScreenPictures.DeleteAll();

        Assert.False(Directory.Exists(folder));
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
