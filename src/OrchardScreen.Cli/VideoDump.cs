using System.Diagnostics;
using System.Security.Cryptography;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class VideoDump
{
    internal const string Usage = "orchardscreen-cli depacketize <in.rtp> <out.h265>\norchardscreen-cli depacketize --measure <in.rtp>";

    private readonly record struct ReplayStats(long Pictures, long Bytes, long Incomplete, long Abandoned,
        long Orphans, long Malformed, long Skipped, long Late)
    {
        public string Losses => $"incomplete {Incomplete}, abandoned {Abandoned}, orphan fragments {Orphans}, " +
            $"malformed {Malformed}, skipped pictures {Skipped}, late {Late}";
    }

    internal static void WritePacket(Stream packets, ReadOnlySpan<byte> packet)
    {
        packets.Write([(byte)(packet.Length >> 8), (byte)packet.Length]);
        packets.Write(packet);
    }

    internal static int Replay(string[] args)
    {
        if (args is ["--measure", var path])
        {
            Measure(path);
            return 0;
        }
        if (args.Length != 2) throw new ArgumentException(Usage);
        if (Path.GetFullPath(args[0]) == Path.GetFullPath(args[1])) throw new ArgumentException("Input and output must differ.");
        using var input = File.OpenRead(args[0]);
        using var output = File.Create(args[1]);
        var counts = new SortedDictionary<(uint Ssrc, int Type), (int Count, long Bytes)>();
        var stats = Depacketize(input, picture => output.Write(picture.Data), unit =>
        {
            var key = (unit.Ssrc, unit.Type);
            var c = counts.GetValueOrDefault(key);
            counts[key] = (c.Count + 1, c.Bytes + unit.AnnexB.Length - NalUnit.StartCode.Length);
        });
        Console.WriteLine($"Access units: {stats.Pictures} written to {output.Name}; {stats.Losses}");
        foreach (var ((ssrc, type), c) in counts) Console.WriteLine($"  ssrc={ssrc:x8} type={type}: {c.Count} units, {c.Bytes} B");
        return 0;
    }

    // Replay the same packet order on one thread. Hashing the emitted bytes also checks that
    // two builds did equivalent work. File I/O and per-NAL diagnostic counts are outside the timing.
    private static void Measure(string path)
    {
        using var input = new MemoryStream(File.ReadAllBytes(path), writable: false);
        const int runs = 7;
        var elapsed = new double[runs];
        var allocations = new long[runs];
        ReplayStats stats = default;
        string digest = "";
        for (int pass = -1; pass < runs; pass++)
        {
            input.Position = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            stats = Depacketize(input, picture => hash.AppendData(picture.Data));
            double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (pass < 0) continue;
            elapsed[pass] = milliseconds;
            allocations[pass] = allocated;
        }
        Array.Sort(elapsed);
        Array.Sort(allocations);
        Console.WriteLine($"{stats.Pictures} access units, {stats.Bytes} bytes; {stats.Losses}\nSHA-256 {digest}");
        Console.WriteLine(FormattableString.Invariant(
            $"Median of {runs} in-memory replays: {elapsed[runs / 2]:F3} ms, {allocations[runs / 2]} managed bytes"));
    }

    private static ReplayStats Depacketize(Stream input, Action<VideoAccessUnit> pictureReady, Action<NalUnit>? countUnit = null)
    {
        var depacketizer = new HevcDepacketizer();
        var order = new DonOrder();
        var assembler = new AccessUnitAssembler();
        List<NalUnit> reassembled = [], ordered = [];
        long pictures = 0, bytes = 0;

        void WritePictures()
        {
            foreach (var unit in ordered)
            {
                if (assembler.Add(unit) is not { } picture) continue;
                pictureReady(picture);
                pictures++;
                bytes += picture.Data.Length;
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
                countUnit?.Invoke(unit);
                order.Add(unit, ordered);
            }
            reassembled.Clear();
            WritePictures();
        }
        // The capture records packet order without arrival times. Release remaining DON gaps at EOF.
        order.Flush(ordered);
        WritePictures();
        return new(pictures, bytes, assembler.Incomplete, depacketizer.Abandoned, depacketizer.Orphans,
            depacketizer.Malformed, order.Skipped, order.Late);
    }
}
