using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using OrchardScreen.Windows.Video;
using Vortice.DXGI;
using ID3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace OrchardScreen.Windows.Rendering;

internal sealed class VideoUploadException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Registers the three canvas textures once. The FFmpeg device reference keeps
/// their CUDA context alive even after the decoder has moved on to another generation.</summary>
internal sealed unsafe class CudaPlaneUpload : IDisposable
{
    private readonly nint context, stream;
    private AVBufferRef* device;
    private readonly nint[] resources = new nint[3];
    private bool mapped;

    // FFmpeg's default CUDA device is ordinal zero. Virtual display adapters can have
    // the same NVIDIA name and vendor ID as the real adapter while rejecting interop.
    internal static IDXGIAdapter1? FindDecoderAdapter()
    {
        try
        {
            if (cuInit(0) != 0) return null;
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                    if (cuD3D11GetDevice(out int ordinal, adapter.NativePointer) == 0 && ordinal == 0)
                        return adapter.QueryInterface<IDXGIAdapter1>();
            }
            return null;
        }
        catch (Exception ex) when (MissingDriver(ex)) { return null; }
    }

    internal CudaPlaneUpload(DecodedPicture first, ID3D11Texture2D[] planes)
    {
        context = first.CudaContext;
        stream = first.CudaStream;
        device = ffmpeg.av_buffer_ref(first.HardwareFrames->device_ref);
        if (device == null) throw new OutOfMemoryException();
        try
        {
            using var current = new CurrentContext(context);
            for (int i = 0; i < resources.Length; i++)
                Check(cuGraphicsD3D11RegisterResource(out resources[i], planes[i].NativePointer, 0),
                    nameof(cuGraphicsD3D11RegisterResource));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Copy(List<StripPicture> pictures, int canvasHeight)
    {
        using var current = new CurrentContext(context);
        fixed (nint* handles = resources)
        {
            Check(cuGraphicsMapResources(3, handles, stream), nameof(cuGraphicsMapResources));
            mapped = true;
            bool failed = true;
            try
            {
                nint* arrays = stackalloc nint[3];
                for (int i = 0; i < 3; i++)
                    Check(cuGraphicsSubResourceGetMappedArray(out arrays[i], handles[i], 0, 0),
                        nameof(cuGraphicsSubResourceGetMappedArray));
                foreach (var strip in pictures)
                {
                    var picture = strip.Picture;
                    long top = (long)strip.Strip * picture.Height;
                    if (!picture.IsHardware || (ulong)top >= (ulong)canvasHeight) continue;
                    if (picture.CudaContext != context || picture.CudaStream != stream)
                        throw new VideoUploadException("CUDA picture belongs to a different decoder device or stream.");
                    for (int i = 0; i < 3; i++)
                    {
                        var copy = new Memcpy2D
                        {
                            SourceType = 2, // CU_MEMORYTYPE_DEVICE
                            SourceDevice = picture.Plane(i),
                            SourcePitch = (nuint)picture.LineSize(i),
                            DestinationType = 3, // CU_MEMORYTYPE_ARRAY
                            DestinationArray = arrays[i],
                            DestinationY = (nuint)top,
                            WidthInBytes = (nuint)picture.Width,
                            Height = (nuint)Math.Min(picture.Height, canvasHeight - top),
                        };
                        Check(cuMemcpy2DAsync_v2(ref copy, stream), nameof(cuMemcpy2DAsync_v2));
                    }
                }
                failed = false;
            }
            finally
            {
                int unmap = cuGraphicsUnmapResources(3, handles, stream);
                if (unmap == 0) mapped = false;
                // The caller releases the source AVFrames as soon as Upload returns.
                int sync = cuStreamSynchronize(stream);
                if (!failed)
                {
                    Check(unmap, nameof(cuGraphicsUnmapResources));
                    Check(sync, nameof(cuStreamSynchronize));
                }
            }
        }
    }

    public void Dispose()
    {
        if (device == null) return;
        try
        {
            // Device removal can invalidate the registrations and the context together.
            // Release every successfully registered plane, including a partial constructor.
            if (cuCtxPushCurrent_v2(context) == 0)
            {
                try
                {
                    fixed (nint* handles = resources)
                        if (mapped) cuGraphicsUnmapResources(3, handles, stream);
                    foreach (nint resource in resources)
                        if (resource != 0) cuGraphicsUnregisterResource(resource);
                }
                finally { cuCtxPopCurrent_v2(out _); }
            }
        }
        catch (Exception ex) when (MissingDriver(ex)) { }
        finally { fixed (AVBufferRef** p = &device) ffmpeg.av_buffer_unref(p); }
    }

    internal static bool MissingDriver(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private static void Check(int result, string operation)
    {
        if (result != 0) throw new VideoUploadException($"{operation} failed with CUDA error {result}.");
    }

    private readonly ref struct CurrentContext
    {
        public CurrentContext(nint ctx) => Check(cuCtxPushCurrent_v2(ctx), nameof(cuCtxPushCurrent_v2));
        public void Dispose() => _ = cuCtxPopCurrent_v2(out _);
    }

    // CUDA_MEMCPY2D from the x64 CUDA driver ABI.
    [StructLayout(LayoutKind.Sequential)]
    private struct Memcpy2D
    {
        public nuint SourceX, SourceY;
        public int SourceType;
        public nint SourceHost, SourceDevice, SourceArray;
        public nuint SourcePitch, DestinationX, DestinationY;
        public int DestinationType;
        public nint DestinationHost, DestinationDevice, DestinationArray;
        public nuint DestinationPitch, WidthInBytes, Height;
    }

    [DllImport("nvcuda.dll")] private static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll")] private static extern int cuD3D11GetDevice(out int device, nint adapter);
    [DllImport("nvcuda.dll")] private static extern int cuCtxPushCurrent_v2(nint context);
    [DllImport("nvcuda.dll")] private static extern int cuCtxPopCurrent_v2(out nint context);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsD3D11RegisterResource(out nint resource, nint texture, uint flags);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsUnregisterResource(nint resource);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsMapResources(uint count, nint* resources, nint stream);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsUnmapResources(uint count, nint* resources, nint stream);
    [DllImport("nvcuda.dll")] private static extern int cuGraphicsSubResourceGetMappedArray(out nint array, nint resource, uint layer, uint mip);
    [DllImport("nvcuda.dll")] private static extern int cuMemcpy2DAsync_v2(ref Memcpy2D copy, nint stream);
    [DllImport("nvcuda.dll")] private static extern int cuStreamSynchronize(nint stream);
}
