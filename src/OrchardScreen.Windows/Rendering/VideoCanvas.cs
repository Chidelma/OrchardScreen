using OrchardScreen.Client;
using OrchardScreen.Windows.Video;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

/// <summary>The resident YUV planes for decoded strips. The viewer presents them once all rows have been uploaded.</summary>
internal sealed class VideoCanvas : IDisposable
{
    private readonly ID3D11Texture2D[] planes = new ID3D11Texture2D[3];
    private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[3];
    private CudaPlaneUpload? cuda;
    private int width, height, stripHeight, missing;
    private int generation;
    private bool[] covered = [];

    internal MediaSession? Media { get; private init; }
    public int Width => width;
    public int Height => height;
    public bool Complete => width > 0 && missing == 0;
    public ID3D11ShaderResourceView Y => views[0];
    public ID3D11ShaderResourceView U => views[1];
    public ID3D11ShaderResourceView V => views[2];

    /// <summary>The first batch of a generation contains every visible strip. Keep the previous
    /// texture drawable until its replacement is fully uploaded on this D3D context.</summary>
    public static bool Upload(FrameRenderer gpu, DecodedStripBatch batch, ref VideoCanvas? current,
        Action<string>? interopFailure = null, MediaSession? media = null)
    {
        bool replace = current is null || current.generation != batch.Generation || current.Media != media;
        var target = replace ? new VideoCanvas { Media = media } : current!;
        try
        {
            if (replace)
            {
                var first = batch.Pictures[0].Picture;
                target.Resize(gpu, first.Width, batch.CanvasHeight, first.Height);
                target.generation = batch.Generation;
            }
            if (!target.ApplyBatch(gpu, batch.Pictures, interopFailure) || !target.Complete) return false;
            if (replace)
            {
                current?.Dispose();
                current = target;
            }
            return true;
        }
        finally
        {
            if (!ReferenceEquals(target, current)) target.Dispose();
        }
    }

    private bool ApplyBatch(FrameRenderer gpu, List<StripPicture> pictures, Action<string>? interopFailure)
    {
        DecodedPicture? hardware = null;
        foreach (var strip in pictures)
        {
            if ((strip.Picture.Width, strip.Picture.Height) != (width, stripHeight)) return false;
            if (strip.Picture.IsHardware) hardware = strip.Picture;
        }

        bool download = false;
        if (hardware is null)
        {
            // An IDR can switch to software without replacing the canvas.
            ReleaseCuda();
        }
        else
        {
            try
            {
                cuda ??= new CudaPlaneUpload(hardware, planes);
                cuda.Copy(pictures, height);
            }
            catch (Exception ex) when (ex is VideoUploadException || CudaPlaneUpload.MissingDriver(ex))
            {
                ReleaseCuda();
                gpu.Device.DeviceRemovedReason.CheckError();
                if (interopFailure is null) throw;
                interopFailure(ex is VideoUploadException ? ex.Message : "The CUDA driver interop API is unavailable.");
                download = true;
            }
        }
        // Switching decoders on an independently decodable strip can produce a mixed batch.
        foreach (var strip in pictures)
        {
            if ((uint)strip.Strip >= covered.Length) continue;
            if (!strip.Picture.IsHardware) UploadPlanes(gpu, strip.Strip, strip.Picture);
            else if (download)
            {
                try
                {
                    using var host = strip.Picture.Download();
                    UploadPlanes(gpu, strip.Strip, host);
                }
                catch (InvalidOperationException ex)
                {
                    gpu.Device.DeviceRemovedReason.CheckError();
                    throw new VideoUploadException(ex.Message, ex);
                }
            }
            MarkCovered(strip.Strip);
        }
        return true;
    }

    public void Resize(FrameRenderer gpu, int width, int height, int stripHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stripHeight);
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height,
            mipLevels: 1, bindFlags: BindFlags.ShaderResource);
        Dispose();
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                planes[i] = gpu.Device.CreateTexture2D(desc);
                views[i] = gpu.Device.CreateShaderResourceView(planes[i]);
            }
            this.width = width;
            this.height = height;
            this.stripHeight = stripHeight;
            covered = new bool[(height + stripHeight - 1) / stripHeight];
            missing = covered.Length;
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Copies one strip, clipped to the canvas; a strip entirely below it is ignored. False when the
    /// picture's size differs from the canvas's strips, which leaves the canvas unchanged.</summary>
    public bool Apply(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        if ((picture.Width, picture.Height) != (width, stripHeight)) return false;
        if ((uint)strip >= covered.Length) return true;
        UploadPlanes(gpu, strip, picture);
        MarkCovered(strip);
        return true;
    }

    private void UploadPlanes(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        if (picture.IsHardware) throw new InvalidOperationException("CPU upload requires a frame in system memory.");
        int top = strip * stripHeight;
        var box = new Box(0, top, 0, width, top + Math.Min(stripHeight, height - top), 1);
        for (int i = 0; i < planes.Length; i++)
            gpu.Context.UpdateSubresource(planes[i], 0, box, picture.Plane(i), checked((uint)picture.LineSize(i)), 0);
    }

    private void MarkCovered(int strip)
    {
        if (!covered[strip])
        {
            covered[strip] = true;
            missing--;
        }
    }

    private void ReleaseCuda()
    {
        cuda?.Dispose();
        cuda = null;
    }

    public void Dispose()
    {
        ReleaseCuda();
        foreach (var view in views) view?.Dispose();
        foreach (var plane in planes) plane?.Dispose();
        Array.Clear(views);
        Array.Clear(planes);
        width = height = stripHeight = missing = 0;
        covered = [];
    }
}
