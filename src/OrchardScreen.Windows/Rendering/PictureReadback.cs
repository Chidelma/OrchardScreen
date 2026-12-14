using System.Runtime.InteropServices;
using OrchardScreen.Desktop.Rendering;
using Vortice.Direct3D11;

namespace OrchardScreen.Windows.Rendering;

/// <summary>A card-sized copy of the picture on screen, as tightly packed BGRA rows.</summary>
internal readonly record struct CapturedPicture(int Width, int Height, byte[] Pixels);

/// <summary>One outstanding GPU copy. All D3D calls stay on the render thread, including the nonblocking map.</summary>
internal sealed class PictureReadback : IDisposable
{
    private TaskCompletionSource<CapturedPicture?>? request;
    private ID3D11Texture2D? staging;
    private int width, height;

    public bool Pending => request is not null;

    public void Begin(FrameRenderer gpu, TaskCompletionSource<CapturedPicture?> capture,
        Func<ID3D11Texture2D> getBuffer, PictureRect rect)
    {
        if (capture.Task.IsCompleted) return; // The viewer timed out waiting for a settled frame.
        request = capture;
        try
        {
            using var frame = getBuffer();
            using var snapshot = new PictureSnapshot();
            if (snapshot.Capture(gpu, frame, rect) is null)
            {
                Dispose();
                return;
            }

            (width, height) = ScreenPictures.Fit(snapshot.Width, snapshot.Height);
            var desc = new Texture2DDescription(frame.Description.Format, (uint)width, (uint)height,
                mipLevels: 1, bindFlags: BindFlags.RenderTarget);
            using var small = gpu.Device.CreateTexture2D(desc);
            using (var target = gpu.Device.CreateRenderTargetView(small))
                gpu.DrawPicture(target, snapshot.View!, snapshot.Width, snapshot.Height, new(0, 0, width, height), 1);

            desc.BindFlags = BindFlags.None;
            desc.Usage = ResourceUsage.Staging;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            staging = gpu.Device.CreateTexture2D(desc);
            gpu.Context.CopyResource(staging, small);
        }
        catch (Exception error)
        {
            Dispose();
            if (RenderLoop.IsDeviceLost(gpu, error)) throw;
        }
    }

    public void Poll(FrameRenderer gpu)
    {
        if (request is null) return;
        try
        {
            if (!request.Task.IsCompleted)
            {
                var result = gpu.Context.Map(staging!, 0, MapMode.Read, MapFlags.DoNotWait, out var mapped);
                if (result == Vortice.DXGI.ResultCode.WasStillDrawing) return;
                result.CheckError();
                try
                {
                    int stride = width * 4;
                    var pixels = GC.AllocateUninitializedArray<byte>(stride * height);
                    for (int row = 0; row < height; row++)
                        Marshal.Copy(mapped.DataPointer + row * (int)mapped.RowPitch, pixels, row * stride, stride);
                    request.TrySetResult(new(width, height, pixels));
                }
                finally { gpu.Context.Unmap(staging!, 0); }
            }
        }
        catch (Exception error)
        {
            Dispose();
            if (RenderLoop.IsDeviceLost(gpu, error)) throw;
            return;
        }
        Dispose();
    }

    public void Dispose()
    {
        request?.TrySetResult(null);
        request = null;
        staging?.Dispose();
        staging = null;
    }
}
