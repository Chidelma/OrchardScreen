using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Clipboard;

namespace OrchardScreen.Cli;

internal sealed class PromiseProbe(RfbSession session)
{
    private int inspectionId = 100;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<(ushort Cmd, TimeSpan At)> commands = new();
    private readonly string prefix = "dev.orchardscreen.probe." + Guid.NewGuid().ToString("N");
    private readonly List<string> failures = [];
    private volatile ClipboardWriteMarker? currentWrite;
    private volatile TaskCompletionSource<ClipboardReply>? pendingRead;
    private const string Marker = "OrchardScreen-promise-probe";
    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, "promise-pasteboard.swift");

    private void Log(string message) => Console.WriteLine($"{clock.Elapsed.TotalSeconds,8:F3}s {message}");

    private static Process Start(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        info.Environment.Remove("ORCHARDSCREEN_PASSWORD");
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException($"Could not start {executable}");
    }

    private async Task Idle(string step, CancellationToken ct, bool quiet = false)
    {
        using var ioreg = Start("/usr/sbin/ioreg", "-r", "-c", "IOHIDSystem", "-d", "1");
        var text = await ioreg.StandardOutput.ReadToEndAsync(ct);
        await ioreg.WaitForExitAsync(ct);
        var matches = Regex.Matches(text, @"""HIDIdleTime""\s*=\s*(\d+)");
        if (ioreg.ExitCode != 0 || matches.Count == 0) throw new IOException("Cannot determine HIDIdleTime.");
        double seconds = matches.Min(m => ulong.Parse(m.Groups[1].Value) / 1e9);
        if (!quiet || seconds <= 60) Log($"{step}, HIDIdleTime={seconds:F2}s");
        if (seconds <= 60) throw new IOException("HIDIdleTime must exceed 60s; stopped.");
    }

    private async Task<string> Command(Process guardian, string command, CancellationToken ct)
    {
        await guardian.StandardInput.WriteLineAsync(command);
        // Finish the transaction even if the probe is interrupted so cleanup receives its own reply.
        string reply = await guardian.StandardOutput.ReadLineAsync() ?? throw new IOException("Pasteboard guardian exited.");
        Log(reply);
        if (!reply.StartsWith("OK ", StringComparison.Ordinal)) throw new IOException(reply);
        ct.ThrowIfCancellationRequested();
        return reply;
    }

    internal async Task Run(CancellationToken ct)
    {
        await Idle("1 handshake", ct);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD")))
            throw new IOException("ORCHARDSCREEN_PASSWORD is missing.");
        session.ClipboardHeader += (outgoing, header) =>
            Log($"{(outgoing ? "C→S" : "S→C")} {Convert.ToHexString(header.Span)}");
        using var steps = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The reader must remain available to deliver the very format reply that labels a cmd=2.
        var checks = new List<Task>();
        session.MiscStatusReceived += cmd =>
        {
            var at = clock.Elapsed;
            commands.Enqueue((cmd, at));
            Log($"cmd={cmd}");
            if (cmd == 2 && currentWrite is { } marker) checks.Add(CheckChange(marker, at));
        };
        session.UnsolicitedClipboardReceived += m => Log($"unsolicited flags={m.Flags} id={m.RequestId} items={m.Items.Count}");
        session.Log += msg => { if (msg.StartsWith("Rekey generation=")) Log(msg); };
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameUpdated += f => { if (f.Framebuffer.IsComplete && frame.TrySetResult()) Log("first complete frame"); };

        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        await session.ConnectAsync(_ => ValueTask.FromResult(Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD")), handshake.Token);

        using var reading = new CancellationTokenSource();

        async Task CheckChange(ClipboardWriteMarker marker, TimeSpan at)
        {
            try { await InspectFormats(marker, at, steps.Token); }
            catch (OperationCanceledException) when (steps.IsCancellationRequested) { }
            catch { await steps.CancelAsync(); throw; }
        }
        async Task Read()
        {
            try { while (true) await session.ReadMessageAsync(reading.Token); }
            finally { if (!reading.IsCancellationRequested) await steps.CancelAsync(); }
        }
        var reader = Read();
        try
        {
            await frame.Task.WaitAsync(TimeSpan.FromSeconds(12), steps.Token);
            await Task.Delay(4500, steps.Token);
            using var guardian = Start("/usr/bin/swift", Helper);
            try
            {
                await Idle("2 save and enable monitoring", steps.Token);
                await Command(guardian, "save", steps.Token);
                using var watch = CancellationTokenSource.CreateLinkedTokenSource(steps.Token);
                var idleWatch = WatchIdle();
                try
                {
                    await session.SetAutoPasteboardAsync(true, steps.Token);
                    await ProbeEagerText(guardian, steps.Token);
                    await ProbeImage(guardian, "first PNG", steps.Token);
                    await ProbeImage(guardian, "second PNG", steps.Token);
                    // Run the connected controls before the final disconnect.
                    await ProbeClipboard(guardian, steps.Token);
                    await Idle("settle PNG", steps.Token);
                    await DeclareImage(guardian, steps.Token);
                    var marker = new ClipboardWriteMarker();
                    var png = NewImage();
                    await Command(guardian, $"arm-image {marker.Flavor.Type} {Convert.ToBase64String(png)}", steps.Token);
                    await session.PublishClipboardAsync([new(PasteboardTypes.Png, png), marker.DataFlavor], false, steps.Token);
                    await Command(guardian, "enumerate", steps.Token);
                    await Command(guardian, $"check-marker {marker.Flavor.Type}", steps.Token);
                    await Disconnect(monitoringStopped: true);
                    Log("settled and disconnected");
                    await Idle("read settled PNG after disconnect", steps.Token);
                    await ReadFlavor(guardian, PasteboardTypes.Png, "settled", steps.Token, png, marker.Flavor.Type);
                    if (failures.Count != 0) throw new InvalidDataException(string.Join("; ", failures));
                }
                finally { await watch.CancelAsync(); await idleWatch; }

                async Task WatchIdle()
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(500, watch.Token);
                            await Idle("idle guard", watch.Token, quiet: true);
                        }
                    }
                    catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
                    catch { await steps.CancelAsync(); throw; }
                }
            }
            finally
            {
                // Disconnect before restoring so the last remote write cannot arrive after cleanup.
                try { if (!reading.IsCancellationRequested) await Disconnect(); }
                finally
                {
                    try { await Command(guardian, "restore", CancellationToken.None); }
                    finally
                    {
                        guardian.StandardInput.Close();
                        await guardian.WaitForExitAsync();
                    }
                }
            }
        }
        finally
        {
            // Also stop monitoring on exits before starting the pasteboard guardian.
            if (!reading.IsCancellationRequested) await Disconnect();
        }

        async Task Disconnect(bool monitoringStopped = false)
        {
            try
            {
                if (!monitoringStopped && !reader.IsCompleted)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await session.SetAutoPasteboardAsync(false, deadline.Token);
                }
            }
            finally
            {
                await reading.CancelAsync();
                try { await reader; }
                catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
                finally
                {
                    await session.DisposeAsync();
                    await Task.WhenAll(checks);
                }
            }
        }
    }

    private Task CaptureDemand(ClipboardReply reply, CancellationToken expires)
    {
        pendingRead?.TrySetResult(reply);
        return Task.CompletedTask;
    }

    private async Task Declare(Process guardian, string type, CancellationToken ct)
    {
        await Command(guardian, $"arm {type}", ct);
        var since = clock.Elapsed;
        var marker = new ClipboardWriteMarker();
        currentWrite = marker;
        await session.DeclareClipboardAsync([new(type, []), new(PasteboardTypes.Utf8Text, []), marker.Flavor], CaptureDemand, ct);
        var enumeration = await Command(guardian, "enumerate", ct);
        if (!enumeration.Contains(type) || !enumeration.Contains(PasteboardTypes.Utf8Text) || !enumeration.Contains(marker.Flavor.Type))
            throw new InvalidDataException("Controlled declaration did not install all formats.");
        Log($"enumerated both={enumeration.Contains(type) && enumeration.Contains(PasteboardTypes.Utf8Text)} " +
            $"declaration-marker={enumeration.Contains(marker.Flavor.Type)} cmd3 since declaration={Count(3, since)}");
    }

    private async Task InspectFormats(ClipboardWriteMarker marker, TimeSpan? notifiedAt, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        uint id = checked((uint)Interlocked.Increment(ref inspectionId));
        var board = await session.RequestClipboardAsync(true, id, limit.Token);
        CheckBoard(board, true, id, markerType: ReferenceEquals(currentWrite, marker) ? marker.Flavor.Type : null);
        bool present = marker.IsIn(board);
        if (notifiedAt is { } at)
        {
            string source = !ReferenceEquals(currentWrite, marker) ? "superseded" : present ? "echo" : "Mac change";
            Log($"cmd=2 at {at.TotalSeconds:F3}s: formats id={board.RequestId} marker={present} source={source}");
        }
        else Log($"format control (no cmd=2): formats id={board.RequestId} marker={present}");
    }

    private static byte[] NewImage()
    {
        using var png = new MemoryStream();
        var pixels = new Framebuffer(4, 1);
        pixels.Paint(new(0, 0, 4, 1), Guid.NewGuid().ToByteArray(), PixelFormat.Parse(Messages.SetPixelFormat.AsSpan(4)));
        Png.Write(png, pixels);
        return png.ToArray();
    }

    private async Task<ClipboardWriteMarker> DeclareImage(Process guardian, CancellationToken ct)
    {
        var marker = new ClipboardWriteMarker();
        await Command(guardian, $"arm {marker.Flavor.Type}", ct);
        currentWrite = marker;
        await session.DeclareClipboardAsync([new(PasteboardTypes.Png, []), marker.Flavor], CaptureDemand, ct);
        string enumeration = await Command(guardian, "enumerate", ct);
        if (!enumeration.Contains(PasteboardTypes.Png) || !enumeration.Contains(marker.Flavor.Type))
            throw new InvalidDataException("Image declaration is missing its PNG or marker.");
        return marker;
    }

    private async Task ProbeImage(Process guardian, string label, CancellationToken ct)
    {
        await Idle(label + " declare", ct);
        var marker = await DeclareImage(guardian, ct);
        await Idle(label + " read", ct);
        await ReadFlavor(guardian, PasteboardTypes.Png, label, ct, NewImage(), marker.Flavor.Type);
        await Command(guardian, "check", ct);
    }

    private async Task ProbeEagerText(Process guardian, CancellationToken ct)
    {
        await Idle("eager Windows text", ct);
        var marker = new ClipboardWriteMarker();
        string text = prefix + ".eager";
        await Command(guardian, $"arm {marker.Flavor.Type} {text}", ct);
        currentWrite = marker;
        var since = clock.Elapsed;
        await session.PublishClipboardAsync([new(PasteboardTypes.Utf8Text, Encoding.UTF8.GetBytes(text)), marker.DataFlavor], true, ct);
        string installed = await Command(guardian, $"observe {marker.Flavor.Type} {text} one", ct);
        if (!installed.Contains("text=true", StringComparison.Ordinal))
            throw new IOException("Eager text did not reach the Mac pasteboard.");
        if (!installed.Contains("markerBytesMatch=true", StringComparison.Ordinal))
            failures.Add("Eager text lost its one-byte marker");
        await Task.Delay(3600, ct);
        Log($"eager text window={(clock.Elapsed - since).TotalSeconds:F3}s cmd2={Count(2, since)} cmd3={Count(3, since)}");
        if (Count(2, since) == 0) await InspectFormats(marker, null, ct);
        await Command(guardian, "check", ct);
    }

    private async Task ProbeClipboard(Process guardian, CancellationToken ct)
    {
        foreach (string mode in new[] { "silent", "empty" })
        {
            await Idle($"4 {mode} response", ct);
            string type = prefix + "." + mode;
            await Declare(guardian, type, ct);
            await ReadFlavor(guardian, type, mode, ct);
        }

        await Idle("5 local write and fetch", ct);
        string local = prefix + ".local";
        // This controlled Mac write already requests formats below. Use that reply to label its cmd=2.
        var replaced = currentWrite;
        currentWrite = null;
        var start = clock.Elapsed;
        await Command(guardian, $"write {local} {Marker}", ct);
        await WaitCommand(2, start, ct);
        await Command(guardian, "check", ct);
        foreach (bool promises in new[] { true, false })
        {
            uint id = promises ? 37u : 0u;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            var board = await session.RequestClipboardAsync(promises, id, limit.Token);
            CheckBoard(board, promises, id, local, Marker);
            if (promises && replaced != null)
            {
                bool present = replaced.IsIn(board);
                if (present) throw new InvalidDataException("Local write unexpectedly retained the previous write marker.");
                Log($"local write cmd=2: formats id={board.RequestId} marker={present} source={(present ? "echo" : "Mac change")}");
            }
            var flavors = board.Items.SelectMany(item => item).ToArray();
            Log($"reply flags={board.Flags} id={board.RequestId} items={board.Items.Count} flavors={flavors.Length} " +
                $"custom={flavors.Any(f => f.Type == local)} utf8={flavors.Any(f => f.Type == PasteboardTypes.Utf8Text)} " +
                $"all-zero={flavors.All(f => f.Data.Length == 0)} " +
                $"custom-marker={flavors.Any(f => f.Type == local && f.Data.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Marker)))}");
            await Command(guardian, "check", ct);
        }
    }

    internal static void CheckBoard(ClipboardMessage board, bool formats, uint id, string? custom = null, string? text = null, string? markerType = null)
    {
        if (board.Flags != (formats ? 1 : 0) || board.RequestId != id || board.Items.Count != 1)
            throw new InvalidDataException($"Unexpected controlled clipboard header or item count (ID={board.RequestId}).");
        var item = board.Items[0];
        if (formats && item.Any(f => f.Data.Length != 0))
            throw new InvalidDataException("Formats reply contains payload data.");
        if (markerType != null && !item.Any(f => f.Type == markerType))
            throw new InvalidDataException("Controlled formats reply lost the current write marker.");
        if (custom == null) return;
        var expected = Encoding.UTF8.GetBytes(text!);
        foreach (string type in new[] { custom, PasteboardTypes.Utf8Text })
        {
            var flavor = item.SingleOrDefault(f => f.Type == type);
            if (flavor == null || (!formats && !flavor.Data.AsSpan().SequenceEqual(expected)))
                throw new InvalidDataException($"Controlled clipboard reply has missing or incorrect {type}.");
        }
    }

    internal static bool ControlLatencyMatches(string mode, string result)
    {
        var match = Regex.Match(result, @" latency=(\d+(?:\.\d+)?)ms$");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var ms)) return false;
        return mode switch { "silent" => ms >= 40_000, "empty" => ms <= 1_000, _ => true };
    }

    private int Count(ushort cmd, TimeSpan since) => commands.Count(e => e.Cmd == cmd && e.At >= since);

    private async Task WaitCommand(ushort cmd, TimeSpan since, CancellationToken ct)
    {
        while (Count(cmd, since) == 0)
        {
            if ((clock.Elapsed - since).TotalSeconds >= 6) throw new TimeoutException($"No cmd={cmd} within 6s.");
            await Task.Delay(10, ct);
        }
        Log($"cmd={cmd} observed {(commands.First(e => e.Cmd == cmd && e.At >= since).At - since).TotalMilliseconds:F1}ms after start");
    }

    private async Task ReadFlavor(Process guardian, string type, string mode, CancellationToken ct,
        byte[]? image = null, string? imageMarker = null)
    {
        var start = clock.Elapsed;
        var demand = new TaskCompletionSource<ClipboardReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRead = demand;
        using var helper = image == null ? Start("/usr/bin/swift", Helper, "read", type, Marker)
            : Start("/usr/bin/swift", Helper, "read-base64", type, Convert.ToBase64String(image), imageMarker!);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var completed = helper.StandardOutput.ReadToEndAsync(limit.Token);
        try
        {
            if (mode != "settled")
            {
                await Task.WhenAny(completed, demand.Task).WaitAsync(limit.Token);
                if (demand.Task.IsCompletedSuccessfully && mode != "silent")
                {
                    await Command(guardian, "check", limit.Token);
                    await demand.Task.Result(image == null ? [] : [new(type, image)], limit.Token);
                }
            }
            string result = (await completed).Trim();
            await helper.WaitForExitAsync(limit.Token);
            if (helper.ExitCode != 0) throw new IOException("Pasteboard read helper failed.");
            int requests = Count(3, start);
            Log($"{mode} read: {result} cmd3={requests}");
            bool correct = image != null ? result.Contains("marker=true", StringComparison.Ordinal)
                : result.StartsWith("nil ", StringComparison.Ordinal);
            if (!correct || !ControlLatencyMatches(mode, result) || requests != (mode == "settled" ? 0 : 1))
                failures.Add($"{mode} read: {result}, expected {(image == null ? "nil" : $"{image.Length} fresh PNG bytes")}, cmd3={requests}");
        }
        finally
        {
            pendingRead = null;
            if (!helper.HasExited) helper.Kill(entireProcessTree: true);
            await helper.WaitForExitAsync();
        }
    }
}
