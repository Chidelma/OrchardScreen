using System.Buffers.Binary;
using System.Text;

namespace OrchardScreen.Client;

// All multi-byte wire values are big endian unless a field explicitly specifies otherwise.
internal static class Wire
{
    internal static ushort U16(ReadOnlySpan<byte> b, int offset = 0) => BinaryPrimitives.ReadUInt16BigEndian(b[offset..]);
    internal static uint U32(ReadOnlySpan<byte> b, int offset = 0) => BinaryPrimitives.ReadUInt32BigEndian(b[offset..]);
    internal static ulong U64(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt64BigEndian(b);
    internal static void Put16(Span<byte> b, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(b[offset..], checked((ushort)value));
    internal static void Put32(Span<byte> b, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(b[offset..], value);
    internal static int Size(uint value, int limit, string field) => value <= limit ? (int)value : throw new InvalidDataException($"{field} length {value} exceeds {limit}.");
}

internal ref struct Fields(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> remaining = data;
    internal ReadOnlySpan<byte> Take(int count)
    {
        if ((uint)count > remaining.Length) throw new InvalidDataException("Truncated protocol field.");
        var result = remaining[..count];
        remaining = remaining[count..];
        return result;
    }
    internal bool IsEmpty => remaining.IsEmpty;
    internal byte Byte() => Take(1)[0];
    internal ushort Word() => Wire.U16(Take(2));
    internal uint Dword() => Wire.U32(Take(4));
    internal ulong Qword() => Wire.U64(Take(8));
    internal byte[] Medium() => Take(Word()).ToArray();
    internal byte[] Opaque() => Take(Byte()).ToArray();
    internal string Text() => Encoding.UTF8.GetString(Medium());
    internal void End()
    {
        if (!remaining.IsEmpty) throw new InvalidDataException("Unexpected bytes after bounded protocol fields.");
    }
}
