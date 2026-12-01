using FFmpeg.AutoGen;
using OrchardScreen.Client;

namespace OrchardScreen.Windows.Video;

internal sealed unsafe class HevcDecoder : IDisposable
{
    private AVCodecContext* context;
    private AVPacket* packet;
    public long Errors { get; private set; }

    public HevcDecoder()
    {
        FFmpegLibrary.Initialize();
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_HEVC);
        if (codec == null) throw new NotSupportedException("This FFmpeg build has no HEVC decoder.");
        context = ffmpeg.avcodec_alloc_context3(codec);
        if (context == null) throw new OutOfMemoryException();

        try
        {
            context->thread_type = ffmpeg.FF_THREAD_SLICE;
            context->thread_count = Math.Min(8, Environment.ProcessorCount);
            context->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            int result = ffmpeg.avcodec_open2(context, codec, null);
            if (result < 0) throw new InvalidOperationException($"Opening the HEVC decoder failed ({result}).");
            packet = ffmpeg.av_packet_alloc();
            if (packet == null) throw new OutOfMemoryException();
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Send one complete Annex B strip. The caller owns the returned picture,
    /// which remains valid across subsequent Decode calls until the picture is disposed.</summary>
    public DecodedPicture? Decode(VideoAccessUnit unit)
    {
        ObjectDisposedException.ThrowIf(context == null, this);
        if (unit.Data.Length == 0) return DecodeError(); // An empty packet would flush the decoder.
        if (ffmpeg.av_new_packet(packet, unit.Data.Length) < 0) throw new OutOfMemoryException();
        try
        {
            // av_new_packet includes the zero padding required by libavcodec's bitstream readers.
            unit.Data.AsSpan().CopyTo(new Span<byte>(packet->data, packet->size));
            if (ffmpeg.avcodec_send_packet(context, packet) < 0) return DecodeError();
        }
        finally { ffmpeg.av_packet_unref(packet); }

        var frame = ffmpeg.av_frame_alloc();
        if (frame == null) throw new OutOfMemoryException();
        try
        {
            if (ffmpeg.avcodec_receive_frame(context, frame) < 0 || frame->decode_error_flags != 0)
                return DecodeError();
            var format = (AVPixelFormat)frame->format;
            if (format != AVPixelFormat.AV_PIX_FMT_YUV444P)
                throw new NotSupportedException($"Expected yuv444p, decoded {format}.");
            var picture = new DecodedPicture(frame);
            frame = null; // Ownership passes to the picture.
            return picture;
        }
        finally { ffmpeg.av_frame_free(&frame); }
    }

    private DecodedPicture? DecodeError()
    {
        Errors++;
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

    /// <summary>Address of the first row, for read-only access during this picture's lifetime.</summary>
    public nint Plane(int i) => (nint)Frame->data[PlaneIndex(i)];
    public int LineSize(int i) => Frame->linesize[PlaneIndex(i)];
    private static uint PlaneIndex(int i) => (uint)i < 3 ? (uint)i : throw new ArgumentOutOfRangeException(nameof(i));

    public void Dispose()
    {
        fixed (AVFrame** p = &owned) ffmpeg.av_frame_free(p); // Also unreferences the plane buffers.
    }
}
