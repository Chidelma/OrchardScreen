using System.Net.Sockets;
using System.Text;

namespace OrchardScreen.Client;

public sealed record DragItem(string Name, bool IsDirectory)
{
    internal static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Contains('/') || name.Contains('\0') ||
            Encoding.UTF8.GetByteCount(name) > 1023)
            throw new ArgumentException("Expected a single file name of at most 1023 UTF-8 bytes.", nameof(name));
    }
}

/// <summary>One preorder entry. OpenRead returns an owned stream whose Length is the current data fork size.</summary>
public sealed record UploadEntry(int Depth, string Name, bool IsDirectory, long Length,
    DateTimeOffset? Created, DateTimeOffset? Modified, DateTimeOffset? AttributesModified,
    DateTimeOffset? Accessed, DateTimeOffset? Backup, Func<Stream>? OpenRead);

public enum UploadStatus { Success, MacError, LocalError, Cancelled, TimedOut, Disconnected }
public sealed record UploadResult(UploadStatus Status, string? FinalName = null, short? MacError = null, string? Detail = null);
public readonly record struct UploadProgress(long BytesSent, long TotalBytes);

// One command stream and one receiver completion. The RFB reader never waits for the sender.
internal sealed class FileUpload(uint id, Func<byte[], ValueTask> write,
    TimeSpan doneTimeout, TimeSpan stopTimeout)
{
    private readonly TaskCompletionSource<UploadResult> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool ended;

    internal void Receive(DropReply reply)
    {
        // 300 is advisory receiver progress. The upload callback counts bytes actually sent.
        if (reply.SessionId == id && reply.Command == 200 && reply.Error is short error)
            done.TrySetResult(new(error == 0 ? UploadStatus.Success : UploadStatus.MacError, reply.FinalName, error));
    }

    internal void Disconnect() => done.TrySetResult(new(UploadStatus.Disconnected));

    private async ValueTask Send(byte[] message)
    {
        try { await write(message).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or System.Security.Cryptography.CryptographicException)
        {
            Disconnect();
            throw;
        }
    }

    internal async Task<UploadResult> Run(string directory, IReadOnlyList<UploadEntry> entries,
        Action<UploadProgress>? progress, CancellationToken ct)
    {
        bool started = false;
        UploadResult failure;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (entries.Count == 0 || !directory.StartsWith('/') || directory.Contains('\0') ||
                Encoding.UTF8.GetByteCount(directory) > 1023)
                throw new ArgumentException("Expected one source and an absolute Mac drop directory.");
            int folders = 0, maxDepth = 0;
            long total = 0, sent = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[i];
                DragItem.ValidateName(entry.Name);
                if (entry.Depth < 0 || entry.Depth > maxDepth || entry.Depth > ushort.MaxValue ||
                    (i > 0 && entry.Depth == 0) || entry.Length < 0 ||
                    (entry.IsDirectory ? entry.Length != 0 : entry.OpenRead == null))
                    throw new ArgumentException($"Invalid upload entry: {entry.Name}");
                maxDepth = entry.Depth + (entry.IsDirectory ? 1 : 0);
                if (entry.IsDirectory) folders++;
                total = checked(total + entry.Length);
            }

            await Send(FileCopy.StartReceive(id, directory)).ConfigureAwait(false);
            started = true;
            if (done.Task.IsCompleted) return await ReceiverResult();
            ct.ThrowIfCancellationRequested();
            await Send(FileCopy.ItemInfo(id, entries[0].IsDirectory, total, entries.Count - folders, folders)).ConfigureAwait(false);
            byte[] buffer = new byte[FileCopy.ChunkSize];
            foreach (var entry in entries)
            {
                if (done.Task.IsCompleted) return await ReceiverResult();
                ct.ThrowIfCancellationRequested();
                using var stream = entry.IsDirectory ? null : entry.OpenRead!();
                long length = stream?.Length ?? 0;
                if (length != entry.Length)
                {
                    total = checked(total - entry.Length + length);
                    progress?.Invoke(new(sent, total));
                }
                await Send(FileCopy.NewItem(id, entry, length)).ConfigureAwait(false);
                for (long remaining = length; remaining > 0;)
                {
                    if (done.Task.IsCompleted) return await ReceiverResult();
                    ct.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(remaining, buffer.Length);
                    await stream!.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    if (done.Task.IsCompleted) return await ReceiverResult();
                    ct.ThrowIfCancellationRequested();
                    await Send(FileCopy.Data(id, buffer.AsSpan(0, count))).ConfigureAwait(false);
                    remaining -= count;
                    sent += count;
                    progress?.Invoke(new(sent, total));
                }
            }
            if (done.Task.IsCompleted) return await ReceiverResult();
            ct.ThrowIfCancellationRequested();
            await Send(FileCopy.End(id)).ConfigureAwait(false);
            ended = true;
            try { return await done.Task.WaitAsync(doneTimeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { failure = new(UploadStatus.TimedOut); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { failure = new(UploadStatus.Cancelled); }
        catch (Exception) when (done.Task.IsCompleted) { return await ReceiverResult(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or OverflowException or InvalidOperationException or TimeoutException)
        {
            failure = new(UploadStatus.LocalError, Detail: e.Message);
        }

        if (done.Task.IsCompleted) return await ReceiverResult();
        if (started)
        {
            try
            {
                await Send(FileCopy.Stop(id)).ConfigureAwait(false);
                var stopped = await done.Task.WaitAsync(stopTimeout).ConfigureAwait(false);
                if (ended && stopped.Status == UploadStatus.Success) return stopped;
                if (stopped.Status == UploadStatus.Disconnected && failure.Status != UploadStatus.TimedOut) return stopped;
                failure = failure with { FinalName = stopped.FinalName };
            }
            catch (TimeoutException) { }
            catch (Exception) when (done.Task.IsCompleted) { return await ReceiverResult(); }
        }
        return failure;
    }

    private async Task<UploadResult> ReceiverResult()
    {
        var result = await done.Task.ConfigureAwait(false);
        return result.Status == UploadStatus.Success && !ended
            ? new(UploadStatus.MacError, result.FinalName, 0, "Receiver finished before EndSession.")
            : result;
    }
}
