using System.Buffers.Binary;
using System.Text;

namespace OrchardScreen.Client;

// Offsets include the RFB opcode; lengths in the FileCopy envelope exclude its six-byte prefix.
internal static class FileCopy
{
    internal const int ChunkSize = 32 * 1024;

    private static byte[] Message(uint id, ushort command, int bodyLength)
    {
        byte[] bytes = new byte[6 + bodyLength];
        bytes[0] = 0x22;
        Wire.Put32(bytes, 2, (uint)bodyLength);
        Wire.Put16(bytes, 6, 1);
        Wire.Put16(bytes, 8, command);
        Wire.Put32(bytes, 10, id);
        return bytes;
    }

    internal static byte[] StartReceive(uint id, string directory)
    {
        int length = Encoding.UTF8.GetByteCount(directory);
        byte[] bytes = Message(id, 2, 19 + length);
        Wire.Put16(bytes, 0x16, length);
        Encoding.UTF8.GetBytes(directory, bytes.AsSpan(0x18));
        return bytes; // flags, reserved field and trailing NUL are zero
    }

    internal static byte[] Stop(uint id) => Message(id, 5, 8);

    internal static byte[] ItemInfo(uint id, bool directory, long size, int files, int folders)
    {
        byte[] bytes = Message(id, 100, 60);
        Wire.Put32(bytes, 0x0e, directory ? 0u : 1u);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x16), checked((ulong)size));
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x26), checked((ulong)files));
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x36), checked((ulong)folders));
        return bytes;
    }

    internal static byte[] NewItem(uint id, UploadEntry entry, long size)
    {
        int length = Encoding.UTF8.GetByteCount(entry.Name);
        byte[] bytes = Message(id, 101, 112 + length + 1);
        bytes[0x0e] = entry.IsDirectory ? (byte)2 : (byte)1;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x38), checked((ulong)size));
        PutCatalogTime(bytes.AsSpan(0x40), entry.Created);
        PutCatalogTime(bytes.AsSpan(0x48), entry.Modified);
        PutCatalogTime(bytes.AsSpan(0x50), entry.AttributesModified);
        PutCatalogTime(bytes.AsSpan(0x58), entry.Accessed);
        PutCatalogTime(bytes.AsSpan(0x60), entry.Backup);
        Wire.Put16(bytes, 0x6a, entry.Depth);
        Wire.Put16(bytes, 0x6c, entry.IsDirectory ? 0x1ed : 0x1a4); // 0755 / 0644
        Wire.Put16(bytes, 0x72, length);
        Encoding.UTF8.GetBytes(entry.Name, bytes.AsSpan(0x76));
        return bytes;
    }

    private static readonly long CatalogEpoch = new DateTime(1904, 1, 1).Ticks;
    internal static void PutCatalogTime(Span<byte> field, DateTimeOffset? time)
    {
        // §8.3: pre-epoch and missing times cannot be represented. Match the file
        // system's UNIXToUTC conversion for the fraction. An all-zero field becomes Unix time zero.
        long ticks = Math.Max(0, time.GetValueOrDefault().UtcTicks - CatalogEpoch);
        long seconds = ticks / TimeSpan.TicksPerSecond;
        Wire.Put16(field, 0, (int)(seconds >> 32));
        Wire.Put32(field, 2, unchecked((uint)seconds));
        Wire.Put16(field, 6, (int)(ticks % TimeSpan.TicksPerSecond * ushort.MaxValue / TimeSpan.TicksPerSecond));
    }

    internal static byte[] Data(uint id, ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length > ChunkSize) throw new ArgumentOutOfRangeException(nameof(chunk));
        byte[] bytes = Message(id, 102, 12 + chunk.Length);
        Wire.Put32(bytes, 0x0e, (uint)chunk.Length);
        chunk.CopyTo(bytes.AsSpan(0x12));
        return bytes;
    }

    internal static byte[] End(uint id) => Message(id, 104, 12); // sender status = success
}

// Bytes contains the entire RFB message, including its opcode, for probe diagnostics.
internal sealed record DropReply(byte[] Bytes, uint SessionId)
{
    internal string? Directory { get; private init; }
    internal ushort? Command { get; private init; }
    internal short? Error { get; private init; }
    internal string? FinalName { get; private init; }
    internal double? Progress { get; private init; }

    internal static int HeaderSize(byte type) => type switch
    {
        0x1e => 12,
        0x20 => 16,
        0x22 => 6,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    internal static bool Fits(ReadOnlySpan<byte> header, uint length) => header[0] switch
    {
        0x1e => length <= 1023,
        0x20 => length < (100u << 20) && Wire.U32(header, 8) < (100u << 20),
        0x22 => length is >= 8 and <= 0x400000,
        _ => false
    };

    // The reader has already bounded the envelope and consumed the advertised body.
    internal static DropReply Parse(byte[] bytes)
    {
        if (bytes[0] == 0x1e)
        {
            var path = bytes.AsSpan(12);
            if (path.IsEmpty || path[0] != '/' || path.Contains((byte)0))
                throw new InvalidDataException("Invalid Mac drop directory.");
            return new(bytes, Wire.U32(bytes, 4)) { Directory = Encoding.UTF8.GetString(path) };
        }
        if (bytes[0] == 0x20) return new(bytes, Wire.U32(bytes, 4));
        ushort command = Wire.U16(bytes, 8);
        var reply = new DropReply(bytes, Wire.U32(bytes, 10)) { Command = command };
        if (Wire.U16(bytes, 6) != 1) return reply;
        if (command == 300 && bytes.Length == 22)
            return reply with { Progress = BinaryPrimitives.ReadDoubleBigEndian(bytes.AsSpan(14)) };
        if (command == 200 && bytes.Length >= 19 && Wire.U16(bytes, 16) == bytes.Length - 19 && bytes[^1] == 0)
            return reply with { Error = BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(14)),
                FinalName = Encoding.UTF8.GetString(bytes, 18, bytes.Length - 19) };
        if (command is 200 or 300) throw new InvalidDataException($"Invalid FileCopy command {command} payload.");
        return reply;
    }
}
