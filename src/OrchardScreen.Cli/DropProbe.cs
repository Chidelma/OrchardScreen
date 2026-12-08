using System.Security.Cryptography;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal sealed record DropProbe(IReadOnlyList<string> Paths, (int X, int Y) EnterAt, (int X, int Y) DropAt, bool EncryptedPointer)
{
    internal async Task<int> Run(RfbSession session, CancellationToken ct, DropSafety? safety = null)
    {
        safety ??= DropSafety.Live;
        var nameField = session.ServerNameField;
        Console.WriteLine($"ServerInit name field ({nameField.Length} bytes) hex={Convert.ToHexString(nameField.Span)}");
        foreach (byte opcode in new byte[] { 0x0e, 0x20, 0x22 })
        {
            string advertised = nameField.Length < 6 + 16 ? "unknown (short name field)"
                : ((nameField.Span[6 + opcode / 8] & (0x80 >> (opcode % 8))) != 0).ToString();
            Console.WriteLine($"Assuming bitmap at name[6..22]: 0x{opcode:x2} advertised={advertised}");
        }

        var sources = UploadSources.Select(Paths);
        if (sources.Length == 0) throw new ArgumentException("No transferable sources.");
        uint dragId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var location = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTarget(uint id, string directory)
        {
            if (id == dragId) location.TrySetResult(directory);
        }
        void OnReply(DropReply reply)
        {
            byte[] bytes = reply.Bytes;
            string command = reply.Command is { } cmd ? $" cmd={cmd}" : "";
            string prefix = Convert.ToHexString(bytes.AsSpan(0, Math.Min(64, bytes.Length)));
            Console.WriteLine($"S→C 0x{bytes[0]:x2} length={bytes.Length} id={reply.SessionId}{command} hex={prefix}");
            if (reply.Progress is double progress) Console.WriteLine($"FileCopy id={reply.SessionId} progress={progress:P1}");
        }

        using var reading = new CancellationTokenSource();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ReadLoop()
        {
            try
            {
                while (true)
                {
                    await session.ReadMessageAsync(reading.Token).ConfigureAwait(false);
                    if (session.Framebuffer.IsComplete) firstFrame.TrySetResult();
                }
            }
            finally { await operation.CancelAsync(); }
        }
        session.DropTargetReceived += OnTarget;
        session.DropReceived += OnReply;
        var reader = ReadLoop();
        var token = operation.Token;
        var position = EnterAt;
        ValueTask Pointer(PointerButtons buttons) => EncryptedPointer
            ? session.SendDragPointerAsync(position.X, position.Y, buttons)
            : session.SendPointerAsync(position.X, position.Y, buttons);

        bool dragging = false;
        try
        {
            try { await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token); }
            catch (TimeoutException) { throw new IOException("No complete framebuffer within 10s; drag has not started."); }
            // InputProbe observed the Mac discarding input for ~1.8 s after the first frame.
            await Task.Delay(TimeSpan.FromSeconds(2.5), token);
            var bounds = session.DesktopLayout.FramebufferRegion.LogicalSize;
            if (DropAt.X >= bounds.Width || DropAt.Y >= bounds.Height)
                throw new ArgumentOutOfRangeException(nameof(DropAt), $"Drop outside logical desktop {bounds.Width}x{bounds.Height}.");
            // StartDrag on the Mac synthesizes a press at the current cursor location.
            await safety.RequireIdleAsync(session.Host, token);
            await Pointer(PointerButtons.None);
            Console.WriteLine($"DropEvent id={dragId} items={sources.Length} enter={EnterAt} drop={DropAt} (pointer {(EncryptedPointer ? "0x10" : "0x05")})");
            await session.SendDragEnterAsync(dragId, sources.Select(s => s.Item).ToArray());
            dragging = true;
            await Pointer(PointerButtons.Left);
            for (int step = 1; step <= 10; step++)
            {
                await Task.Delay(30, token);
                position = (EnterAt.X + (DropAt.X - EnterAt.X) * step / 10, EnterAt.Y + (DropAt.Y - EnterAt.Y) * step / 10);
                await Pointer(PointerButtons.Left);
            }
            await Pointer(PointerButtons.None);
            dragging = false;
            string directory;
            try { directory = await location.Task.WaitAsync(TimeSpan.FromSeconds(10), token); }
            catch (TimeoutException)
            {
                Console.Error.WriteLine($"No 0x1e for drag {dragId} within 10s.");
                return 1;
            }
            Console.WriteLine($"Mac directory={directory}");
            bool success = true;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                IReadOnlyList<UploadEntry> entries;
                try { entries = await Task.Run(() => UploadSources.Scan(source, token), token); }
                catch (Exception e) when (UploadSources.IsSourceError(e))
                {
                    Console.Error.WriteLine($"{source.Item.Name}: {UploadStatus.LocalError} {e.Message}");
                    success = false;
                    continue;
                }
                Console.WriteLine($"Uploading {source.Item.Name} entries={entries.Count} bytes={entries.Sum(e => e.Length)}");
                var result = await safety.UploadAsync(directory, source.Item.Name, source.Item.IsDirectory, verified => session.UploadAsync(verified, entries, ct: token));
                Console.WriteLine($"{source.Item.Name}: {result.Status} error={result.MacError} final name={result.FinalName} {result.Detail}");
                token.ThrowIfCancellationRequested();
                success &= result.Status == UploadStatus.Success;
                if (result.Status == UploadStatus.Disconnected) break;
            }
            return success ? 0 : 1;
        }
        finally
        {
            try
            {
                if (dragging && !reader.IsCompleted)
                {
                    try { await session.SendDragCancelAsync(dragId); }
                    finally { await Pointer(PointerButtons.None); }
                }
            }
            finally
            {
                bool readerFaulted = reader.IsFaulted;
                await reading.CancelAsync();
                try { await reader; }
                // Windows reports a socket read aborted by this cancellation as an IOException.
                catch (Exception e) when (!readerFaulted && reading.IsCancellationRequested && e is OperationCanceledException or IOException) { }
                finally { session.DropReceived -= OnReply; session.DropTargetReceived -= OnTarget; }
            }
        }
    }
}
