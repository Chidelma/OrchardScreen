using System.Buffers;
using System.Diagnostics;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private long requested;
    private int resync; // Set off the reader when media stops; the reader then starts a fresh framebuffer.
    private bool initialLayoutPending, pixelsBeforeMedia;
    private readonly byte[] headerScratch = new byte[16];
    private readonly byte[] pixelScratch = new byte[65536];
    private readonly byte[] compressedScratch = new byte[65536];

    private async Task RequestUpdate(bool incremental, CancellationToken ct)
    {
        await io.Send("FramebufferUpdateRequest", Messages.FrameRequest(Framebuffer.Width, Framebuffer.Height, incremental), ct);
        Volatile.Write(ref requested, Stopwatch.GetTimestamp());
    }

    private ValueTask AutoUpdate(CancellationToken ct) =>
        io.Send("AutoFrameBufferUpdate", Messages.AutoUpdate(Framebuffer.Width, Framebuffer.Height), ct);

    private async ValueTask RearmFramebuffer(CancellationToken ct)
    {
        var frame = Framebuffer;
        await io.Send("AutoFrameBufferUpdate", Messages.AutoUpdate(frame.Width, frame.Height), ct,
            ("FramebufferUpdateRequest", Messages.FrameRequest(frame.Width, frame.Height)));
        Volatile.Write(ref requested, Stopwatch.GetTimestamp());
    }

    private async Task ReadServerMessage(CancellationToken ct)
    {
        long start = io.Received;
        bool fresh = !io.HasPending;
        await io.ReadAsync(headerScratch.AsMemory(0, 1), ct).ConfigureAwait(false);
        byte type = headerScratch[0];
        long arrived = fresh ? io.RecordArrived : Stopwatch.GetTimestamp();
        string label = $"message 0x{type:x2}";
        Count(label);
        switch (type)
        {
            case 0: await Update(arrived, ct).ConfigureAwait(false); break;
            case 2: break; // Bell
            case 0x14:
                var prefix = new byte[4];
                prefix[0] = type;
                await io.ReadAsync(prefix.AsMemory(1), ct).ConfigureAwait(false);
                await ReadMiscStatus(prefix, ct).ConfigureAwait(false);
                break;
            case 0x1e:
            case 0x20:
            case 0x22:
                await ReadDropReply(type, ct).ConfigureAwait(false);
                break;
            case 0x1f:
                var header = await io.Bytes(15, ct).ConfigureAwait(false);
                ClipboardHeader?.Invoke(false, new byte[] { type }.Concat(header).ToArray());
                uint compressed = Wire.U32(header, 11);
                if (Pasteboard.Fits(header)) DeliverClipboard(Pasteboard.Decode(header, await io.Bytes((int)compressed, ct).ConfigureAwait(false)));
                else
                {
                    Report($"Skipped a {compressed}-byte clipboard reply over the size limit");
                    await io.Skip(compressed, ct).ConfigureAwait(false);
                    DeliverClipboard(new(header[1], Wire.U32(header, 3), []));
                }
                break;
            case 3: // standard ServerCutText
                await io.ReadAsync(headerScratch.AsMemory(0, 7), ct).ConfigureAwait(false);
                await io.Skip(Wire.U32(headerScratch, 3), ct).ConfigureAwait(false);
                break;
            default: throw new InvalidDataException($"Cannot determine length of server {label}.");
        }
        io.TraceRead(label, start);
    }

    private async ValueTask ReadMiscStatus(byte[] prefix, CancellationToken ct)
    {
        var body = await io.Bytes(Wire.U16(prefix, 2), ct).ConfigureAwait(false);
        ClipboardHeader?.Invoke(false, prefix.Concat(body).ToArray());
        if (body.Length < 4) return;
        ushort command = Wire.U16(body, 2);
        MiscStatusReceived?.Invoke(command);
        if (command == 2) ClipboardChanged?.Invoke();
        if (command == 11) UserSessionChanged?.Invoke();
    }

    private async Task Update(long arrived, CancellationToken ct)
    {
        long start = io.Received - 1, decode = 0, painted = 0, copied = 0;
        await io.ReadAsync(headerScratch.AsMemory(0, 3), ct);
        int count = Wire.U16(headerScratch, 1);
        var regions = new List<Rectangle>(Math.Min(count, 64));
        long answered = Volatile.Read(ref requested);
        if (Interlocked.Exchange(ref resync, 0) != 0) framebuffer = new(Framebuffer.Width, Framebuffer.Height);
        // The live Mac answers each request with one update and doesn't stream after 0x09, so
        // every update asks for the next. Asking before reading the rectangles lets the Mac
        // encode the next update while this one is received and decoded; the rectangles are read
        // while the request waits for the writer. Until the first full frame has arrived, ask
        // afterwards, once it is known whether a full frame is still needed.
        // While video arrives over media, the Mac still pushes cursor and layout rectangles unasked,
        // as it does for the native client, so framebuffer requests stop.
        bool pollAfter = media is not { State: MediaState.Active or MediaState.Negotiating };
        bool early = Framebuffer.IsComplete && Probe.Poll && pollAfter;
        Task? next = early ? RequestUpdate(incremental: !Probe.Full, ct) : null;
        for (int i = 0; i < count; i++)
        {
            long rectangle = io.Received;
            await io.ReadAsync(headerScratch.AsMemory(0, 12), ct);
            var area = new Rectangle(Wire.U16(headerScratch), Wire.U16(headerScratch, 2), Wire.U16(headerScratch, 4), Wire.U16(headerScratch, 6));
            uint encoding = Wire.U32(headerScratch, 8);
            string name = $"encoding 0x{encoding:x}";
            Count(name);
            if (encoding == 0xffffff20) // LastRect (-224)
            {
                io.TraceRead(name, rectangle);
                break;
            }
            switch (encoding)
            {
                case 0:
                case 6:
                    Framebuffer.Validate(area);
                    decode += encoding == 0 ? await PaintRaw(area, ct) : await PaintZlib(area, ct);
                    painted += (long)area.Width * area.Height;
                    regions.Add(area);
                    break;
                case 0x44f:
                    await InstallRekey(await io.Bytes(36, ct), ct);
                    break;
                case 0x450: await Cursor(area, ct); break;
                case 0x451:
                    if (await ReadLayout(area, ct)) regions.Clear();
                    pollAfter = false;
                    break;
                case 0x455: KeyboardInputSource = Metadata.InputSource(await Blob16(ct)); break;
                case 0x453: // VendorKeysyms
                case 0x456: // DeviceInfo
                    await io.Skip(await ReadU16(ct), ct);
                    break;
                case 0x3f2: // Media announcement or answer, §8.8.
                    await HandleMedia(await Blob16(ct), ct);
                    break;
                case 1: // CopyRect
                    await io.ReadAsync(headerScratch.AsMemory(0, 4), ct);
                    long copying = Stopwatch.GetTimestamp();
                    Framebuffer.Copy(Wire.U16(headerScratch), Wire.U16(headerScratch, 2), area);
                    decode += Stopwatch.GetTimestamp() - copying;
                    copied += (long)area.Width * area.Height;
                    regions.Add(area);
                    break;
                case 16: // ZRLE
                case 0x3f3: // Bounded rectangle with an unadvertised pixel encoding.
                    await io.Skip(await ReadU32(ct), ct);
                    Framebuffer.Invalidate(area);
                    break;
                default: throw new InvalidDataException($"Cannot determine rectangle length for {name}, rect {i + 1}/{count}.");
            }
            io.TraceRead(name, rectangle);
        }
        if (!pixelsBeforeMedia && options.Media && media == null && regions.Count != 0)
        {
            // Media may be announced later. Until then these pixels are the picture source.
            pixelsBeforeMedia = true;
            await SelectFramebufferDisplay(ct);
        }
        long read = Stopwatch.GetTimestamp();
        if (next is not null) await next;
        // A layout or a media fallback rearms the Mac with its own full-frame request.
        else if (pollAfter && Volatile.Read(ref resync) == 0 && media is not { State: MediaState.Active or MediaState.Negotiating } &&
            (Probe.Poll || !Framebuffer.IsComplete))
            await RequestUpdate(incremental: Framebuffer.IsComplete && !Probe.Full, ct);
        if (regions.Count > 0) FrameUpdated?.Invoke(new(Framebuffer, regions.AsReadOnly()));
        UpdateMeasured?.Invoke(new(Stopwatch.GetElapsedTime(answered, arrived), Stopwatch.GetElapsedTime(arrived, read),
            Stopwatch.GetElapsedTime(0, decode), io.Received - start, painted, copied, count));
    }

    private async ValueTask<long> PaintRaw(Rectangle area, CancellationToken ct)
    {
        if (area.Width == 0 || area.Height == 0) return 0;
        int stride = checked(area.Width * format.BytesPerPixel);
        byte[]? rented = stride <= pixelScratch.Length ? null : ArrayPool<byte>.Shared.Rent(stride);
        byte[] chunkBuffer = rented ?? pixelScratch;
        int rowsPerChunk = chunkBuffer.Length / stride;
        long decode = 0;
        try
        {
            for (int y = 0; y < area.Height;)
            {
                int rows = Math.Min(rowsPerChunk, area.Height - y);
                int bytes = rows * stride;
                await io.ReadAsync(chunkBuffer.AsMemory(0, bytes), ct);
                long decoding = Stopwatch.GetTimestamp();
                Framebuffer.Paint(new(area.X, area.Y + y, area.Width, rows), chunkBuffer.AsSpan(0, bytes), format);
                decode += Stopwatch.GetTimestamp() - decoding;
                y += rows;
            }
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
        return decode;
    }

    private async ValueTask<long> PaintZlib(Rectangle area, CancellationToken ct)
    {
        int stride = checked(area.Width * format.BytesPerPixel);
        int length = checked(stride * area.Height);
        int compressedLength = Wire.Size(await ReadU32(ct), length + (length / 100) + 65536, "zlib");
        byte[]? rentedCompressed = compressedLength <= compressedScratch.Length ? null : ArrayPool<byte>.Shared.Rent(compressedLength);
        byte[] compressed = rentedCompressed ?? compressedScratch;
        byte[]? rentedPixels = stride <= pixelScratch.Length ? null : ArrayPool<byte>.Shared.Rent(stride);
        byte[] chunkBuffer = rentedPixels ?? pixelScratch;
        try
        {
            await io.ReadAsync(compressed.AsMemory(0, compressedLength), ct);
            long decoding = Stopwatch.GetTimestamp();
            inflater.Begin(compressed, 0, compressedLength);
            try
            {
                if (length > 0)
                {
                    int rowsPerChunk = chunkBuffer.Length / stride;
                    for (int y = 0; y < area.Height;)
                    {
                        int rows = Math.Min(rowsPerChunk, area.Height - y);
                        var chunk = chunkBuffer.AsSpan(0, rows * stride);
                        inflater.Read(chunk);
                        Framebuffer.Paint(new(area.X, area.Y + y, area.Width, rows), chunk, format);
                        y += rows;
                    }
                }
                inflater.Finish();
            }
            finally { inflater.Clear(); }
            return Stopwatch.GetTimestamp() - decoding;
        }
        finally
        {
            if (rentedPixels is not null) ArrayPool<byte>.Shared.Return(rentedPixels);
            if (rentedCompressed is not null) ArrayPool<byte>.Shared.Return(rentedCompressed);
        }
    }

    private async ValueTask<ushort> ReadU16(CancellationToken ct)
    {
        await io.ReadAsync(headerScratch.AsMemory(0, 2), ct);
        return Wire.U16(headerScratch);
    }

    private async ValueTask<uint> ReadU32(CancellationToken ct)
    {
        await io.ReadAsync(headerScratch.AsMemory(0, 4), ct);
        return Wire.U32(headerScratch);
    }

    private async ValueTask<byte[]> Blob16(CancellationToken ct) => await io.Bytes(await ReadU16(ct), ct);
    private async ValueTask<byte[]> Blob32(string name, int max, CancellationToken ct) =>
        await io.Bytes(Wire.Size(await ReadU32(ct), max, name), ct);

    private async Task Cursor(Rectangle area, CancellationToken ct)
    {
        uint id = await ReadU32(ct);
        byte[] data = await Blob32("cursor", 16 << 20, ct);
        if (data.Length > 0)
        {
            int count = Wire.Size((uint)area.Width * (uint)area.Height, 4 << 20, "cursor pixels");
            using var cursorInflater = new SessionInflater();
            var parts = cursorInflater.Decode(data, count * 5);
            var pixels = parts[..(count * 4)];
            for (int i = 0; i < count; i++) pixels[4 * i + 3] = parts[count * 4 + i];
            cursors[id] = new(id, area, pixels);
        }
        if (cursors.TryGetValue(id, out var cursor)) CursorChanged?.Invoke(cursor);
    }
}
