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
        SamplerState sampler0 : register(s0);
        """;

    private const string RgbShader = Shader + """
        Texture2D frame : register(t0);
        float4 ps(Vertex v) : SV_Target { return float4(frame.Sample(sampler0, v.uv).rgb, 1); }
        """;

    private const string YuvShader = Shader + """
        Texture2D<float> luma : register(t0);
        Texture2D<float> u : register(t1);
        Texture2D<float> v : register(t2);
        float4 ps(Vertex input) : SV_Target {
            float y = luma.Sample(sampler0, input.uv);
            float cb = u.Sample(sampler0, input.uv) - 128.0 / 255.0;
            float cr = v.Sample(sampler0, input.uv) - 128.0 / 255.0;
            float3 rgb = float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
            return float4(saturate(rgb), 1);
        }
        """;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    private readonly ID3D11VertexShader vertex;
    private readonly ID3D11PixelShader pixel, yuvPixel;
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
            var ps = Compiler.Compile(RgbShader, "ps", "RemoteFrame", "ps_5_0");
            vertex = Device.CreateVertexShader(vs.Span);
            pixel = Device.CreatePixelShader(ps.Span);
            var yuv = Compiler.Compile(YuvShader, "ps", "VideoCanvas", "ps_5_0");
            yuvPixel = Device.CreatePixelShader(yuv.Span);
            point = Device.CreateSamplerState(SamplerDescription.PointClamp);
            linear = Device.CreateSamplerState(SamplerDescription.LinearClamp);
        }
        catch { Dispose(); throw; }
    }

    public void Draw(ID3D11RenderTargetView target, ID3D11ShaderResourceView source, Viewport view)
    {
        PrepareDraw(target, view, pixel);
        Context.PSSetShaderResource(0, source);
        Context.Draw(3, 0);
        Context.PSUnsetShaderResource(0);
        Context.UnsetRenderTargets();
    }

    public void DrawYuv(ID3D11RenderTargetView target, VideoCanvas canvas, Viewport view)
    {
        PrepareDraw(target, view, yuvPixel);
        Context.PSSetShaderResource(0, canvas.Y);
        Context.PSSetShaderResource(1, canvas.U);
        Context.PSSetShaderResource(2, canvas.V);
        Context.Draw(3, 0);
        Context.PSUnsetShaderResource(0);
        Context.PSUnsetShaderResource(1);
        Context.PSUnsetShaderResource(2);
        Context.UnsetRenderTargets();
    }

    private void PrepareDraw(ID3D11RenderTargetView target, Viewport view, ID3D11PixelShader shader)
    {
        Context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport((float)view.Left, (float)view.Top,
            (float)(view.FrameWidth * view.Scale), (float)(view.FrameHeight * view.Scale));
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.VSSetShader(vertex);
        Context.PSSetShader(shader);
        Context.PSSetSampler(0, view.Scale == 1 ? point : linear);
    }

    public void Dispose()
    {
        linear?.Dispose();
        point?.Dispose();
        yuvPixel?.Dispose();
        pixel?.Dispose();
        vertex?.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
