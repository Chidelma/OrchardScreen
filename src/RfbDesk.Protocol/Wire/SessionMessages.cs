using System.Text;

namespace RfbDesk.Protocol;

public sealed partial class RfbSession
{
    private async Task Negotiate(Transport io, CancellationToken ct)
    {
        var banner = await io.Bytes(12, ct);
        Report($"Server version {Encoding.ASCII.GetString(banner).TrimEnd()}");
        io.TraceRead("ProtocolVersion", 0);
        if (!banner.AsSpan().SequenceEqual(Messages.Banner)) throw new NotSupportedException("Expected RFB 003.889 (macOS Screen Sharing).");
        await io.Send("ProtocolVersion", Messages.Banner, ct);
        long start = io.Received;
        int count = (await io.Bytes(1, ct))[0];
        if (count == 0) throw new InvalidDataException("Server offered no security types (failure list).");
        var types = await io.Bytes(count, ct);
        io.TraceRead("security types", start);
        Report($"Server security types [{string.Join(", ", types)}]");
        if (!types.Contains((byte)33)) throw new NotSupportedException("Server did not offer required security type 33.");
    }

    internal async Task Initialize(Transport transport, RecordLayer recordLayer, CancellationToken ct)
    {
        io = transport;
        io.Records = recordLayer;
        await io.Send("ClientInit", Messages.ClientInit, ct);
        long start = io.Received;
        var init = await io.Bytes(24, ct);
        framebuffer = new(Wire.U16(init), Wire.U16(init, 2));
        format = PixelFormat.Parse(init.AsSpan(4));
        DesktopName = Messages.DesktopName(await io.Bytes(Wire.Size(Wire.U32(init, 20), 1 << 20, "Desktop name"), ct));
        io.TraceRead("ServerInit", start);
        Report($"ServerInit {Framebuffer.Width}x{Framebuffer.Height} {format.Bits}bpp name={DesktopName}");
        // ViewerInfo (§5.5) is omitted: its byte format is unconfirmed, a guessed one
        // stalls the rekey, and macOS rekeys and streams frames without it.
        await io.Send("SetEncryption(1)", Messages.Encryption1, ct);

        // Full duplex: accept the rekey immediately while finishing the cleartext
        // prelude. §9's first encrypted outbound record is always 0x1d, seq=0.
        var rekey = FirstRekey(ct);
        try
        {
            await io.Send("SetEncryption(2)", Messages.Encryption2, ct);
        }
        catch
        {
            client.Dispose();
            try { await rekey; } catch (Exception) { /* Preserve the write failure. */ }
            throw;
        }
        await InstallRekey(await rekey, ct);
        Count("message 0x00");
        Count("encoding 0x44f");
        io.TraceRead("FramebufferUpdate (0x44f)", io.Received - 52);
        var mode = new Messages.Mode(options.LogicalWidth, options.LogicalHeight, options.LogicalWidth, options.LogicalHeight);
        await io.Send("SetDisplayConfiguration", Messages.DisplayConfiguration(mode), ct);
        await io.Send("SetEncodings", Messages.SetEncodings(), ct);
        if (!format.Supported)
        {
            await io.Send("SetPixelFormat", Messages.SetPixelFormat, ct);
            format = PixelFormat.Parse(Messages.SetPixelFormat.AsSpan(4));
        }
        format.Validate();
        await RequestFullFrame(ct);
        await AutoUpdate(ct);
        ready = true;
    }

    private async Task<byte[]> FirstRekey(CancellationToken ct)
    {
        var header = await io.Bytes(4, ct);
        if (header[0] != 0 || Wire.U16(header, 2) != 1)
            throw new InvalidDataException("Expected a single-rectangle FramebufferUpdate for initial rekey.");
        var rect = await io.Bytes(12, ct);
        if (Wire.U64(rect) != 0 || Wire.U32(rect, 8) != 0x44f)
            throw new InvalidDataException($"Expected initial rekey 0x44f, received encoding 0x{Wire.U32(rect, 8):x}.");
        return await io.Bytes(36, ct);
    }

    private async ValueTask InstallRekey(byte[] data, CancellationToken ct) =>
        Report($"Rekey generation={await io.InstallRekey(data, ct)}");

    private ValueTask RequestFullFrame(CancellationToken ct) =>
        io.Send("FramebufferUpdateRequest", Messages.FrameRequest(Framebuffer.Width, Framebuffer.Height), ct);

    private ValueTask AutoUpdate(CancellationToken ct) =>
        io.Send("AutoFrameBufferUpdate", Messages.AutoUpdate(Framebuffer.Width, Framebuffer.Height), ct);

