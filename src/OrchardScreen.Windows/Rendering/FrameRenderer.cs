using OrchardScreen.Desktop.Rendering;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.Direct3D;
using Color4 = Vortice.Mathematics.Color4;
using static Vortice.Direct3D11.D3D11;

namespace OrchardScreen.Windows.Rendering;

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

    private const string RgbShader = """
        Texture2D frame : register(t0);
        float3 ReadPixel(float2 uv) { return frame.Sample(sampler0, uv).rgb; }
        float3 ToRgb(float3 channels) { return channels; }
        """;

    private const string YuvShader = """
        Texture2D<float> luma : register(t0);
        Texture2D<float> u : register(t1);
        Texture2D<float> v : register(t2);
        float3 ReadPixel(float2 uv) {
            return float3(luma.Sample(sampler0, uv), u.Sample(sampler0, uv), v.Sample(sampler0, uv));
        }
        float3 ToRgb(float3 channels) {
            float y = channels.x, cb = channels.y - 128.0 / 255.0, cr = channels.z - 128.0 / 255.0;
            return saturate(float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb));
        }
        """;

    private const string FilterShader = """
        float4 ps(Vertex input) : SV_Target {
            float2 uv = input.uv;
        #if REDUCE_X || REDUCE_Y
            // Sample each half of the output pixel's footprint on strongly reduced axes.
            // At aligned 4:1 scale the linear sampler weights all four source texels equally.
            float2 offset = 0.25 * float2(REDUCE_X * ddx(uv.x), REDUCE_Y * ddy(uv.y));
            float3 channels = ReadPixel(uv - offset) + ReadPixel(uv + offset);
        #if REDUCE_X && REDUCE_Y
            offset.y = -offset.y;
            channels = (channels + ReadPixel(uv - offset) + ReadPixel(uv + offset)) * 0.25;
        #else
            channels *= 0.5;
        #endif
        #else
            float3 channels = ReadPixel(uv);
        #endif
            return float4(ToRgb(channels), 1);
        }
        """;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    private readonly ID3D11VertexShader vertex;
    private readonly ID3D11PixelShader?[] rgbShaders = new ID3D11PixelShader?[4], yuvShaders = new ID3D11PixelShader?[4];
    private readonly ID3D11SamplerState point, linear;
    private readonly ID3D11BlendState fade;

    public FrameRenderer(DriverType driver, bool preferNvdecAdapter = false)
    {
        using var adapter = preferNvdecAdapter && driver == DriverType.Hardware ? CudaPlaneUpload.FindDecoderAdapter() : null;
        var result = D3D11CreateDevice(adapter, adapter is null ? driver : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0], out var device, out _, out var context);
        if (result.Failure && adapter is not null)
            result = D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
                out device, out _, out context);
        result.CheckError();
        Device = device;
        Context = context;
        try
        {
            // ID3D10Multithread and ID3D11Multithread have the same IID and ABI.
            using var protection = Context.QueryInterface<ID3D11Multithread>();
            protection.SetMultithreadProtected(true);
            var vs = Compiler.Compile(Shader, "vs", "RemoteFrame", "vs_5_0");
            vertex = Device.CreateVertexShader(vs.Span);
            point = Device.CreateSamplerState(SamplerDescription.PointClamp);
            linear = Device.CreateSamplerState(SamplerDescription.LinearClamp);
            var blend = new BlendDescription(Blend.BlendFactor, Blend.InverseBlendFactor);
            fade = Device.CreateBlendState(blend);
        }
        catch { Dispose(); throw; }
    }

    public void Draw(ID3D11RenderTargetView target, ID3D11ShaderResourceView source, Viewport view)
    {
        Clear(target);
        DrawPicture(target, source, view.SourceWidth, view.SourceHeight, PictureRect.Of(view), 1);
    }

    public void DrawYuv(ID3D11RenderTargetView target, VideoCanvas canvas, Viewport view)
    {
        Clear(target);
        DrawPicture(target, canvas, PictureRect.Of(view), 1);
    }

    public void Clear(ID3D11RenderTargetView target) => Context.ClearRenderTargetView(target, new Color4(0, 0, 0, 1));

    /// <summary>Draws a BGRA picture stretched to <paramref name="rect"/>, over what the target already holds.</summary>
    public void DrawPicture(ID3D11RenderTargetView target, ID3D11ShaderResourceView source, int sourceWidth, int sourceHeight,
        PictureRect rect, double opacity)
    {
        PrepareDraw(target, rect, sourceWidth, sourceHeight, video: false, opacity);
        Context.PSSetShaderResource(0, source);
        Context.Draw(3, 0);
        Context.PSUnsetShaderResource(0);
        Context.UnsetRenderTargets();
    }

    public void DrawPicture(ID3D11RenderTargetView target, VideoCanvas canvas, PictureRect rect, double opacity)
    {
        PrepareDraw(target, rect, canvas.Width, canvas.Height, video: true, opacity);
        Context.PSSetShaderResource(0, canvas.Y);
        Context.PSSetShaderResource(1, canvas.U);
        Context.PSSetShaderResource(2, canvas.V);
        Context.Draw(3, 0);
        Context.PSUnsetShaderResource(0);
        Context.PSUnsetShaderResource(1);
        Context.PSUnsetShaderResource(2);
        Context.UnsetRenderTargets();
    }

    private void PrepareDraw(ID3D11RenderTargetView target, PictureRect rect, int sourceWidth, int sourceHeight, bool video, double opacity)
    {
        float width = (float)rect.Width, height = (float)rect.Height, alpha = (float)opacity;
        Context.OMSetRenderTargets(target);
        // Opacity mixes with the target through the blend factor, so the shaders stay opaque.
        Context.OMSetBlendState(alpha < 1 ? fade : null, new Color4(alpha, alpha, alpha, alpha));
        Context.RSSetViewport((float)rect.Left, (float)rect.Top, width, height);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.VSSetShader(vertex);
        Context.PSSetShader(PixelShader(video, sourceWidth > 2 * width, sourceHeight > 2 * height));
        Context.PSSetSampler(0, width == sourceWidth && height == sourceHeight ? point : linear);
    }

    // Compile each sampling pattern on first use. Ordinary scaling keeps its single-sample shader.
    private ID3D11PixelShader PixelShader(bool video, bool reduceX, bool reduceY)
    {
        var shaders = video ? yuvShaders : rgbShaders;
        int index = (reduceX ? 1 : 0) | (reduceY ? 2 : 0);
        if (shaders[index] is { } shader) return shader;
        var defines = $"#define REDUCE_X {(reduceX ? 1 : 0)}\n#define REDUCE_Y {(reduceY ? 1 : 0)}\n";
        string source = defines + Shader + (video ? YuvShader : RgbShader) + FilterShader;
        var code = Compiler.Compile(source, "ps", video ? "VideoCanvas" : "RemoteFrame", "ps_5_0");
        return shaders[index] = Device.CreatePixelShader(code.Span);
    }

    public void Dispose()
    {
        fade?.Dispose();
        linear?.Dispose();
        point?.Dispose();
        foreach (var shader in yuvShaders) shader?.Dispose();
        foreach (var shader in rgbShaders) shader?.Dispose();
        vertex?.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
