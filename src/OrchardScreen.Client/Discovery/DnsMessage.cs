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
    private const int HeaderSize = 12, MaxLabel = 63, MaxName = 255, MaxPointerJumps = 64;

    internal readonly record struct Question(string[] Name, ushort Type);

    internal abstract record Answer(string[] Name, TimeSpan Ttl);
    internal sealed record PtrAnswer(string[] Name, TimeSpan Ttl, string[] Target) : Answer(Name, Ttl);
    internal sealed record SrvAnswer(string[] Name, TimeSpan Ttl, int Port, string[] Target) : Answer(Name, Ttl);
    internal sealed record TxtAnswer(string[] Name, TimeSpan Ttl, string[] Entries) : Answer(Name, Ttl);
    internal sealed record AddressAnswer(string[] Name, TimeSpan Ttl, IPAddress Address) : Answer(Name, Ttl);

    /// <summary>DNS compares names case-insensitively; this key does the same for dictionary lookups.</summary>
    internal static string Key(string[] name) => string.Join('\0', name).ToLowerInvariant();

    internal static string Display(string[] name) => string.Join('.', name);

    /// <summary>A standard query (QU bit clear), so responders multicast their answers.</summary>
    internal static byte[] Query(ushort id, IReadOnlyList<Question> questions)
    {
        var bytes = new List<byte>(HeaderSize + 32 * questions.Count);
        WriteUInt16(bytes, id);
        WriteUInt16(bytes, 0);
        WriteUInt16(bytes, (ushort)questions.Count);
        for (int i = 0; i < 3; i++) WriteUInt16(bytes, 0);
        foreach (var question in questions)
        {
            WriteName(bytes, question.Name);
            WriteUInt16(bytes, question.Type);
            WriteUInt16(bytes, ClassIn);
        }
        return [.. bytes];
    }

    /// <summary>Reads a query's questions; used by tests that stand in for a Mac.</summary>
    internal static IReadOnlyList<Question> ParseQuestions(ReadOnlySpan<byte> packet)
    {
        RequireLength(packet, HeaderSize);
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int offset = HeaderSize;
        var questions = new List<Question>(count);
        for (int i = 0; i < count; i++)
        {
            var name = ReadName(packet, ref offset);
            RequireLength(packet, offset + 4);
            questions.Add(new(name, BinaryPrimitives.ReadUInt16BigEndian(packet[offset..])));
            offset += 4;
        }
        return questions;
    }

    /// <summary>Returns every supported record of a response, or nothing for a query.
    /// Throws <see cref="FormatException"/> for a malformed packet.</summary>
    internal static IReadOnlyList<Answer> ParseResponse(ReadOnlySpan<byte> packet)
    {
        RequireLength(packet, HeaderSize);
        if ((BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) & ResponseFlag) == 0) return [];
        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int records = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) + BinaryPrimitives.ReadUInt16BigEndian(packet[8..]) +
            BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        int offset = HeaderSize;
        for (int i = 0; i < questions; i++)
        {
            ReadName(packet, ref offset);
            offset += 4;
        }
        var result = new List<Answer>();
        for (int i = 0; i < records; i++)
            if (ReadRecord(packet, ref offset) is { } record) result.Add(record);
        return result;
    }

    private static Answer? ReadRecord(ReadOnlySpan<byte> packet, ref int offset)
    {
        var name = ReadName(packet, ref offset);
        RequireLength(packet, offset + 10);
        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        ushort recordClass = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) & ClassMask);
        var ttl = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(packet[(offset + 4)..]) & int.MaxValue);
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
                return at <= end ? new PtrAnswer(name, ttl, target) : throw new FormatException("PTR name overruns its record.");
            }
            case Srv:
            {
                if (length < 7) throw new FormatException("SRV record is too short.");
                int at = start + 6;
                var target = ReadName(packet, ref at);
                return at <= end ? new SrvAnswer(name, ttl, BinaryPrimitives.ReadUInt16BigEndian(data[4..]), target)
                    : throw new FormatException("SRV target overruns its record.");
            }
            case Txt: return new TxtAnswer(name, ttl, ReadStrings(data));
            case A when length == 4: return new AddressAnswer(name, ttl, new IPAddress(data));
            case Aaaa when length == 16: return new AddressAnswer(name, ttl, new IPAddress(data));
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
        int at = offset, total = 0, jumps = 0;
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
            labels.Add(Encoding.UTF8.GetString(packet.Slice(at, length)));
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
