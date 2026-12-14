using OrchardScreen.Client;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Windows.Rendering;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.Direct3D;

namespace OrchardScreen.Windows.Tests;

public class RenderTests
{
    // The four output columns/rows place a one-texel line at each possible phase of a 4:1 reduction.
    // On an unscaled axis, alternating lines reveal any filtering across adjacent output pixels.
    private static bool Line(int coordinate, int reduction) =>
        reduction == 1 ? coordinate % 2 == 0 : coordinate % 4 == coordinate / 4;

    [Fact]
    public void ACanvasOutlivingItsDisplayResizeStopsTakingInput()
    {
        var layout = new DisplayLayout(3626, 1200, 7252, 2400, uint.MaxValue, 0, new DisplayInfo[]
        {
            new(81, new(0, 0, 1706, 1066), new(0, 0, 3412, 2132), 1),
            new(89, new(1706, 0, 1920, 1200), new(3412, 0, 3840, 2400), 0)
        });
        var shown = layout.SessionRegion(81, null);
        // Match window made display 81 narrower. The old 3412x2132 picture is still on screen.
        var resized = layout with { Displays = new DisplayInfo[]
        {
            layout.Displays[0] with { GlobalBounds = new(0, 0, 1600, 1066), ScaledBounds = new(0, 0, 3200, 2132) },
            layout.Displays[1] with { GlobalBounds = new(1600, 0, 1920, 1200), ScaledBounds = new(3200, 0, 3840, 2400) }
        } };
        var region = FrameSourceSelection.CanvasRegion(resized.SessionRegion(81, null), (3412, 2132), shown);
        Assert.Equal(shown, region);
        Assert.False(resized.StillMaps(region));
        // The new canvas takes the new region.
        Assert.Equal(resized.SessionRegion(81, null), FrameSourceSelection.CanvasRegion(resized.SessionRegion(81, null), (3200, 2132), shown));
        // A layout resent with the same geometry keeps input flowing on the same canvas.
        Assert.True(layout.StillMaps(FrameSourceSelection.CanvasRegion(layout.SessionRegion(81, null), (3412, 2132), shown)));
    }

