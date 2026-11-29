using RfbDesk.Protocol;

internal static class VideoDump
{
    internal const string Usage = "rfbdesk-cli depacketize <in.rtp> <out.h265>";

    internal static void WritePacket(Stream packets, ReadOnlySpan<byte> packet)
    {
        packets.Write([(byte)(packet.Length >> 8), (byte)packet.Length]);
        packets.Write(packet);
    }

    internal static int Replay(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException(Usage);
        if (Path.GetFullPath(args[0]) == Path.GetFullPath(args[1])) throw new ArgumentException("Input and output must differ.");
        using var input = File.OpenRead(args[0]);
        using var output = File.Create(args[1]);
        var depacketizer = new HevcDepacketizer();
        var order = new DonOrder();
        var assembler = new AccessUnitAssembler();
        var counts = new SortedDictionary<(uint Ssrc, int Type), (int Count, long Bytes)>();
        List<NalUnit> reassembled = [], ordered = [];
        long written = 0;

        void WritePictures()
        {
            foreach (var unit in ordered)
            {
                if (assembler.Add(unit) is not { } picture) continue;
                output.Write(picture.Data);
                written++;
            }
            ordered.Clear();
        }

        var length = new byte[2];
        var packet = new byte[65535];
        while (true)
        {
            int read = input.ReadAtLeast(length, 2, throwOnEndOfStream: false);
            if (read == 0) break;
            int size = Wire.U16(length);
            if (read < 2 || input.ReadAtLeast(packet.AsSpan(0, size), size, throwOnEndOfStream: false) < size)
                throw new InvalidDataException("Truncated .rtp file.");
            depacketizer.Push(packet.AsSpan(0, size), reassembled);
            foreach (var unit in reassembled)
            {
                var c = counts.GetValueOrDefault((unit.Ssrc, unit.Type));
                counts[(unit.Ssrc, unit.Type)] = (c.Count + 1, c.Bytes + unit.Data.Length);
                order.Add(unit, ordered);
            }
            reassembled.Clear();
            WritePictures();
        }
        // The capture records packet order without arrival times. Release remaining DON gaps at EOF.
        order.Flush(ordered);
        WritePictures();
        Console.WriteLine($"Access units: {written} written to {output.Name}; incomplete {assembler.Incomplete}, " +
            $"abandoned {depacketizer.Abandoned}, orphan fragments {depacketizer.Orphans}, malformed {depacketizer.Malformed}, " +
            $"skipped pictures {order.Skipped}, late {order.Late}");
        foreach (var ((ssrc, type), c) in counts) Console.WriteLine($"  ssrc={ssrc:x8} type={type}: {c.Count} units, {c.Bytes} B");
        return 0;
    }
}
