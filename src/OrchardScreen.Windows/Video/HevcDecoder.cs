using FFmpeg.AutoGen;
using OrchardScreen.Client;

namespace OrchardScreen.Windows.Video;

internal enum DecoderBackend { Auto, Nvdec, Software }

internal sealed unsafe class HevcDecoder : IDisposable
{
    // libavcodec retains the function pointer and calls it again on SPS changes.
    private static readonly AVCodecContext_get_format SelectCuda = (_, formats) =>
    {
        for (var p = formats; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            if (*p == AVPixelFormat.AV_PIX_FMT_CUDA) return *p;
        return AVPixelFormat.AV_PIX_FMT_NONE;
    };

    private readonly AVCodec* codec;
    private readonly DecoderBackend preference;
    private AVCodecContext* context;
    private AVPacket* packet;
    public long Errors { get; private set; }
    public DecoderBackend Backend { get; private set; }
    public string? FallbackReason { get; private set; }

    public HevcDecoder(DecoderBackend preference = DecoderBackend.Auto, string? cudaDevice = null)
    {
        this.preference = preference;
        FFmpegLibrary.Initialize();
        codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_HEVC);
        if (codec == null) throw new NotSupportedException("This FFmpeg build has no HEVC decoder.");
        try
        {
            if (preference != DecoderBackend.Software)
            {
                try { Open(DecoderBackend.Nvdec, cudaDevice); }
                catch (InvalidOperationException e) when (preference == DecoderBackend.Auto)
                {
                    FallbackReason = e.Message;
                }
            }
            if (context == null) Open(DecoderBackend.Software);
            packet = ffmpeg.av_packet_alloc();
            if (packet == null) throw new OutOfMemoryException();
        }
        catch { Dispose(); throw; }
    }

    private void Open(DecoderBackend backend, string? device = null)
    {
        var next = ffmpeg.avcodec_alloc_context3(codec);
        if (next == null) throw new OutOfMemoryException();
        try
        {
            next->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            next->thread_type = ffmpeg.FF_THREAD_SLICE;
            next->thread_count = backend == DecoderBackend.Nvdec ? 1 : Math.Min(8, Environment.ProcessorCount);
            if (backend == DecoderBackend.Nvdec)
            {
                int created = ffmpeg.av_hwdevice_ctx_create(&next->hw_device_ctx,
                    AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA, device, null, 0);
                if (created < 0) throw new InvalidOperationException($"Creating the CUDA device failed ({created}).");
                next->get_format = SelectCuda;
            }
            int opened = ffmpeg.avcodec_open2(next, codec, null);
            if (opened < 0) throw new InvalidOperationException($"Opening the {backend} HEVC decoder failed ({opened}).");
        }
        catch
        {
            ffmpeg.avcodec_free_context(&next);
            throw;
        }
        fixed (AVCodecContext** c = &context) ffmpeg.avcodec_free_context(c);
        context = next;
        Backend = backend;
    }

    // Only the decode worker changes backend. Published pictures retain their own FFmpeg references.
    public void UseSoftware(string reason)
    {
        ObjectDisposedException.ThrowIf(context == null, this);
        if (Backend == DecoderBackend.Software) return;
        if (preference == DecoderBackend.Nvdec) throw new InvalidOperationException(reason);
        Open(DecoderBackend.Software);
        FallbackReason = reason;
    }

    /// <summary>Send one complete Annex B strip. The caller owns the returned picture,
    /// which remains valid across subsequent Decode calls until the picture is disposed.</summary>
    public DecodedPicture? Decode(VideoAccessUnit unit)
    {
        ObjectDisposedException.ThrowIf(context == null, this);
        if (unit.Data.Length == 0) { Errors++; return null; } // An empty packet would flush the decoder.
        try { return DecodeStrip(unit.Data); }
        catch (InvalidOperationException e) when (Backend == DecoderBackend.Nvdec && preference == DecoderBackend.Auto)
        {
            UseSoftware(e.Message);
            // A fresh context can immediately replay an independent base picture. P strips need
            // the receiver's FIR and cached parameter sets before the worker can acknowledge them.
            return unit.Irap && unit.Strip == 0 ? DecodeStrip(unit.Data) : null;
        }
    }

