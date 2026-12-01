using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Client;

internal sealed record MediaOfferKeys(byte[] AudioToServer, byte[] AudioToViewer, byte[] VideoToServer, byte[] VideoToViewer);

internal static class MediaOffer
{
    private const int KeyLength = SrtpReceiver.BlobLength;
    private static readonly DateTime NtpEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // RemoteEndpointInfo strings from the native Screen Sharing.app offer (docs/media-negotiation.md).
    private const string Model = "Mac18,5";
    private const string Version = "2260.15.1";
    private const string OsBuild = "26B131";

    /// <summary>VideoSsrc is this viewer's own video SSRC: the Mac takes RTCP from it.</summary>
    internal static byte[] Create(MediaOfferKeys keys, out uint videoSsrc)
    {
        ulong ticks = (ulong)(DateTime.UtcNow - NtpEpoch).Ticks;
        ulong seconds = ticks / TimeSpan.TicksPerSecond;
        ulong fraction = ((ticks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond;
        byte[] ssrcs = RandomNumberGenerator.GetBytes(8);
        videoSsrc = Wire.U32(ssrcs, 4);
        return Build(keys, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Wire.U32(ssrcs), videoSsrc, (seconds << 32) | fraction);
    }

    internal static byte[] Build(MediaOfferKeys keys, Guid session, Guid audioCallId, Guid videoCallId,
        uint audioSsrc, uint videoSsrc, ulong ntpTime)
    {
        if (keys.AudioToServer.Length != KeyLength || keys.AudioToViewer.Length != KeyLength ||
            keys.VideoToServer.Length != KeyLength || keys.VideoToViewer.Length != KeyLength)
            throw new ArgumentException($"Each SRTP key blob must be {KeyLength} bytes.", nameof(keys));

        var endpoint = new Protobuf();
        endpoint.Integer(1, 0);
        endpoint.Integer(2, 1);
        endpoint.String(3, Model);
        endpoint.String(4, Version);
        endpoint.String(5, OsBuild);
        byte[] info = endpoint.ToArray();
        byte[] audio = StreamOptions(8, audioCallId, AudioMediaBlob(audioSsrc, ntpTime), info);
        byte[] video = StreamOptions(7, videoCallId, VideoMediaBlob(videoSsrc, ntpTime), info);

        // Native 0x1c layout: type and padding, big-endian flags, no video2 block.
        var b = new byte[0x80 + audio.Length + 2 * KeyLength + video.Length];
        b[0] = 0x1c;
        Wire.Put16(b, 2, b.Length - 4);
        Wire.Put16(b, 4, 3);
        Wire.Put32(b, 6, 5);
        Wire.Put16(b, 0x0a, audio.Length);
        Wire.Put16(b, 0x0c, video.Length);
        session.ToByteArray(bigEndian: true).CopyTo(b, 0x14);
        keys.AudioToServer.CopyTo(b, 0x24);
        keys.AudioToViewer.CopyTo(b, 0x52);
        audio.CopyTo(b, 0x80);
        int p = 0x80 + audio.Length;
        keys.VideoToServer.CopyTo(b, p);
        keys.VideoToViewer.CopyTo(b, p + KeyLength);
        video.CopyTo(b, p + 2 * KeyLength);
        return b;
    }

    private static byte[] StreamOptions(int mode, Guid callId, byte[] media, byte[] endpoint)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(media);
        return BinaryPlist.Dictionary(
            ("avcMediaStreamNegotiatorMode", mode),
            ("avcMediaStreamNegotiatorMediaBlob", compressed.ToArray()),
            ("avcMediaStreamOptionCallID", callId.ToString("D").ToUpperInvariant()),
            ("avcMediaStreamOptionRemoteEndpointInfo", endpoint));
    }

    internal static byte[] AudioMediaBlob(uint ssrc, ulong ntpTime)
    {
        var media = MediaHeader();
        media.Message(3, audio =>
        {
            audio.Integer(1, ssrc);
            audio.Integer(2, 0);
            audio.Integer(3, 0);
            audio.Integer(4, 7807);
            audio.Integer(5, 0);
            audio.Integer(6, 0);
        });
        return FinishMedia(media, ntpTime, [
            (0, 40000000, 12288), (0, 20000000, 98304), (0, 6000000, 131072), (4074, 0, 16384),
            (0, 100000000, 1048576), (0, 75000000, 524288), (16, 4100, null), (4, 6500, null),
            (0, 60000000, 262144), (1, 299, null)]);
    }

    internal static byte[] VideoMediaBlob(uint ssrc, ulong ntpTime)
    {
        var media = MediaHeader();
        media.Message(5, video =>
        {
            video.Integer(1, ssrc);
            video.Integer(2, 0);
            Payload(video, 123, 2, "FLS;MS:-1;LF:-1;LTR;CABAC;POS:0;EOD:1;HTS:2;RR:3;SW:4;AR:16/9,5/8;XR:16/9,5/8;", 1);
            Payload(video, 100, 1, "FLS;LF:-1;POS:5;EOD:1;HTS:2;RR:3;POSE:4;SW:0;AR:16/9,5/8;XR:16/9,5/8;", 14);
            video.Integer(6, 4);
            video.Integer(7, 1);
            video.Integer(8, 255);
            video.Integer(9, 1);
            video.Integer(12, 1);
        });
        return FinishMedia(media, ntpTime, [
            (4, 6500, null), (4074, 0, 16384), (16, 4100, null), (0, 40000000, 12288),
            (0, 75000000, 524288), (0, 20000000, 98304), (0, 100000000, 1048576),
            (0, 60000000, 262144), (1, 299, null), (0, 6000000, 131072)]);
    }

    private static void Payload(Protobuf video, uint type, int pairs, string features, uint field4)
    {
        video.Message(3, payload =>
        {
            payload.Integer(1, type);
            for (int i = 0; i < pairs; i++)
                for (uint variant = 1; variant <= 2; variant++)
                    payload.Message(2, entry =>
                    {
                        entry.Integer(1, 1);
                        entry.Integer(2, variant);
                        entry.Integer(3, 50115);
                        entry.Integer(4, 0);
                    });
            payload.String(3, features);
            payload.Integer(4, field4);
        });
    }

    private static Protobuf MediaHeader()
    {
        var media = new Protobuf();
        media.Integer(1, 1);
        media.Integer(2, 1);
        return media;
    }

    private static byte[] FinishMedia(Protobuf media, ulong ntpTime, (uint First, uint Second, uint? Third)[] entries)
    {
        media.String(6, "Viceroy 1.7.0");
        media.Integer(8, 0);
        foreach (var (first, second, third) in entries)
            media.Message(9, entry =>
            {
                entry.Integer(1, first);
                entry.Integer(2, second);
                if (third.HasValue) entry.Integer(3, third.Value);
            });
        media.Integer(13, ntpTime);
        media.Integer(14, 2);
        media.Integer(16, 0);
        media.Integer(18, 1);
        return media.ToArray();
    }

    private sealed class Protobuf
    {
        private readonly MemoryStream bytes = new();

        internal byte[] ToArray() => bytes.ToArray();

        internal void Integer(uint field, ulong value)
        {
            Varint(field << 3);
            Varint(value);
        }

        internal void String(uint field, string value) => Data(field, Encoding.UTF8.GetBytes(value));

        internal void Message(uint field, Action<Protobuf> write)
        {
            var nested = new Protobuf();
            write(nested);
            Data(field, nested.ToArray());
        }

        private void Data(uint field, byte[] value)
        {
            Varint((field << 3) | 2);
            Varint((ulong)value.Length);
            bytes.Write(value);
        }

        private void Varint(ulong value)
        {
            while (value >= 128)
            {
                bytes.WriteByte((byte)((value & 127) | 128));
                value >>= 7;
            }
            bytes.WriteByte((byte)value);
        }
    }
}
