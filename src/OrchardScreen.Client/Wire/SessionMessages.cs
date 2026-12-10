using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private long requested;
    private int resync; // Set off the reader when media stops; the reader then starts a fresh framebuffer.
    private bool initialLayoutPending, pixelsBeforeMedia;
    private volatile TaskCompletionSource? retrySettled;
    private Task? framebufferResume;
    private byte[]? firstAnnouncement;
    private bool reofferRequested;
    private PresentationRegion offeredRegion; // Written by the reader and by retries; guarded by lifetime.
    private PresentationRegion OfferedRegion
    {
        get { lock (lifetime) return offeredRegion; }
        set { lock (lifetime) offeredRegion = value; }
    }
    // The display the current media session captures. Canvas is the size its answer confirmed.
    private sealed record VideoTarget(uint? DisplayId, (int Width, int Height)? Canvas);
    private volatile VideoTarget? videoTarget;
    private readonly byte[] headerScratch = new byte[16];
    private readonly byte[] pixelScratch = new byte[65536];
    private readonly byte[] compressedScratch = new byte[65536];

    private PresentationRegion VideoRegion(DisplayLayout layout)
    {
        var target = videoTarget;
        return layout.Combined.SessionRegion(target?.DisplayId, target?.Canvas);
    }

    /// <summary>The region a decoded video canvas of this size shows. Prefers the display the session already
    /// identified, so a same-sized display elsewhere in the layout does not take over the input.</summary>
    public PresentationRegion PresentedVideoRegion(DisplayLayout layout, (int Width, int Height) canvas) =>
        videoTarget is { DisplayId: { } id } ? layout.Combined.SessionRegion(id, canvas) : layout.Combined.PresentedRegion(canvas);

    public PresentationRegion SessionDisplay(DisplayLayout layout) =>
        layout.SingleDisplaySelected ? layout.FramebufferRegion : VideoRegion(layout);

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
        ServerNameField = await io.Bytes(Wire.Size(Wire.U32(init, 20), 1 << 20, "Desktop name"), ct);
        DesktopName = Messages.DesktopName(ServerNameField.Span);
        io.TraceRead("ServerInit", start);
        Report($"ServerInit {Framebuffer.Width}x{Framebuffer.Height} {format} name={DesktopName}");
        // Capability 20 enables MiscStatus, including clipboard notifications.
        var info = Messages.ViewerInfo();
        await io.Send("ViewerInfo", info, ct).ConfigureAwait(false);
        Report($"C→S ViewerInfo {Convert.ToHexString(info)}");
        await io.Send("SetEncryption(1)", Messages.Encryption1, ct);

        // Full duplex: accept the rekey immediately while finishing the cleartext
        // prelude.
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
        initialLayoutPending = true;
        if (options.CreateDisplay)
            await io.Send("SetDisplayConfiguration", options.DynamicResolution
                ? Messages.DynamicDisplayConfiguration(InitialMode, Probe.Rotations)
                : Messages.DisplayConfiguration(InitialMode), ct);
        await io.Send("SetEncodings", Messages.SetEncodings(options.Media ? [0x3f2, .. Encodings] : Encodings), ct);
        var wanted = options.Depth == PixelDepth.Bits16 ? Messages.SetPixelFormat565 : Messages.SetPixelFormat;
        if (format.Bits != wanted[4] || !format.Supported)
        {
            await io.Send("SetPixelFormat", wanted, ct);
            format = PixelFormat.Parse(wanted.AsSpan(4));
        }
        format.Validate();
        await RequestUpdate(incremental: false, ct);
        await AutoUpdate(ct);
        ready = true;
    }

    private async ValueTask HandleMedia(byte[] payload, CancellationToken ct)
    {
        if (!options.Media || payload.Length < 4) return;
        int type = Wire.U16(payload, 2);
        if (type == 2)
        {
            Count("media answer");
            var answer = MediaAnswer.Parse(payload);
            Report($"Media answer: video SSRC={answer?.VideoSsrc} canvas={answer?.CanvasSize}");
            var answering = media;
            if (answering is not null && (answering.State == MediaState.Negotiating || answering.ReofferPending) &&
                answer?.CanvasSize is { } canvas)
            {
                var confirmed = DesktopLayout.PresentedRegion(canvas);
                // The answer only gives a size. Keep the display this offer was for whenever it is consistent.
                var displayId = OfferedRegion is { DisplayId: { } offeredId } offered &&
                    (answering.ReofferPending || offered.PixelSize == canvas) ? offeredId : (uint?)null;
                var target = new VideoTarget(displayId ?? confirmed.DisplayId, canvas);
                videoTarget = target;
                if (confirmed.DisplayId.HasValue && confirmed.DisplayId == target.DisplayId) OfferedRegion = confirmed;
                answering.SetCanvasSize(canvas);
            }
            answering?.Answered(Stopwatch.GetTimestamp(), answer?.VideoSsrc);
            await ReofferIfChanged(ct);
            return;
        }
        if (type != 1 || media is not null) return;
        Report($"Media announcement {Convert.ToHexString(payload.AsSpan(0, Math.Min(payload.Length, 32)))}");
        await StartMedia(payload, retry: false, ct);
    }

    private async ValueTask StartMedia(byte[] payload, bool retry, CancellationToken ct)
    {
        MediaSession created;
        string? bindError = null;
        byte[]? offer = null;
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (payload.Length < 22 || Wire.U16(payload, 8) == 0 || Wire.U16(payload, 14) == 0)
                created = new(MediaState.Unavailable, MediaEndReason.NoPorts);
            else
            {
                var local = ((IPEndPoint)client.Client.LocalEndPoint!).Address;
                try { created = new(local, Wire.U16(payload, 8), Wire.U16(payload, 14), PendingDisplayRequest, retry); }
                catch (SocketException error)
                {
                    bindError = error.Message;
                    created = new(MediaState.Failed, MediaEndReason.BindFailed);
                }
            }
            framebufferResume = null;
            reofferRequested = false;
            created.StateChanged += state =>
            {
                if (state == MediaState.Failed) _ = ResumeFramebuffer(created);
                if (retry) Report($"Media retry: {state} {created.EndReason}");
            };
            if (created.State == MediaState.Negotiating)
            {
                firstAnnouncement ??= payload;
                // A retry offers the previously captured display again, but only its answer confirms it.
                videoTarget = videoTarget?.DisplayId is { } previous ? new(previous, null) : null;
                offeredRegion = VideoRegion(DesktopLayout);
                if (displayLayout is not null) created.SetCanvasSize(offeredRegion.PixelSize);
                offer = created.CreateOffer(Probe.ReuseOffer);
            }
            media = created;
        }
        try
        {
            if (bindError is not null) Report($"Media UDP bind failed: {bindError}");
            MediaStarted?.Invoke(created);
            // No ports or no sockets: framebuffer updates need 0x3f2 withdrawn, as after media.
            if (offer is null)
            {
                if (retry) Report($"Media retry: {created.State} {created.EndReason}");
                await ResumeFramebuffer(created);
                return;
            }
            ValueTask combine;
            lock (lifetime)
                combine = created.State == MediaState.Negotiating && selectedDisplayId.HasValue
                    ? SetDisplay(null, ct) : ValueTask.CompletedTask;
            await combine;
            // A subscriber may already have stopped media.
            ValueTask sending;
            lock (lifetime)
            {
                if (created.State != MediaState.Negotiating) return;
                sending = retry
                    ? io.Send("SetEncodings", Messages.SetEncodings([0x3f2, .. Encodings]), ct, ("MediaStreamOptions", offer))
                    : io.Send("MediaStreamOptions", offer, ct);
            }
            await sending.ConfigureAwait(false);
            created.OfferSent(Stopwatch.GetTimestamp());
        }
        catch
        {
            created.Stop("Sending the media offer failed.", MediaEndReason.ReceiveFailed);
            throw;
        }
        finally
        {
            if (offer is not null) CryptographicOperations.ZeroMemory(offer);
        }
    }

    private async ValueTask ReofferIfChanged(CancellationToken ct)
    {
        if (media is not { State: MediaState.Active, ReofferPending: false } active ||
            displayLayout is not { } layout) return;
        var region = VideoRegion(layout);
        var offered = OfferedRegion;
        if (!reofferRequested && region.PixelSize == offered.PixelSize && region.LogicalSize == offered.LogicalSize) return;
        var offer = active.BeginReoffer(region.PixelSize, Probe.ReuseOffer);
        if (offer is null) return;
        OfferedRegion = region;
        reofferRequested = false;
        try
        {
            await io.Send("MediaStreamOptions", offer, ct);
            active.OfferSent(Stopwatch.GetTimestamp());
            Count("media re-offer");
        }
        finally { CryptographicOperations.ZeroMemory(offer); }
    }

    /// <summary>Back on the framebuffer path after media fails or stops. While 0x3f2 stays advertised the Mac
    /// answers framebuffer requests with metadata only, so first advertise the list without it, then ask
    /// for a full frame, which restarts the request-per-update cycle. Live 2026-11-29: the full frame came
    /// 770 ms after media ended. The pixels from before video are stale, so the reader
    /// starts a fresh framebuffer that is complete again only once the full frame has covered it.
    /// A closed session surfaces its error on the reader.</summary>
    internal Task ResumeFramebuffer(MediaSession ended)
    {
        lock (lifetime)
        {
            if (disposed || !ReferenceEquals(media, ended)) return Task.CompletedTask;
            return framebufferResume ??= WithdrawMedia();
        }
    }

    private async Task WithdrawMedia()
    {
        Volatile.Write(ref resync, 1);
        try
        {
            await io.Send("SetEncodings", Messages.SetEncodings(Encodings), CancellationToken.None);
            await SelectFramebufferDisplay(CancellationToken.None, resuming: true);
            await RearmFramebuffer(CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Report($"Resuming framebuffer updates failed: {e.Message}");
        }
    }

    private ValueTask SelectFramebufferDisplay(CancellationToken ct, bool resuming = false)
    {
        lock (lifetime)
        {
            if (resuming) probeCombined = false;
            if (displayLayout is not { HasMultipleDisplays: true } layout ||
                media is { State: MediaState.Negotiating or MediaState.Active } || probeCombined)
                return ValueTask.CompletedTask;
            if (!resuming && selectedDisplayId.HasValue) return ValueTask.CompletedTask;
            var id = layout.Find(videoTarget?.DisplayId)?.Id ?? layout.Displays.FirstOrDefault(d => (d.Flags & 1) != 0)?.Id;
            return id.HasValue && id != selectedDisplayId ? SetDisplay(id, ct) : ValueTask.CompletedTask;
        }
    }

    private int[] Encodings => [.. (Probe.Encodings ?? Messages.Encodings).Where(e => e != 0x3f2)];

    /// <summary>Starts a fresh offer on the first announcement's UDP ports after framebuffer fallback.</summary>
    public async Task<bool> RetryMediaAsync(CancellationToken ct)
    {
        MediaSession previous;
        byte[] announcement;
        Task resumed;
        lock (lifetime)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!options.Media || IsMediaBusy || DisplayRequestPending || firstAnnouncement is null ||
                media is not { State: MediaState.Failed } failed || failed.EndReason == MediaEndReason.BindFailed)
                return false;
            previous = failed;
            announcement = firstAnnouncement;
            retrySettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            resumed = ResumeFramebuffer(previous);
        }
        try
        {
            await resumed.WaitAsync(ct).ConfigureAwait(false);
            previous.Dispose();
            ct.ThrowIfCancellationRequested();
            Report($"Retrying HEVC after {previous.EndReason} on the existing connection");
            await StartMedia(announcement, retry: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = FinishRetry(media);
        }
        return true;
    }

    private async Task FinishRetry(MediaSession? attempt)
    {
        if (attempt?.RetryStartup is { } startup)
        {
            await startup.ConfigureAwait(false);
            if (attempt.State == MediaState.Active) Report("HEVC retry delivered video");
        }
        lock (lifetime)
        {
            retrySettled!.TrySetResult();
            retrySettled = null;
        }
        MediaOrDisplaySettled?.Invoke();
    }

    private async Task<byte[]> FirstRekey(CancellationToken ct)
    {
        var header = await io.Bytes(4, ct);
        while (header[0] == 0x14)
        {
            Count("message 0x14");
            await ReadMiscStatus(header, ct);
            header = await io.Bytes(4, ct);
        }
        if (header[0] != 0 || Wire.U16(header, 2) != 1)
            throw new InvalidDataException("Expected a single-rectangle FramebufferUpdate for initial rekey.");
        var rect = await io.Bytes(12, ct);
        if (Wire.U64(rect) != 0 || Wire.U32(rect, 8) != 0x44f)
            throw new InvalidDataException($"Expected initial rekey 0x44f, received encoding 0x{Wire.U32(rect, 8):x}.");
        return await io.Bytes(36, ct);
    }

    private async ValueTask InstallRekey(byte[] data, CancellationToken ct) =>
        Report($"Rekey generation={await io.InstallRekey(data, ct)}");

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
        long received = ClipboardClock.GetTimestamp();
        var declaration = clipboardDeclaration;
        ClipboardHeader?.Invoke(false, prefix.Concat(body).ToArray());
        if (body.Length < 4) return;
        ushort command = Wire.U16(body, 2);
        MiscStatusReceived?.Invoke(command);
        if (command == 2) ClipboardChanged?.Invoke();
        if (command == 11) UserSessionChanged?.Invoke();
        if (command == 3 && declaration != null) NotifyClipboardDataRequested(declaration, received);
    }

    private async ValueTask ReadDropReply(byte type, CancellationToken ct)
    {
        int headerSize = DropReply.HeaderSize(type);
        await io.ReadAsync(headerScratch.AsMemory(1, headerSize - 1), ct);
        uint length = Wire.U32(headerScratch, headerSize - 4);
        var notify = DropReceived;
        var target = type == 0x1e ? DropTargetReceived : null;
        bool receivingUpload = false;
        if (type == 0x22) lock (lifetime) receivingUpload = uploads.Count != 0;
        bool fits = DropReply.Fits(headerScratch, length);
        if (fits && notify == null && target == null && !receivingUpload)
        {
            await io.Skip(length, ct);
            return;
        }

        // An out-of-range length can exceed int.MaxValue. Retain only the trace prefix in that case.
        int keep = fits ? (int)length : (int)Math.Min(length, (uint)(64 - headerSize));
        byte[] bytes = new byte[headerSize + keep];
        headerScratch.AsSpan(0, headerSize).CopyTo(bytes);
        await io.ReadAsync(bytes.AsMemory(headerSize), ct);
        if (!fits)
        {
            Report($"Skipped S→C 0x{type:x2} length={(long)headerSize + length} hex={Convert.ToHexString(bytes)} (invalid size)");
            await io.Skip(length - (uint)keep, ct);
            return;
        }

        DropReply reply;
        try { reply = DropReply.Parse(bytes); }
        catch (InvalidDataException error)
        {
            Report($"Skipped S→C 0x{type:x2} length={bytes.Length} hex={Convert.ToHexString(bytes.AsSpan(0, Math.Min(64, bytes.Length)))} ({error.Message})");
            return;
        }
        if (reply.Directory is { } directory) target?.Invoke(reply.SessionId, directory);
        if (receivingUpload)
            lock (lifetime)
                if (uploads.TryGetValue(reply.SessionId, out var upload)) upload.Receive(reply);
        notify?.Invoke(reply);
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

    private async ValueTask<bool> ReadLayout(Rectangle area, CancellationToken ct)
    {
        // A resize or selection sent while this rectangle is being read belongs to a later reply.
        bool initialLayout;
        LinkedListNode<LayoutRequest>? reply;
        lock (lifetime)
        {
            initialLayout = initialLayoutPending;
            reply = initialLayout ? null : layoutRequests.First;
        }
        var layout = Metadata.Layout(await Blob16(ct), area);
        // A layout without usable geometry still rearms and settles requests below.
        bool adopted = layout is { Width: > 0, Height: > 0, LogicalWidth: > 0, LogicalHeight: > 0 };
        bool replaced = false;
        if (adopted)
        {
            uint? previousDisplay;
            ValueTask selecting = default;
            lock (lifetime)
            {
                previousDisplay = displayLayout?.SelectedDisplayId;
                if (layout.Displays.Count == 0 && displayLayout is { } previous)
                    layout = layout with { Displays = previous.Displays };
                foreach (var display in layout.Displays) lastDisplayBounds[display.Id] = display.GlobalBounds;
                if (layout.Find(selectedDisplayId) == null) selectedDisplayId = null;

                uint? reportedId = previousDisplay;
                if (reply?.Value is { ResizeTime: null } selection)
                {
                    if (layout.ReportsSelectionSize(selection.DisplayId)) reportedId = selection.DisplayId;
                    else reply = null;
                }
                displayLayout = layout = layout with { SelectedDisplayId = layout.Find(reportedId)?.Id };
                if (heldGlobal is { } held && layout.DisplayAt(held.Point) == null)
                    selecting = ReleaseGlobal(held.Point, held, ct);
                // ServerInit has no display IDs. The first 0x451 completes RFB-only setup.
                if (!options.Media || pixelsBeforeMedia || media is { State: MediaState.Unavailable or MediaState.Failed })
                    selecting = SentBoth(selecting, SelectFramebufferDisplay(ct));
            }
            await selecting;
            // An answer that arrived before the first layout is bound to its display now.
            if (media is { State: MediaState.Negotiating or MediaState.Active } &&
                videoTarget is { DisplayId: null, Canvas: { } answerCanvas } target &&
                layout.PresentedRegion(answerCanvas) is { DisplayId: not null } confirmed)
            {
                videoTarget = target with { DisplayId = confirmed.DisplayId };
                OfferedRegion = confirmed;
            }
            if (media is { State: MediaState.Negotiating } starting)
                starting.SetCanvasSize(VideoRegion(layout).PixelSize);
            if (Framebuffer.Width != layout.Width || Framebuffer.Height != layout.Height || previousDisplay != layout.SelectedDisplayId)
            {
                framebuffer = new(layout.Width, layout.Height);
                replaced = true;
            }
        }
        Report($"Display layout logical={layout.LogicalWidth}x{layout.LogicalHeight} framebuffer={layout.Width}x{layout.Height}" +
            string.Concat(layout.Displays.Select(display => $" [id={display.Id} global={display.GlobalBounds} scaled={display.ScaledBounds} flags=0x{display.Flags:x}]")));
        if (!adopted && reply?.Value is { ResizeTime: null }) reply = null;
        bool requestedLayout = reply?.Value.ResizeTime.HasValue == true;
        await RearmFramebuffer(ct);
        if (requestedLayout && media is { State: MediaState.Active })
            reofferRequested = true;
        await ReofferIfChanged(ct);
        lock (lifetime)
        {
            if (initialLayout) initialLayoutPending = false;
            if (reply?.List != null) layoutRequests.Remove(reply);
        }
        reply?.Value.Confirmation?.TrySetResult(layout);
        if (adopted) LayoutChanged?.Invoke(layout);
        MediaOrDisplaySettled?.Invoke();
        return replaced;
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