    private async Task ReadServerMessage(CancellationToken ct)
    {
        long start = io.Received;
        byte type = (await io.Bytes(1, ct))[0];
        string label = $"message 0x{type:x2}";
        Count(label);
        switch (type)
        {
            case 0: await Update(ct); break;
            case 2: break; // Bell
            case 0x14:
                var status = await io.Bytes(3, ct);
                await io.Skip(Wire.U16(status, 1), ct);
                break;
            case 0x1f:
                var header = await io.Bytes(15, ct);
                IReadOnlyList<PasteboardItem> items = [];
                // Oversized content is skipped like an empty pasteboard; the session continues.
                if (Pasteboard.Fits(header)) items = Pasteboard.Decode(header, await io.Bytes((int)Wire.U32(header, 11), ct));
                else
                {
                    Report($"Skipped a {Wire.U32(header, 11)}-byte clipboard reply over the size limit");
                    await io.Skip(Wire.U32(header, 11), ct);
                }
                TaskCompletionSource<IReadOnlyList<PasteboardItem>>? reply = null;
                lock (fetches)
                    if (fetches.First is { } first)
                    {
                        reply = first.Value;
                        fetches.RemoveFirst();
                    }
                reply?.TrySetResult(items);
                break;
            case 3: // standard ServerCutText
                var cut = await io.Bytes(7, ct);
                await io.Skip(Wire.U32(cut, 3), ct);
                break;
            default: throw new InvalidDataException($"Cannot determine length of server {label}.");
        }
        io.TraceRead(label, start);
    }

    private async Task Update(CancellationToken ct)
    {
        int count = Wire.U16(await io.Bytes(3, ct), 1);
        var regions = new List<Rectangle>();
        for (int i = 0; i < count; i++)
        {
            long start = io.Received;
            var header = await io.Bytes(12, ct);
            var area = Metadata.Bounds(header);
            uint encoding = Wire.U32(header, 8);
            string name = $"encoding 0x{encoding:x}";
            Count(name);
            if (encoding == 0xffffff20) // LastRect (-224)
            {
                io.TraceRead(name, start);
                break;
            }
            switch (encoding)
            {
                case 0:
                case 6:
                    Framebuffer.Validate(area);
                    int length = checked(area.Width * area.Height * 4);
                    byte[] pixels = encoding == 0 ? await io.Bytes(length, ct)
                        : inflater.Decode(await Blob32("zlib", length + (length / 100) + 65536, ct), length);
                    Framebuffer.Paint(area, pixels, format);
                    regions.Add(area);
                    break;
                case 0x44f:
                    await InstallRekey(await io.Bytes(36, ct), ct);
                    break;
                case 0x450: await Cursor(area, ct); break;
                case 0x451:
                    var layout = Metadata.Layout(await Blob16(ct), area);
                    if (Framebuffer.Width != layout.Width || Framebuffer.Height != layout.Height)
                    {
                        framebuffer = new(layout.Width, layout.Height);
                        regions.Clear();
                    }
                    Report($"Display layout logical={layout.LogicalWidth}x{layout.LogicalHeight} framebuffer={layout.Width}x{layout.Height}");
                    await io.Send("AutoFrameBufferUpdate", Messages.AutoUpdate(Framebuffer.Width, Framebuffer.Height), ct,
                        ("FramebufferUpdateRequest", Messages.FrameRequest(Framebuffer.Width, Framebuffer.Height)));
                    LayoutChanged?.Invoke(layout);
                    break;
                case 0x453: _ = Metadata.Keysyms(await Blob16(ct)); break;
                case 0x455: KeyboardInputSource = Metadata.InputSource(await Blob16(ct)); break;
                case 0x456: // DeviceInfo message_size counts bytes after its u16 prefix.
                case 0x3f2: // Unrequested media announcement, §8.8.
                    await io.Skip(Wire.U16(await io.Bytes(2, ct)), ct);
                    break;
                case 1: // Unadvertised CopyRect: two source coordinates.
                    await io.Skip(4, ct);
                    Framebuffer.Invalidate(area);
                    break;
                case 16: // ZRLE
                case 0x3f3: // Bounded rectangle with an unadvertised pixel encoding.
                    await io.Skip(Wire.U32(await io.Bytes(4, ct)), ct);
                    Framebuffer.Invalidate(area);
                    break;
                default: throw new InvalidDataException($"Cannot determine rectangle length for {name}, rect {i + 1}/{count}.");
            }
            io.TraceRead(name, start);
        }
        // The live Mac answers each request with one update and doesn't stream after 0x09,
        // so every update asks for the next. The first update can carry only metadata.
        await io.Send("FramebufferUpdateRequest", Messages.FrameRequest(Framebuffer.Width, Framebuffer.Height,
            incremental: Framebuffer.IsComplete), ct);
        if (regions.Count > 0) FrameUpdated?.Invoke(new(Framebuffer, regions.AsReadOnly()));
    }

    private async ValueTask<byte[]> Blob16(CancellationToken ct) => await io.Bytes(Wire.U16(await io.Bytes(2, ct)), ct);
    private async ValueTask<byte[]> Blob32(string name, int max, CancellationToken ct) =>
        await io.Bytes(Wire.Size(Wire.U32(await io.Bytes(4, ct)), max, name), ct);

    private async Task Cursor(Rectangle area, CancellationToken ct)
    {
        uint id = Wire.U32(await io.Bytes(4, ct));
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
