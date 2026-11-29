using RfbDesk.App.Remote;
using RfbDesk.Protocol;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RfbDesk.App.Tests;

public class RenderTests
{
    [Fact]
    public void DirtyRegionCoalescesContainedAndAdjacentStripsWhileKeepingDistantRectsSeparate()
    {
        // Stacked horizontal strips collapse into one upload with zero wasted pixels.
        var strips = new List<Rectangle> { new(0, 0, 1920, 64), new(0, 64, 1920, 64), new(0, 128, 1920, 64) };
        DirtyRegion.Coalesce(strips);
        Assert.Equal([new Rectangle(0, 0, 1920, 192)], strips);

        // Duplicate and contained rectangles collapse cleanly.
        var overlap = new List<Rectangle> { new(10, 10, 100, 100), new(20, 20, 30, 30), new(10, 10, 100, 100), new(0, 0, 0, 5) };
        DirtyRegion.Coalesce(overlap);
        Assert.Equal([new Rectangle(10, 10, 100, 100)], overlap);

        // Tiny rects at opposite corners stay separate instead of uploading the whole screen.
        var distant = new List<Rectangle> { new(0, 0, 16, 16), new(1900, 1060, 16, 16) };
        DirtyRegion.Coalesce(distant);
        Assert.Equal(2, distant.Count);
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
        using var batch = DirtyBatch.Copy(pixels, 4, [new Rectangle(0, 0, 2, 2), new Rectangle(3, 1, 1, 1)]);
        Array.Fill(pixels, (byte)0xff);
        frame.Remember(batch);
        Assert.Equal(20L, frame.Upload(gpu, [new Rectangle(0, 0, 2, 2), new Rectangle(3, 1, 1, 1)]));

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
    public void CompositionChainResizesInPhysicalPixelsAndAppliesInverseDpi()
    {
        // Composition swap chains need an interactive desktop session; over ssh DXGI
        // returns DXGI_ERROR_NOT_CURRENTLY_AVAILABLE.
        if (Environment.GetEnvironmentVariable("RFBDESK_DESKTOP_TESTS") != "1")
            Assert.Skip("Set RFBDESK_DESKTOP_TESTS=1 to run in an interactive desktop session.");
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
