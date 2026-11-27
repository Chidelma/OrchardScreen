using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;

namespace RfbDesk.App.Remote;

internal sealed class FrameRenderer : IDisposable
{
    // One oversized triangle. The rasterizer clips Actual-mode panning to the
    // target; UVs across the framebuffer viewport stay in source pixel space.
    private const string Shader = """
        struct Vertex { float4 position : SV_Position; float2 uv : TEXCOORD; };
        Vertex vs(uint id : SV_VertexID) {
            Vertex v;
            v.uv = float2((id << 1) & 2, id & 2);
            v.position = float4(v.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return v;
        }
        Texture2D frame : register(t0);
        SamplerState sampler0 : register(s0);
        float4 ps(Vertex v) : SV_Target { return float4(frame.Sample(sampler0, v.uv).rgb, 1); }
        """;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    private readonly ID3D11VertexShader vertex;
    private readonly ID3D11PixelShader pixel;
    private readonly ID3D11SamplerState point, linear;

    public FrameRenderer(DriverType driver)
    {
        D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        Device = device;
        Context = context;
        try
        {
            // ID3D10Multithread and ID3D11Multithread have the same IID and ABI.
            using var protection = Context.QueryInterface<ID3D11Multithread>();
            protection.SetMultithreadProtected(true);
            var vs = Compiler.Compile(Shader, "vs", "RemoteFrame", "vs_5_0");
            var ps = Compiler.Compile(Shader, "ps", "RemoteFrame", "ps_5_0");
            vertex = Device.CreateVertexShader(vs.Span);
            pixel = Device.CreatePixelShader(ps.Span);
            point = Device.CreateSamplerState(SamplerDescription.PointClamp);
            linear = Device.CreateSamplerState(SamplerDescription.LinearClamp);
        }
        catch { Dispose(); throw; }
    }

    public void Draw(ID3D11RenderTargetView target, ID3D11ShaderResourceView source, Viewport view)
    {
        Context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport((float)view.Left, (float)view.Top,
            (float)(view.FrameWidth * view.Scale), (float)(view.FrameHeight * view.Scale));
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.VSSetShader(vertex);
        Context.PSSetShader(pixel);
        Context.PSSetShaderResource(0, source);
        Context.PSSetSampler(0, view.Scale == 1 ? point : linear);
        Context.Draw(3, 0);
        Context.PSUnsetShaderResource(0);
        Context.UnsetRenderTargets();
    }

    public void Dispose()
    {
        linear?.Dispose();
        point?.Dispose();
        pixel?.Dispose();
        vertex?.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
