namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    public bool CanReceiveFiles => ServerCommandSupported(0x20) && ServerCommandSupported(0x22);
    public event Action<uint, string>? DropTargetReceived;
    private readonly Dictionary<uint, FileUpload> uploads = [];
    private uint nextUploadId;
    internal event Action<DropReply>? DropReceived;

    public ValueTask SendDragEnterAsync(uint dragId, IReadOnlyList<DragItem> items, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("DropEvent", Pasteboard.DropEvent(dragId, items), ct);
    }

    public ValueTask SendDragCancelAsync(uint dragId, CancellationToken ct = default)
    {
        EnsureReady();
        return io.Send("DropCancel", Pasteboard.CancelDrop(dragId), ct);
    }

    public async Task<UploadResult> UploadAsync(string directory, IReadOnlyList<UploadEntry> entries,
        Action<UploadProgress>? progress = null, CancellationToken ct = default)
    {
        uint id;
        FileUpload upload;
        lock (lifetime)
        {
            if (disposed) return new(UploadStatus.Disconnected);
            EnsureReady();
            do { id = unchecked(++nextUploadId); } while (id == 0 || uploads.ContainsKey(id));
            upload = new(id, message => io.Send($"FileCopy({Wire.U16(message, 8)})", message, CancellationToken.None),
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
            uploads.Add(id, upload);
        }
        try { return await upload.Run(directory, entries, progress, ct).ConfigureAwait(false); }
        finally { lock (lifetime) uploads.Remove(id); }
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
}
