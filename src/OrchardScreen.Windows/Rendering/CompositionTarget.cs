using System.Numerics;
using Microsoft.Win32.SafeHandles;
using OrchardScreen.Desktop.Rendering;
using Vortice.DXGI;
using Vortice.Direct3D11;

namespace OrchardScreen.Windows.Rendering;

internal sealed class CompositionTarget : IDisposable
{
    public IDXGISwapChain2 Chain { get; }
    public EventWaitHandle Ready { get; }
    public ID3D11RenderTargetView Target { get; private set; } = null!;
    private SurfaceSize size;
    private const SwapChainFlags Flags = SwapChainFlags.FrameLatencyWaitableObject;

    public CompositionTarget(FrameRenderer gpu, SurfaceSize initial)
    {
        using var device = gpu.Device.QueryInterface<IDXGIDevice>();
        using var adapter = device.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var desc = new SwapChainDescription1
        {
            Width = (uint)initial.Width, Height = (uint)initial.Height, Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2, BufferUsage = Usage.RenderTargetOutput, SampleDescription = new(1, 0),
            Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore, SwapEffect = SwapEffect.FlipSequential,
            Flags = Flags
        };
        using var chain = factory.CreateSwapChainForComposition(gpu.Device, desc);
        Chain = chain.QueryInterface<IDXGISwapChain2>();
        try
        {
            Chain.MaximumFrameLatency = 1;
            Ready = new EventWaitHandle(false, EventResetMode.AutoReset);
            Ready.SafeWaitHandle = new SafeWaitHandle(Chain.FrameLatencyWaitableObject, true);
            Resize(gpu, initial);
        }
        catch { Dispose(); throw; }
    }

    public void Resize(FrameRenderer gpu, SurfaceSize next)
    {
        if (size == next) return;
        if (Target is null || size.Width != next.Width || size.Height != next.Height)
        {
            if (Target is not null)
            {
                Target.Dispose();
                Target = null!;
                Chain.ResizeBuffers(2, (uint)next.Width, (uint)next.Height, Format.Unknown, Flags).CheckError();
            }
            using var back = Chain.GetBuffer<ID3D11Texture2D>(0);
            Target = gpu.Device.CreateRenderTargetView(back);
        }
        Chain.MatrixTransform = Matrix3x2.CreateScale(1 / next.DpiX, 1 / next.DpiY);
        size = next;
    }

    public void Dispose()
    {
        Target?.Dispose();
        Ready?.Dispose();
        Chain.Dispose();
    }
}