    [Fact]
    public void WarpPreservesFineRgbLinesAtQuarterSize()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows D3D11 WARP.");
        using var gpu = new FrameRenderer(DriverType.Warp);
        const int size = 16;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                pixels[i] = Line(x, 4) ? (byte)255 : (byte)0;
                pixels[i + 1] = Line(x, 4) && Line(y, 4) ? (byte)255 : (byte)0;
                pixels[i + 2] = Line(y, 4) ? (byte)255 : (byte)0;
                pixels[i + 3] = 255;
            }
        using var frame = new CpuFrameSource(size, size);
        using var batch = DirtyBatch.Copy(pixels, size, new Rectangle[] { new(0, 0, size, size) });
        frame.Remember(batch);
        frame.Bind(gpu);
        // A Retina framebuffer can contain twice as many pixels per axis as the input space.
        var view = Viewport.Create(new(4, 4, 1, 1), size / 2, size / 2, ScaleMode.Fit, 0, 0, (size, size));
        byte[] image = ReadPixels(gpu, frame, view);
        // One column, one dot, one row respectively cover 4, 1, 4 out of 16 source texels.
        for (int i = 0; i < image.Length; i += 4)
            Assert.Equal(new byte[] { 64, 16, 64, 255 }, image.AsSpan(i, 4).ToArray());
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(4, 1)]
    [InlineData(1, 4)]
    public void WarpPreservesFineYuvLinesOnEachReducedAxis(int reduceX, int reduceY)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows D3D11 WARP.");
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var canvas = new VideoCanvas();
        int width = 4 * reduceX, height = 4 * reduceY;
        canvas.Resize(gpu, width, height, height);
        FillPlane(gpu, canvas.Y, width, height, (_, y) => Line(y, reduceY) ? (byte)176 : (byte)128);
        FillPlane(gpu, canvas.U, width, height, (x, _) => Line(x, reduceX) ? (byte)176 : (byte)112);
        FillPlane(gpu, canvas.V, width, height, (_, y) => Line(y, reduceY) ? (byte)176 : (byte)112);
        var view = Viewport.Create(new(4, 4, 1, 1), 16, 16, ScaleMode.Fit, 0, 0);
        byte[] image = ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas, view));
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                double column = reduceX == 4 ? 0.25 : Line(x, 1) ? 1 : 0;
                double row = reduceY == 4 ? 0.25 : Line(y, 1) ? 1 : 0;
                double luma = 128 + 48 * row, cb = -16 + 64 * column, cr = -16 + 64 * row;
                double[] channels = [luma + 1.8556 * cb, luma - 0.187324 * cb - 0.468124 * cr, luma + 1.5748 * cr];
                for (int c = 0; c < channels.Length; c++)
                {
                    int expected = (int)Math.Clamp(Math.Round(channels[c]), 0, 255);
                    Assert.InRange((int)image[(y * 4 + x) * 4 + c], expected - 1, expected + 1);
                }
            }
    }

    [Fact]
    public void ActualSizeKeepsEachVideoTexelWhenPannedBeyondTheRfbWidth()
    {
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var canvas = new VideoCanvas();
        canvas.Resize(gpu, 8, 4, 4);
        static byte Luma(int x, int y) => (byte)(32 + y * 8 + x);
        FillPlane(gpu, canvas.Y, 8, 4, Luma);
        FillPlane(gpu, canvas.U, 8, 4, (_, _) => 128);
        FillPlane(gpu, canvas.V, 8, 4, (_, _) => 128);
        var view = Viewport.Create(new(4, 2, 1, 1), 4, 2, ScaleMode.Actual, 4, 2, (canvas.Width, canvas.Height));
        byte[] output = ReadPixels(gpu, view, target => gpu.DrawYuv(target, canvas, view));
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 4; x++)
            {
                byte expected = Luma(4 + x, 2 + y);
                Assert.Equal(new byte[] { expected, expected, expected, 255 }, output.AsSpan(4 * (y * 4 + x), 4).ToArray());
            }
    }

    private static unsafe void FillPlane(FrameRenderer gpu, ID3D11ShaderResourceView plane, int width, int height,
        Func<int, int, byte> sample)
    {
        var data = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) data[y * width + x] = sample(x, y);
        using var texture = plane.Resource;
        fixed (byte* start = data)
            gpu.Context.UpdateSubresource(texture, 0, null, (nint)start, (uint)width, 0);
    }

    [Fact]
    public void WarpUploadsDirtyRectanglesScalesAndRestoresFromShadow()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows D3D11 WARP.");
        using var gpu = new FrameRenderer(DriverType.Warp);
        using (var mt = gpu.Context.QueryInterface<ID3D11Multithread>())
            Assert.True(mt.GetMultithreadProtected());
        using var frame = new CpuFrameSource(4, 2);
        frame.Bind(gpu);

        // B G R A per texel. Poison untouched source pixels and overwrite the
        // original buffer after copying, as the RFB reader does on its next read.
        byte[] pixels = Enumerable.Repeat((byte)0xdd, 4 * 2 * 4).ToArray();
        for (int y = 0; y < 2; y++)
        {
            new byte[] { 0, 0, 200, 255 }.CopyTo(pixels, y * 16);
            new byte[] { 200, 0, 0, 255 }.CopyTo(pixels, y * 16 + 4);
        }
        new byte[] { 0, 120, 0, 255 }.CopyTo(pixels, 28);
        Rectangle[] regions = [new(0, 0, 2, 2), new(3, 1, 1, 1)];
        using var batch = DirtyBatch.Copy(pixels, 4, regions);
        Array.Fill(pixels, (byte)0xff);
        frame.Remember(batch);
        frame.Upload(gpu, regions);

        var fit = Viewport.Create(new(8, 8, 1, 1), 4, 2, ScaleMode.Fit, 0, 0);
        var image = ReadPixels(gpu, frame, fit);
        void Pixel(int x, int y, int b, int g, int r) => Assert.Equal(
            new byte[] { (byte)b, (byte)g, (byte)r, 255 }, image.AsSpan((y * 8 + x) * 4, 4).ToArray());
        Pixel(0, 1, 0, 0, 0);
        Pixel(0, 2, 0, 0, 200);
        Pixel(1, 2, 50, 0, 150);
        Pixel(2, 2, 150, 0, 50);
        Pixel(7, 2, 0, 0, 0);
        Pixel(7, 5, 0, 120, 0);
        Pixel(7, 6, 0, 0, 0);

        frame.Dispose();
        using var replacement = new FrameRenderer(DriverType.Warp);
        frame.Bind(replacement);
        Assert.Equal(image, ReadPixels(replacement, frame, fit));
        var actual = Viewport.Create(new(2, 2, 1, 1), 4, 2, ScaleMode.Actual, 1, 0);
        Assert.Equal(new byte[] { 200, 0, 0, 255, 0, 0, 0, 255, 200, 0, 0, 255, 0, 0, 0, 255 },
            ReadPixels(replacement, frame, actual));
    }

    [Fact]
    public async Task CardPictureCropsLetterboxingAndKeepsBgraColorsAfterFailedReadback()
    {
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var readback = new PictureReadback();
        var failed = new TaskCompletionSource<CapturedPicture?>();
        readback.Begin(gpu, failed, () => throw new InvalidOperationException("GetBuffer failed"), new(0, 0, 2, 2));
        Assert.True(failed.Task.IsCompleted);
        Assert.Null(await failed.Task);
        Assert.False(readback.Pending);

        using var frame = SolidFrame(gpu, 4, 2, [17, 64, 192, 255]);
        var view = Viewport.Create(new(1280, 960, 1, 1), 4, 2, ScaleMode.Fit, 0, 0);
        var picture = await Capture(gpu, readback, frame, view);
        Assert.Equal((640, 320), (picture.Width, picture.Height));
        byte[] expected = [17, 64, 192, 255];
        for (int i = 0; i < picture.Pixels.Length; i += 4)
            Assert.True(picture.Pixels.AsSpan(i, 4).SequenceEqual(expected));
    }

    [Fact]
    public async Task ActualSizeCardPictureKeepsOnlyThePannedPixels()
    {
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var readback = new PictureReadback();
        using var frame = new CpuFrameSource(4, 3);
        byte[] pixels = [.. Enumerable.Range(0, 12).SelectMany(i => new byte[] { (byte)i, 10, 20, 255 })];
        using var batch = DirtyBatch.Copy(pixels, 4, new Rectangle[] { new(0, 0, 4, 3) });
        frame.Remember(batch);
        frame.Bind(gpu);
        var view = Viewport.Create(new(2, 2, 1, 1), 4, 3, ScaleMode.Actual, 2, 1);
        var picture = await Capture(gpu, readback, frame, view);
        Assert.Equal((2, 2), (picture.Width, picture.Height));
        Assert.Equal([6, 10, 20, 255, 7, 10, 20, 255, 10, 10, 20, 255, 11, 10, 20, 255], picture.Pixels);
    }

    [Fact]
    public async Task DeviceLossCompletesPictureAndReachesRenderLoopRecovery()
    {
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var readback = new PictureReadback();
        var request = new TaskCompletionSource<CapturedPicture?>();
        Assert.Throws<SharpGen.Runtime.SharpGenException>(() =>
            readback.Begin(gpu, request, () =>
            {
                Vortice.DXGI.ResultCode.DeviceRemoved.CheckError();
                throw new InvalidOperationException();
            }, new(0, 0, 1, 1)));
        Assert.True(request.Task.IsCompleted);
        Assert.Null(await request.Task);
        Assert.False(readback.Pending);
    }

    [Fact]
    public void ExpiredPictureDoesNotTouchTheBackBuffer()
    {
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var readback = new PictureReadback();
        var expired = new TaskCompletionSource<CapturedPicture?>();
        expired.SetResult(null);
        bool called = false;
        readback.Begin(gpu, expired, () => { called = true; throw new InvalidOperationException(); }, new(0, 0, 1, 1));
        Assert.False(called);
        Assert.False(readback.Pending);
    }

    private static async Task<CapturedPicture> Capture(FrameRenderer gpu, PictureReadback readback,
        CpuFrameSource frame, Viewport view)
    {
        var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)view.Surface.Width, (uint)view.Surface.Height,
            mipLevels: 1, bindFlags: BindFlags.RenderTarget);
        using var drawn = gpu.Device.CreateTexture2D(desc);
        using (var target = gpu.Device.CreateRenderTargetView(drawn)) gpu.Draw(target, frame.View!, view);
        var request = new TaskCompletionSource<CapturedPicture?>();
        readback.Begin(gpu, request, () => drawn.QueryInterface<ID3D11Texture2D>(), PictureRect.Of(view));
        Assert.True(readback.Pending);
        gpu.Context.Flush(); // An offscreen target has no Present to submit the copy.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            readback.Poll(gpu);
            return !readback.Pending;
        }, TimeSpan.FromSeconds(2)));
        Assert.True(request.Task.IsCompleted);
        return Assert.IsType<CapturedPicture>(await request.Task);
    }

    [Fact]
    public void ResizeTransitionDrawsTheSnapshotAndFadesTheNewPictureOverIt()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Requires Windows D3D11 WARP.");
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var red = SolidFrame(gpu, 4, 2, [0, 0, 200, 255]);
        using var blue = SolidFrame(gpu, 2, 4, [200, 0, 0, 255]);
        var surface = new SurfaceSize(8, 8, 1, 1);
        var landscape = Viewport.Create(surface, 4, 2, ScaleMode.Fit, 0, 0);

        // The landscape picture is letterboxed in the square window; the snapshot keeps only the picture.
        var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, 8, 8, mipLevels: 1, bindFlags: BindFlags.RenderTarget);
        using var drawn = gpu.Device.CreateTexture2D(desc);
        using (var target = gpu.Device.CreateRenderTargetView(drawn)) gpu.Draw(target, red.View!, landscape);
        using var snapshot = new PictureSnapshot();
        Assert.Equal(new PictureRect(0, 2, 8, 4), snapshot.Capture(gpu, drawn, PictureRect.Of(landscape)));
        Assert.Equal((8, 4), (snapshot.Width, snapshot.Height));

        // A quarter of the way into the fade, both pictures cover the morphing rectangle.
        var image = ReadPixels(gpu, landscape, target =>
        {
            gpu.Clear(target);
            gpu.DrawPicture(target, snapshot.View!, snapshot.Width, snapshot.Height, new(0, 1, 8, 6), 1);
            gpu.DrawPicture(target, blue.View!, 2, 4, new(0, 1, 8, 6), 0.25);
        });
        void Pixel(int x, int y, int b, int g, int r)
        {
            var pixel = image.AsSpan((y * 8 + x) * 4, 4).ToArray();
            Assert.InRange(pixel[0], b - 1, b + 1);
            Assert.Equal(g, pixel[1]);
            Assert.InRange(pixel[2], r - 1, r + 1);
            Assert.Equal(255, pixel[3]);
        }
        Pixel(3, 0, 0, 0, 0);
        Pixel(3, 1, 50, 0, 150);
        Pixel(5, 6, 50, 0, 150);
        Pixel(3, 7, 0, 0, 0);
    }

    private static CpuFrameSource SolidFrame(FrameRenderer gpu, int width, int height, byte[] bgra)
    {
        var frame = new CpuFrameSource(width, height);
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) bgra.CopyTo(pixels, i);
        Rectangle[] all = [new(0, 0, width, height)];
        using var batch = DirtyBatch.Copy(pixels, width, all);
        frame.Remember(batch);
        frame.Bind(gpu);
        return frame;
    }

    [Fact]
    public void CompositionChainResizesInPhysicalPixelsAndAppliesInverseDpi()
    {
        // Composition swap chains need an interactive desktop session; over ssh DXGI
        // returns DXGI_ERROR_NOT_CURRENTLY_AVAILABLE.
        if (Environment.GetEnvironmentVariable("ORCHARDSCREEN_DESKTOP_TESTS") != "1")
            Assert.Skip("Set ORCHARDSCREEN_DESKTOP_TESTS=1 to run in an interactive desktop session.");
        using var gpu = new FrameRenderer(DriverType.Warp);
        using var target = new CompositionTarget(gpu, new(80, 60, 1, 1));
        Assert.False(target.Ready.SafeWaitHandle.IsInvalid);
        Assert.Equal(1u, target.Chain.MaximumFrameLatency);
        target.Resize(gpu, SurfaceSize.FromDips(80, 60, 2, 1.25f));
        using var tex = target.Chain.GetBuffer<ID3D11Texture2D>(0);
        Assert.Equal((160u, 75u), (tex.Description.Width, tex.Description.Height));
        Assert.Equal(System.Numerics.Matrix3x2.CreateScale(0.5f, 0.8f), target.Chain.MatrixTransform);
    }

    private static byte[] ReadPixels(FrameRenderer gpu, CpuFrameSource frame, Viewport view) =>
        ReadPixels(gpu, view, target => gpu.Draw(target, frame.View!, view));

    internal static unsafe byte[] ReadPixels(FrameRenderer gpu, Viewport view, Action<ID3D11RenderTargetView> draw)
    {
        uint w = (uint)view.Surface.Width, h = (uint)view.Surface.Height;
        var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, w, h, mipLevels: 1, bindFlags: BindFlags.RenderTarget);
        using var texture = gpu.Device.CreateTexture2D(desc);
        using var target = gpu.Device.CreateRenderTargetView(texture);
        draw(target);
        desc.BindFlags = BindFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = gpu.Device.CreateTexture2D(desc);
        gpu.Context.CopyResource(staging, texture);
        var mapped = gpu.Context.Map(staging, 0, MapMode.Read);
        try
        {
            var result = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                new ReadOnlySpan<byte>((byte*)mapped.DataPointer + y * mapped.RowPitch, (int)w * 4)
                    .CopyTo(result.AsSpan(y * (int)w * 4));
            return result;
        }
        finally { gpu.Context.Unmap(staging, 0); }
    }
}
