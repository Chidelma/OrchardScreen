using FFmpeg.AutoGen;

namespace OrchardScreen.Windows.Audio;

/// <summary>Decodes a raw AAC-ELD access unit from the Mac's PT 101 stream to interleaved PCM16.</summary>
internal sealed unsafe class AacEldDecoder : IDisposable
{
    // AudioSpecificConfig for the observed system-audio stream: object type 39, 48 kHz,
    // stereo, 480 samples per packet, no low-delay SBR. Each RTP payload is one access unit.
    private static ReadOnlySpan<byte> Configuration => [0xF8, 0xE6, 0x50, 0x00];
    private AVCodecContext* context;
    private AVPacket* packet;
    private AVFrame* frame;

    public int SampleRate { get; private set; }
    public int Channels { get; private set; }

    public AacEldDecoder()
    {
        FFmpegLibrary.Initialize();
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec == null) throw new NotSupportedException("This FFmpeg build has no AAC decoder.");
        try
        {
            context = ffmpeg.avcodec_alloc_context3(codec);
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (context == null || packet == null || frame == null) throw new OutOfMemoryException();
            context->sample_rate = 48000;
            ffmpeg.av_channel_layout_default(&context->ch_layout, 2);
            context->extradata = (byte*)ffmpeg.av_mallocz((nuint)(Configuration.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
            if (context->extradata == null) throw new OutOfMemoryException();
            context->extradata_size = Configuration.Length;
            Configuration.CopyTo(new Span<byte>(context->extradata, Configuration.Length));
            if (ffmpeg.avcodec_open2(context, codec, null) < 0)
                throw new NotSupportedException("FFmpeg could not open the AAC-ELD decoder.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public short[]? Decode(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(context == null, this);
        if (payload.IsEmpty) return null;
        ffmpeg.av_packet_unref(packet);
        ffmpeg.av_frame_unref(frame);
        if (ffmpeg.av_new_packet(packet, payload.Length) < 0) throw new OutOfMemoryException();
        payload.CopyTo(new Span<byte>(packet->data, payload.Length));
        if (ffmpeg.avcodec_send_packet(context, packet) < 0 || ffmpeg.avcodec_receive_frame(context, frame) < 0)
            return null;
        if ((AVSampleFormat)frame->format != AVSampleFormat.AV_SAMPLE_FMT_FLTP)
            throw new NotSupportedException("The AAC decoder returned an unsupported sample format.");
        int channels = frame->ch_layout.nb_channels;
        var pcm = new short[checked(frame->nb_samples * channels)];
        for (int channel = 0; channel < channels; channel++)
        {
            var plane = (float*)frame->extended_data[channel];
            for (int i = 0; i < frame->nb_samples; i++)
            {
                float value = MathF.Round(plane[i] * 32768);
                pcm[i * channels + channel] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            }
        }
        Channels = channels;
        SampleRate = frame->sample_rate;
        return pcm;
    }

    public void Dispose()
    {
        fixed (AVPacket** p = &packet) ffmpeg.av_packet_free(p);
        fixed (AVFrame** f = &frame) ffmpeg.av_frame_free(f);
        fixed (AVCodecContext** c = &context) ffmpeg.avcodec_free_context(c);
    }
}
