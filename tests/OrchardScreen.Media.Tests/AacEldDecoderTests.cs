using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using OrchardScreen.Client;
using OrchardScreen.Client.Tests;
using OrchardScreen.Media.Audio;

namespace OrchardScreen.Media.Tests;

public class AacEldDecoderTests
{
    [Fact(Timeout = 5000)]
    public async Task SessionAudioWritesDecodedPcmFromTwoSuccessiveStreams()
    {
        CodecFixture.RequireFFmpeg();
        var ct = TestContext.Current.CancellationToken;
        await using var session = new RfbSession(new("fixture", "fixture"));
        var pcm = Channel.CreateUnbounded<(int Length, int Rate, int Channels)>();
        await using var audio = new SessionAudio(session, error => Assert.Fail(error.Message), null, (_, _, _) => throw new InvalidOperationException("Unused."), (samples, rate, channels) =>
        {
            pcm.Writer.TryWrite((samples.Length, rate, channels));
            return Stopwatch.GetTimestamp();
        });
        using var file = typeof(AacEldDecoderTests).Assembly.GetManifestResourceStream("OrchardScreen.Media.Tests.Data.eld-stereo.bin")!;
        using var input = new BinaryReader(file);
        byte[] packet = input.ReadBytes(input.ReadUInt16());
        using var peer = new UdpClient(AddressFamily.InterNetwork);
        for (int i = 0; i < 2; i++)
        {
            using var media = new MediaSession(IPAddress.Loopback, 0, 0);
            byte[] key = media.CreateOffer()[0x52..0x80];
            audio.OnMedia(media);
            audio.OnMedia(media);
            media.Answered(Stopwatch.GetTimestamp());
            await peer.SendAsync(SrtpSender.Protect(key, 1, 0, 42, packet, payloadType: 101), media.LocalAudioEndPoint, ct);
            Assert.Equal((960, 48000, 2), await pcm.Reader.ReadAsync(ct));
            media.Stop("fixture fallback", MediaEndReason.RecoveryTimeout);
        }
    }

    [Fact]
    public void DecodesRawStereoEldPacketsWithTheOriginalTonesOnTheirOwnChannels()
    {
        CodecFixture.RequireFFmpeg();
        using var file = typeof(AacEldDecoderTests).Assembly.GetManifestResourceStream("OrchardScreen.Media.Tests.Data.eld-stereo.bin")!;
        using var input = new BinaryReader(file);
        using var decoder = new AacEldDecoder();
        var pcm = new List<short>();
        Assert.Null(decoder.Decode([]));
        while (file.Position < file.Length)
        {
            var samples = decoder.Decode(input.ReadBytes(input.ReadUInt16()));
            Assert.NotNull(samples);
            Assert.Equal(480 * 2, samples.Length);
            pcm.AddRange(samples);
        }
        Assert.Equal(48000, decoder.SampleRate);
        Assert.Equal(2, decoder.Channels);
        Assert.Equal(20 * 480 * 2, pcm.Count);

        double Tone(int channel, int hz)
        {
            double real = 0, imaginary = 0;
            for (int i = 0; 2 * i < pcm.Count; i++)
            {
                double phase = 2 * Math.PI * hz * i / decoder.SampleRate;
                real += pcm[2 * i + channel] * Math.Cos(phase);
                imaginary += pcm[2 * i + channel] * Math.Sin(phase);
            }
            return Math.Sqrt(real * real + imaginary * imaginary) * 4 / pcm.Count;
        }
        Assert.True(Tone(0, 733) > 100 && Tone(0, 733) > 10 * Tone(0, 1151));
        Assert.True(Tone(1, 1151) > 100 && Tone(1, 1151) > 10 * Tone(1, 733));
    }
}
