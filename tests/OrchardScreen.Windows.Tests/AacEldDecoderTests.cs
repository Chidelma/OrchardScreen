using OrchardScreen.Windows.Audio;

namespace OrchardScreen.Windows.Tests;

public class AacEldDecoderTests
{
    [Fact]
    public void DecodesRawStereoEldPacketsWithTheOriginalTonesOnTheirOwnChannels()
    {
        using var file = typeof(AacEldDecoderTests).Assembly.GetManifestResourceStream("OrchardScreen.Windows.Tests.Data.eld-stereo.bin")!;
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
