using System.IO.Compression;
using System.Text;

namespace OrchardScreen.Client.Tests;

public class MediaOfferTests
{
    private const uint AudioSsrc = 2954493325, VideoSsrc = 4006943019;
    private const ulong AudioNtp = 17200969747906508800, VideoNtp = 17200969747934756864;

    private const string AudioHex =
        "080110011a11088dfbe7800b1000180020ff3c28003000320d56696365726f7920312e372e304000" +
        "4a0a08001080b489131880604a0b08001080dac409188080064a0b080010809bee02188080084a0908ea1f100018808001" +
        "4a0b08001080c2d72f188080404a0b080010c0d1e123188080204a0508101084204a05080410e432" +
        "4a0b080010808ece1c188080104a05080110ab026880f0d4819edb87dbee017002800100900101";

    private const string VideoHex =
        "080110012aff0108abb2d4f60e10001a8401087b120a0801100118c387032000120a0801100218c387032000" +
        "120a0801100118c387032000120a0801100218c3870320001a4e464c533b4d533a2d313b4c463a2d313b4c54523b" +
        "43414241433b504f533a303b454f443a313b4854533a323b52523a333b53573a343b41523a31362f392c352f383b" +
        "58523a31362f392c352f383b20011a630864120a0801100118c387032000120a0801100218c3870320001a45" +
        "464c533b4c463a2d313b504f533a353b454f443a313b4854533a323b52523a333b504f53453a343b53573a303b" +
        "41523a31362f392c352f383b58523a31362f392c352f383b200e3004380140ff0148016001320d56696365726f7920312e372e304000" +
        "4a05080410e4324a0908ea1f1000188080014a0508101084204a0a08001080b489131880604a0b080010c0d1e12318808020" +
        "4a0b08001080dac409188080064a0b08001080c2d72f188080404a0b080010808ece1c188080104a05080110ab02" +
        "4a0b080010809bee0218808008688080918f9edb87dbee017002800100900101";

    private static readonly Guid Session = new("00112233-4455-6677-8899-aabbccddeeff");
    private const string AudioCall = "209F07BE-419C-425E-9A8F-A4456E0FED56";
    private const string VideoCall = "C1CC323F-2B46-4231-B5B8-E1191F3C8A7D";
    private static byte[] Key(int start) => Enumerable.Range(start, 46).Select(n => (byte)n).ToArray();
    private static readonly MediaOfferKeys Keys = new(Key(0), Key(46), Key(92), Key(138));

    private static byte[] Build(ulong ntp) =>
        MediaOffer.Build(Keys, Session, new(AudioCall), new(VideoCall), AudioSsrc, VideoSsrc, ntp);

    [Fact]
    public void AudioMediaBlobMatchesNativeProtobuf() =>
        Assert.Equal(Convert.FromHexString(AudioHex), MediaOffer.AudioMediaBlob(AudioSsrc, AudioNtp));

    [Fact]
    public void VideoMediaBlobMatchesNativeProtobuf() =>
        Assert.Equal(Convert.FromHexString(VideoHex), MediaOffer.VideoMediaBlob(VideoSsrc, VideoNtp));

    [Fact]
    public void OfferHeaderAndStreamKeysMatchWireLayout()
    {
        var offer = Build(AudioNtp);
        Assert.Equal(new byte[] { 0x1c, 0 }, offer[..2]);
        Assert.Equal(offer.Length - 4, Wire.U16(offer, 2));
        Assert.Equal(Convert.FromHexString("000300000005"), offer[4..10]);
        int audioLength = Wire.U16(offer, 10), videoLength = Wire.U16(offer, 12);
        Assert.Equal(new byte[6], offer[14..20]); // video2 length and reserved word
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), offer[20..36]);
        Assert.Equal(Keys.AudioToServer, offer[36..82]);
        Assert.Equal(Keys.AudioToViewer, offer[82..128]);
        Assert.Equal("bplist00"u8.ToArray(), offer[128..136]);
        int videoKeys = 128 + audioLength;
        Assert.Equal(Keys.VideoToServer, offer[videoKeys..(videoKeys + 46)]);
        Assert.Equal(Keys.VideoToViewer, offer[(videoKeys + 46)..(videoKeys + 92)]);
        Assert.Equal("bplist00"u8.ToArray(), offer[(videoKeys + 92)..(videoKeys + 100)]);
        Assert.Equal(videoKeys + 92 + videoLength, offer.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StreamPlistContainsNativeOfferFields(bool audio)
    {
        // The native stream fixtures carry different timestamps.
        var offer = Build(audio ? AudioNtp : VideoNtp);
        int start = audio ? 128 : 128 + Wire.U16(offer, 10) + 92;
        int length = Wire.U16(offer, audio ? 10 : 12);
        var plist = ReadDictionary(offer[start..(start + length)]);
        Assert.Equal(4, plist.Count);
        Assert.Equal(audio ? 8 : 7, Assert.IsType<int>(plist["avcMediaStreamNegotiatorMode"]));
        Assert.Equal(audio ? AudioCall : VideoCall, Assert.IsType<string>(plist["avcMediaStreamOptionCallID"]));
        Assert.Equal(Convert.FromHexString("080010011a074d616331382c352209323236302e31352e312a06323642313331"),
            Assert.IsType<byte[]>(plist["avcMediaStreamOptionRemoteEndpointInfo"]));

        var data = Assert.IsType<byte[]>(plist["avcMediaStreamNegotiatorMediaBlob"]);
        Assert.Equal(new byte[] { 0x78, 0xda }, data[..2]);
        using var compressed = new MemoryStream(data);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        zlib.CopyTo(plain);
        Assert.Equal(Convert.FromHexString(audio ? AudioHex : VideoHex), plain.ToArray());
    }

    private static Dictionary<string, object> ReadDictionary(byte[] plist)
    {
        Assert.Equal("bplist00"u8.ToArray(), plist[..8]);
        int trailer = plist.Length - 32;
        int offsetWidth = plist[trailer + 6], refWidth = plist[trailer + 7];
        int objects = Number(trailer + 8, 8), root = Number(trailer + 16, 8), table = Number(trailer + 24, 8);
        Assert.Equal(trailer, table + offsetWidth * objects);
        return Assert.IsType<Dictionary<string, object>>(Read(root));

        int Number(int pos, int width)
        {
            int value = 0;
            foreach (byte b in plist.AsSpan(pos, width)) value = checked(value * 256 + b);
            return value;
        }

        object Read(int index)
        {
            Assert.InRange(index, 0, objects - 1);
            int pos = Number(table + index * offsetWidth, offsetWidth);
            int marker = plist[pos++], kind = marker >> 4, count = marker & 15;
            if (kind == 1) return Number(pos, 1 << count);
            if (count == 15)
            {
                int integer = plist[pos++];
                Assert.Equal(1, integer >> 4);
                int width = 1 << (integer & 15);
                count = Number(pos, width);
                pos += width;
            }
            switch (kind)
            {
                case 4: return plist[pos..(pos + count)];
                case 5: return Encoding.ASCII.GetString(plist, pos, count);
                case 13:
                    var dict = new Dictionary<string, object>();
                    for (int i = 0; i < count; i++)
                    {
                        int key = Number(pos + i * refWidth, refWidth);
                        int value = Number(pos + (count + i) * refWidth, refWidth);
                        dict.Add(Assert.IsType<string>(Read(key)), Read(value));
                    }
                    return dict;
                default: throw new InvalidDataException($"Unexpected binary plist marker 0x{marker:x2}.");
            }
        }
    }
}
