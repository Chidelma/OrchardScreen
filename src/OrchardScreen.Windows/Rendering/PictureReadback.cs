using OrchardScreen.Viewer.Rendering;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

/// <summary>A card-sized copy of the picture on screen, as tightly packed BGRA rows.</summary>
internal readonly record struct CapturedPicture(int Width, int Height, byte[] Pixels);

/// <summary>Reads the drawn picture back from the GPU for the launcher's screen pictures.</summary>
internal static class PictureReadback
{
    /// <summary>Copies <paramref name="rect"/> of the drawn frame, before it's presented, and shrinks it on the CPU.</summary>
    public static unsafe CapturedPicture? Read(FrameRenderer gpu, ID3D11Texture2D frame, PictureRect rect)
    {
        var size = frame.Description;
        int left = Math.Max(0, (int)Math.Floor(rect.Left)), top = Math.Max(0, (int)Math.Floor(rect.Top));
        int right = Math.Min((int)size.Width, (int)Math.Ceiling(rect.Left + rect.Width));
        int bottom = Math.Min((int)size.Height, (int)Math.Ceiling(rect.Top + rect.Height));
        if (right <= left || bottom <= top) return null;
        int width = right - left, height = bottom - top;
        var desc = new Texture2DDescription(size.Format, (uint)width, (uint)height, mipLevels: 1,
            bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
        using var staging = gpu.Device.CreateTexture2D(desc);
        gpu.Context.CopySubresourceRegion(staging, 0, 0, 0, 0, frame, 0, new Box(left, top, 0, right, bottom, 1));
        var mapped = gpu.Context.Map(staging, 0, MapMode.Read);
        try
        {
            var rows = new ReadOnlySpan<byte>((void*)mapped.DataPointer, checked((int)mapped.RowPitch * height));
            var (w, h, pixels) = ScreenPictures.Shrink(rows, width, height, (int)mapped.RowPitch);
            return new(w, h, pixels);
        }
        finally { gpu.Context.Unmap(staging, 0); }
    }
}