    private DecodedPicture? DecodeStrip(byte[] data)
    {
        if (ffmpeg.av_new_packet(packet, data.Length) < 0) throw new OutOfMemoryException();
        try
        {
            // av_new_packet includes the zero padding required by libavcodec's bitstream readers.
            data.AsSpan().CopyTo(new Span<byte>(packet->data, packet->size));
            int sent = ffmpeg.avcodec_send_packet(context, packet);
            if (sent < 0) return DecodeError("avcodec_send_packet", sent);
        }
        finally { ffmpeg.av_packet_unref(packet); }

        var frame = ffmpeg.av_frame_alloc();
        if (frame == null) throw new OutOfMemoryException();
        try
        {
            int received = ffmpeg.avcodec_receive_frame(context, frame);
            if (received < 0) return DecodeError("avcodec_receive_frame", received);
            if (frame->decode_error_flags != 0) return DecodeError("decode_error_flags", frame->decode_error_flags);
            var format = (AVPixelFormat)frame->format;
            if (Backend == DecoderBackend.Nvdec)
            {
                if (format != AVPixelFormat.AV_PIX_FMT_CUDA || frame->hw_frames_ctx == null ||
                    ((AVHWFramesContext*)frame->hw_frames_ctx->data)->sw_format != AVPixelFormat.AV_PIX_FMT_YUV444P)
                    throw new InvalidOperationException("NVDEC did not produce a planar YUV444P CUDA frame.");
            }
            else if (format != AVPixelFormat.AV_PIX_FMT_YUV444P)
                throw new NotSupportedException($"Expected yuv444p, decoded {format}.");
            var picture = new DecodedPicture(frame);
            frame = null; // Ownership passes to the picture.
            return picture;
        }
        finally { ffmpeg.av_frame_free(&frame); }
    }

    private DecodedPicture? DecodeError(string operation, int code)
    {
        Errors++;
        if (Backend == DecoderBackend.Nvdec) throw new InvalidOperationException($"NVDEC {operation} failed ({code}).");
        return null;
    }

    /// <summary>Discards reference pictures and preserves the session's parameter sets for the refresh IDR.</summary>
    public void ResetReferences()
    {
        ObjectDisposedException.ThrowIf(context == null, this);
        ffmpeg.avcodec_flush_buffers(context);
    }

    public void Dispose()
    {
        fixed (AVPacket** p = &packet) ffmpeg.av_packet_free(p);
        fixed (AVCodecContext** c = &context) ffmpeg.avcodec_free_context(c);
    }
}

/// <summary>Owns one FFmpeg frame and its plane references until disposed.</summary>
internal sealed unsafe class DecodedPicture(AVFrame* frame) : IDisposable
{
    private AVFrame* owned = frame;
    private AVFrame* Frame => owned != null ? owned : throw new ObjectDisposedException(nameof(DecodedPicture));
    public int Width => Frame->width;
    public int Height => Frame->height;
    internal AVHWFramesContext* HardwareFrames => Frame->hw_frames_ctx == null
        ? null : (AVHWFramesContext*)Frame->hw_frames_ctx->data;
    public bool IsHardware => HardwareFrames != null;

    // The public AVCUDADeviceContext begins with CUcontext and CUstream (libavutil/hwcontext_cuda.h).
    // FFmpeg.AutoGen does not bind the CUDA-specific struct.
    private nint* CudaDevice => IsHardware ? (nint*)HardwareFrames->device_ctx->hwctx
        : throw new InvalidOperationException("The picture is in system memory.");
    public nint CudaContext => CudaDevice[0];
    public nint CudaStream => CudaDevice[1];

    /// <summary>Read-only plane address in the frame's memory domain (device address for CUDA).</summary>
    public nint Plane(int i) => (nint)Frame->data[PlaneIndex(i)];
    public int LineSize(int i) => Frame->linesize[PlaneIndex(i)];
    private static uint PlaneIndex(int i) => (uint)i < 3 ? (uint)i : throw new ArgumentOutOfRangeException(nameof(i));

    /// <summary>Transfer a CUDA picture's three planes to an independently owned CPU frame.</summary>
    public DecodedPicture Download()
    {
        var frame = Frame;
        if (!IsHardware) throw new InvalidOperationException("The picture is already in system memory.");
        var host = ffmpeg.av_frame_alloc();
        if (host == null) throw new OutOfMemoryException();
        try
        {
            host->format = (int)AVPixelFormat.AV_PIX_FMT_YUV444P;
            int result = ffmpeg.av_hwframe_transfer_data(host, frame, 0);
            if (result < 0) throw new InvalidOperationException($"Downloading the NVDEC frame failed ({result}).");
            var picture = new DecodedPicture(host);
            host = null;
            return picture;
        }
        finally { ffmpeg.av_frame_free(&host); }
    }

    public void Dispose()
    {
        fixed (AVFrame** p = &owned) ffmpeg.av_frame_free(p); // Also unreferences the plane buffers.
    }
}
