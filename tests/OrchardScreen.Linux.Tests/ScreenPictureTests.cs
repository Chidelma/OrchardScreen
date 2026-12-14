using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using OrchardScreen.Client;

namespace OrchardScreen.Linux.Tests;

[Collection("Avalonia headless")]
public class ScreenPictureTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    // Dispose the headless session on the test thread, never on its own dispatcher.
    private static void OnUi(Func<Task> test, CancellationToken ct)
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(ScreenPictureTests));
        ui.Dispatch(test, ct).GetAwaiter().GetResult();
    }

    [Fact]
    public void CapturesOnlyCompleteFlushedFrames()
    {
        OnUi(async () =>
        {
            var view = new RemoteView();
            var window = new Window { Content = view };
            window.Show();
            try
            {
                var frame = new Framebuffer(2, 1);
                var format = new PixelFormat(32, true, false, 255, 255, 255, 16, 8, 0);
                var left = new Rectangle(0, 0, 1, 1);
                var right = left with { X = 1 };
                frame.Paint(left, [1, 2, 3, 0], format);
                view.Copy(new(frame, [left]));
                Dispatcher.UIThread.RunJobs();
                Assert.Null(view.CapturePicture());
                frame.Paint(right, [4, 5, 6, 0], format);
                view.Copy(new(frame, [right]));
                Assert.Null(view.CapturePicture());
                Dispatcher.UIThread.RunJobs();
                var picture = view.CapturePicture()!.Value;
                Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255], picture.Pixels);
                frame.Invalidate(left);
                view.Copy(new(frame, [right]));
                Dispatcher.UIThread.RunJobs();
                Assert.Null(view.CapturePicture());
                var png = await Task.Run(() => ViewerWindow.EncodePng(picture));
                using var decoded = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(png));
                Assert.Equal(new PixelSize(2, 1), decoded.PixelSize);
            }
            finally { window.Close(); }
        }, TestContext.Current.CancellationToken);
    }
}
