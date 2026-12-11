using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace OrchardScreen.Client.Discovery;

/// <summary>The part of the DNS message format (RFC 1035, 2782, 3596) that multicast DNS service browsing
/// (RFC 6762, 6763) needs. Names are kept as label arrays: a service instance label may contain dots.</summary>
internal static class DnsMessage
{
    internal const ushort A = 1, Ptr = 12, Txt = 16, Aaaa = 28, Srv = 33;
    private const ushort ClassIn = 1, ClassMask = 0x7FFF, ResponseFlag = 0x8000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int HeaderSize = 12, MaxLabel = 63, MaxName = 255, MaxPointerJumps = 64;

    internal readonly record struct Question(string[] Name, ushort Type);

    internal abstract record Answer(string[] Name, ushort Type);
    internal sealed record PtrAnswer(string[] Name, string[] Target) : Answer(Name, Ptr);
    internal sealed record SrvAnswer(string[] Name, int Port, string[] Target) : Answer(Name, Srv);
    internal sealed record TxtAnswer(string[] Name, string[] Entries) : Answer(Name, Txt);
    internal sealed record AddressAnswer(string[] Name, ushort Type, IPAddress Address) : Answer(Name, Type);

    internal static string Display(string[] name) => string.Join('.', name);
    internal static bool SameName(string[] a, string[] b) => a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase);

    internal static byte[] Query(ushort id, Question question)
    {
        var bytes = new List<byte>(HeaderSize + 32);
        WriteUInt16(bytes, id);
        WriteUInt16(bytes, 0);
        WriteUInt16(bytes, 1);
        for (int i = 0; i < 3; i++) WriteUInt16(bytes, 0);
        WriteName(bytes, question.Name);
        WriteUInt16(bytes, question.Type);
        WriteUInt16(bytes, ClassIn);
        return [.. bytes];
    }

    /// <summary>A legacy unicast reply echoes the question (RFC 6762 §6.7). Only use additional
    /// records when the answer section actually answers that question.</summary>
    internal static IReadOnlyList<Answer> ParseResponse(ReadOnlySpan<byte> packet, Question question)
    {
        RequireLength(packet, HeaderSize);
        if ((BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) & 0xF80F) != ResponseFlag ||
            BinaryPrimitives.ReadUInt16BigEndian(packet[4..]) != 1) return [];
        int offset = HeaderSize;
        var name = ReadName(packet, ref offset);
        RequireLength(packet, offset + 4);
        if (!SameName(name, question.Name) || BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]) != question.Type ||
            BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) != ClassIn) return [];
        offset += 4;

        var result = new List<Answer>();
        int answers = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]);
        for (int i = 0; i < answers; i++)
            if (ReadRecord(packet, ref offset) is { } record && record.Type == question.Type && SameName(record.Name, name))
                result.Add(record);
        if (result.Count == 0) return result;
        int authority = BinaryPrimitives.ReadUInt16BigEndian(packet[8..]);
        for (int i = 0; i < authority; i++) ReadRecord(packet, ref offset);
        int additional = BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        for (int i = 0; i < additional; i++)
            if (ReadRecord(packet, ref offset) is { } record && record.Type != Ptr) result.Add(record);
        return result;
    }

    private static Answer? ReadRecord(ReadOnlySpan<byte> packet, ref int offset)
    {
        var name = ReadName(packet, ref offset);
        RequireLength(packet, offset + 10);
        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        ushort recordClass = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) & ClassMask);
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 8)..]);
        int start = offset + 10, end = start + length;
        RequireLength(packet, end);
        offset = end;
        if (recordClass != ClassIn) return null;
        var data = packet[start..end];
        switch (type)
        {
            case Ptr:
            {
                int at = start;
                var target = ReadName(packet, ref at);
                return at <= end ? new PtrAnswer(name, target) : throw new FormatException("PTR name overruns its record.");
            }
            case Srv:
            {
                if (length < 7) throw new FormatException("SRV record is too short.");
                int at = start + 6;
                var target = ReadName(packet, ref at);
                return at <= end ? new SrvAnswer(name, BinaryPrimitives.ReadUInt16BigEndian(data[4..]), target)
                    : throw new FormatException("SRV target overruns its record.");
            }
            case Txt: return new TxtAnswer(name, ReadStrings(data));
            case A when length == 4: return new AddressAnswer(name, type, new IPAddress(data));
            case Aaaa when length == 16: return new AddressAnswer(name, type, new IPAddress(data));
            default: return null;
        }
    }

    private static string[] ReadStrings(ReadOnlySpan<byte> data)
    {
        var entries = new List<string>();
        for (int at = 0; at < data.Length;)
        {
            int length = data[at++];
            if (at + length > data.Length) throw new FormatException("TXT string overruns its record.");
            if (length > 0) entries.Add(Encoding.UTF8.GetString(data.Slice(at, length)));
            at += length;
        }
        return [.. entries];
    }

    /// <summary>Follows compression pointers, which must point backwards, so a loop can't occur.</summary>
    private static string[] ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var labels = new List<string>();
        int at = offset, total = 1, jumps = 0;
        bool jumped = false;
        while (true)
        {
            RequireLength(packet, at + 1);
            int length = packet[at];
            if ((length & 0xC0) == 0xC0)
            {
                RequireLength(packet, at + 2);
                int pointer = (length & 0x3F) << 8 | packet[at + 1];
                if (pointer >= at || ++jumps > MaxPointerJumps) throw new FormatException("Invalid name compression pointer.");
                if (!jumped) offset = at + 2;
                jumped = true;
                at = pointer;
                continue;
            }
            if ((length & 0xC0) != 0) throw new FormatException("Unsupported label type.");
            at++;
            if (length == 0) break;
            RequireLength(packet, at + length);
            total += length + 1;
            if (total > MaxName) throw new FormatException("Name is longer than 255 bytes.");
            var label = packet.Slice(at, length);
            if (label.Contains((byte)0)) throw new FormatException("Invalid DNS-SD name.");
            try { labels.Add(Utf8.GetString(label)); }
            catch (DecoderFallbackException e) { throw new FormatException("Invalid UTF-8 in DNS-SD name.", e); }
            at += length;
        }
        if (!jumped) offset = at;
        return [.. labels];
    }

    private static void WriteName(List<byte> bytes, string[] name)
    {
        int total = 1;
        foreach (var label in name)
        {
            byte[] encoded = Encoding.UTF8.GetBytes(label);
            if (encoded.Length is 0 or > MaxLabel) throw new ArgumentException($"DNS label must be 1..{MaxLabel} bytes: {label}");
            total += encoded.Length + 1;
            if (total > MaxName) throw new ArgumentException("DNS name is longer than 255 bytes.");
            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }
        bytes.Add(0);
    }

    private static void WriteUInt16(List<byte> bytes, ushort value)
    {
        bytes.Add((byte)(value >> 8));
        bytes.Add((byte)value);
    }

    private static void RequireLength(ReadOnlySpan<byte> packet, int length)
    {
        if (packet.Length < length) throw new FormatException("DNS message is truncated.");
    }
}
