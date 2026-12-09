using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public class LiveSafetyTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PointerMapRestoresOnlyAfterChecksAndASentMove(bool safe, bool sent)
    {
        var trace = new List<string>();
        PointerMapProbe.Point position = new(12, 34);
        var run = PointerMapProbe.WithPointerRestore(() =>
        {
            trace.Add("check");
            return safe ? Task.CompletedTask : Task.FromException(new IOException());
        }, () => { trace.Add("locate"); return position; }, original =>
        {
            trace.Add("restore");
            position = original;
        }, moved =>
        {
            position = new(56, 78);
            if (sent) moved();
            return Task.FromCanceled(new CancellationToken(true));
        });
        if (!safe)
        {
            await Assert.ThrowsAsync<IOException>(() => run);
            Assert.Equal(["check"], trace);
            return;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        if (sent)
        {
            Assert.Equal(["check", "locate", "locate", "restore", "locate"], trace);
            Assert.Equal(new(12, 34), position);
        }
        else Assert.Equal(["check", "locate"], trace);
    }

    [Theory]
    [InlineData("59999000000", 59.999, false)]
    [InlineData("60000000000", 60.0, false)]
    [InlineData("60001000000", 60.001, true)]
    public void LeastIdleDeviceMustExceedSixtySeconds(string nanoseconds, double expected, bool allowed)
    {
        double seconds = LiveSafety.ParseIdleSeconds($"packets: \"HIDIdleTime\" = 90000000000\n \"HIDIdleTime\" = {nanoseconds}");
        Assert.Equal(expected, seconds);
        if (allowed) Assert.Equal(expected, LiveSafety.RequireIdle(seconds));
        else Assert.Throws<IOException>(() => LiveSafety.RequireIdle(seconds));
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("\"HIDIdleTime\" = -1")]
    [InlineData("\"HIDIdleTime\" = 60000000001oops")]
    [InlineData("\"HIDIdleTime\" = 9999999999999999999999")]
    [InlineData("\"HIDIdleTime\" = 90000000000\n\"HIDIdleTime\" = bad")]
    public void MissingOrMalformedDeviceReadingsFailClosed(string output) =>
        Assert.Throws<IOException>(() => LiveSafety.ParseIdleSeconds(output));

    [Theory(Timeout = 15000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyTargetReceivesNoPointerDragOrKey(bool drop)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = new ProbePeer();
        await peer.Initialize(ct);
        static Task<double> Busy(CancellationToken _) => Task.FromResult(60d);
        Task probe = drop
            ? new DropProbe([peer.Root], (0, 0), (1, 1), false).Run(peer.Session, ct, new(peer.Root, Busy))
            : InputProbe.Run(peer.Session, ct, Busy);
        Assert.Equal((byte)3, (await peer.Next(ct))[0]); // Only the incremental framebuffer request.
        Assert.Contains("HIDIdleTime", (await Assert.ThrowsAsync<IOException>(() => probe)).Message);
        Assert.Equal(0, peer.Available);
    }

    [Fact]
    public async Task ProductionDropRequiresVerifiableLocalTarget()
    {
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<IOException>(() => DropSafety.Live.RequireIdleAsync("192.0.2.1", ct));
    }

    [Theory(Timeout = 15000)]
    [InlineData("outside")]
    [InlineData("prefix")]
    [InlineData("traversal")]
    [InlineData("symlink")]
    public async Task UnsafeDropReplySendsNoStartReceive(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = new ProbePeer();
        await peer.Initialize(ct);
        string directory = kind switch
        {
            "outside" => peer.WireDirectory[..peer.WireDirectory.LastIndexOf('/')] + "/Desktop",
            "prefix" => peer.WireDirectory + "2",
            "traversal" => peer.WireDirectory + "/unused/..",
            "symlink" => peer.WireDirectory + "/link",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (kind == "outside") Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(peer.Root)!, "Desktop"));
        if (kind == "prefix") Directory.CreateDirectory(peer.Root + "2");
        if (kind == "symlink")
            LinkDirectory(Path.Combine(peer.Root, "link"), Path.GetDirectoryName(peer.Root)!);
        var probe = new DropProbe([peer.Root], (0, 0), (1, 1), false).Run(peer.Session, ct, peer.Safety);
        await AnswerDrag(peer, directory, ct);
        await Assert.ThrowsAsync<IOException>(() => probe);
        Assert.Equal(0, peer.Available);
    }

    private static async Task AnswerDrag(ProbePeer peer, string directory, CancellationToken ct)
    {
        Assert.Equal((byte)3, (await peer.Next(ct))[0]);
        Assert.Equal((byte)5, (await peer.Next(ct))[0]);
        byte[] start = await peer.Next(ct);
        Assert.Equal((byte)0x20, start[0]);
        for (int i = 0; i < 12; i++) Assert.Equal((byte)5, (await peer.Next(ct))[0]);
        byte[] name = Encoding.UTF8.GetBytes(directory);
        byte[] reply = new byte[12 + name.Length];
        reply[0] = 0x1e;
        Wire.Put32(reply, 4, Wire.U32(start, 4));
        Wire.Put32(reply, 8, (uint)name.Length);
        name.CopyTo(reply, 12);
        await peer.Stream.WriteAsync(peer.Records.Encrypt(reply), ct);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedBatchCleansCompletedAndPartialCopies(bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var peer = new ProbePeer();
        await peer.Initialize(ct);
        var destination = Directory.CreateDirectory(Path.Combine(peer.Root, "target"));
        string first = Path.Combine(peer.Root, "first");
        string second = Path.Combine(peer.Root, "second");
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");
        string original = Path.Combine(destination.FullName, "first");
        File.WriteAllText(original, "keep");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var probe = new DropProbe([first, second], (0, 0), (1, 1), false).Run(peer.Session, operation.Token, peer.Safety);
        await AnswerDrag(peer, peer.WireDirectory + "/target", ct);

        async Task<uint> ReceiveFile()
        {
            var receive = await peer.Next(ct);
            Assert.Equal((ushort)2, Wire.U16(receive, 8));
            foreach (ushort command in new ushort[] { 100, 101, 102, 104 })
                Assert.Equal(command, Wire.U16(await peer.Next(ct), 8));
            return Wire.U32(receive, 10);
        }
        async Task Done(uint id, ushort error, string finalName)
        {
            byte[] name = Encoding.UTF8.GetBytes(finalName);
            byte[] reply = new byte[19 + name.Length];
            reply[0] = 0x22;
            Wire.Put32(reply, 2, (uint)reply.Length - 6);
            Wire.Put16(reply, 6, 1);
            Wire.Put16(reply, 8, 200);
            Wire.Put32(reply, 10, id);
            Wire.Put16(reply, 14, error);
            Wire.Put16(reply, 16, (ushort)name.Length);
            name.CopyTo(reply, 18);
            await peer.Stream.WriteAsync(peer.Records.Encrypt(reply), ct);
        }
        uint firstId = await ReceiveFile();
        File.Copy(first, Path.Combine(destination.FullName, "first 2"));
        await Done(firstId, 0, "first 2");
        uint secondId = await ReceiveFile();
        File.Copy(second, Path.Combine(destination.FullName, "second partial"));
        if (cancel)
        {
            await operation.CancelAsync();
            Assert.Equal(FileCopy.Stop(secondId), await peer.Next(ct));
        }
        await Done(secondId, 1, "second partial");
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        else Assert.Equal(1, await probe);
        Assert.Equal([original], Directory.GetFileSystemEntries(destination.FullName));
        Assert.Equal("keep", File.ReadAllText(original));
    }

    [Fact]
    public async Task RelativeTargetIsRejectedByBothTheWireParserAndUploadGuard()
    {
        byte[] reply = [0x1e, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 3, .. "rel"u8];
        Assert.Throws<InvalidDataException>(() => DropReply.Parse(reply));
        await using var peer = new ProbePeer();
        await Assert.ThrowsAsync<IOException>(() => peer.Safety.UploadAsync("rel", "file", false,
            _ => throw new InvalidOperationException("Upload started.")));
    }

    private static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        // Junctions exercise reparse-point containment without Windows symlink privileges.
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false };
        info.Arguments = $"/d /c mklink /j \"{link}\" \"{target}\"";
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task InRootAliasUsesTheVerifiedDirectoryForUploadAndCleanup()
    {
        await using var peer = new ProbePeer();
        var destination = Directory.CreateDirectory(Path.Combine(peer.Root, "target"));
        string alias = Path.Combine(peer.Root, "alias");
        LinkDirectory(alias, destination.FullName);
        await peer.Safety.UploadAsync(peer.WireDirectory + "/alias", "file", false, verified =>
        {
            Assert.Equal(peer.WireDirectory + "/target", verified);
            Directory.Delete(alias);
            File.WriteAllText(Path.Combine(destination.FullName, "file"), "created");
            return Task.FromResult(new UploadResult(UploadStatus.Success));
        });
        Assert.Empty(destination.GetFileSystemInfos());
    }

    [Theory]
    [InlineData(UploadStatus.Success, "renamed")]
    [InlineData(UploadStatus.MacError, "partial")]
    [InlineData(UploadStatus.Cancelled, null)]
    public async Task CleanupRemovesOnlyThisUploadsTopLevelItem(UploadStatus status, string? finalName)
    {
        await using var peer = new ProbePeer();
        var dest = Directory.CreateDirectory(Path.Combine(peer.Root, "child"));
        string keep = Path.Combine(dest.FullName, "keep");
        File.WriteAllText(keep, "original");
        string created = Path.Combine(dest.FullName, finalName ?? "file");
        var result = await peer.Safety.UploadAsync(peer.WireDirectory + "/child", finalName == null ? "file" : "keep", true, _ =>
        {
            Directory.CreateDirectory(created);
            File.WriteAllText(Path.Combine(created, "data"), "partial or complete");
            return Task.FromResult(new UploadResult(status, finalName));
        });
        Assert.Equal(status, result.Status);
        Assert.Equal([keep], Directory.GetFileSystemEntries(dest.FullName));
        Assert.Equal("original", File.ReadAllText(keep));
    }

    [Fact]
    public async Task UnwindingUploadRemovesPartialFileAndPreservesPreexistingNames()
    {
        await using var peer = new ProbePeer();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.Safety.UploadAsync(peer.WireDirectory, "part", false, _ =>
        {
            File.WriteAllText(Path.Combine(peer.Root, "part"), "partial");
            throw new OperationCanceledException();
        }));
        Assert.Empty(Directory.EnumerateFileSystemEntries(peer.Root));
        File.WriteAllText(Path.Combine(peer.Root, "old"), "original");
        await peer.Safety.UploadAsync(peer.WireDirectory, "file", false, _ => Task.FromResult(new UploadResult(UploadStatus.MacError, "old")));
        await Assert.ThrowsAsync<IOException>(() => peer.Safety.UploadAsync(peer.WireDirectory, "file", false,
            _ => Task.FromResult(new UploadResult(UploadStatus.Success, "../old"))));
        Assert.Equal("original", File.ReadAllText(Path.Combine(peer.Root, "old")));
        // A file upload must never recursively delete a same-named directory created concurrently.
        string foreignDir = Path.Combine(peer.Root, "foreign");
        await Assert.ThrowsAsync<IOException>(() => peer.Safety.UploadAsync(peer.WireDirectory, "foreign", false, _ =>
        {
            Directory.CreateDirectory(foreignDir);
            return Task.FromResult(new UploadResult(UploadStatus.Cancelled));
        }));
        Assert.True(Directory.Exists(foreignDir));
    }

    [Theory]
    [InlineData("watch", "1")]
    [InlineData("media", "1")]
    [InlineData("media-retry", "1")]
    [InlineData("resize", "2x2", "1")]
    [InlineData("input")]
    [InlineData("pointer-map", "1,1")]
    [InlineData("drop")]
    [InlineData("promise")]
    [InlineData("relay")]
    public async Task LiveCommandsRejectMissingAndEmptyEnvironmentPasswordsBeforeNetwork(string command, params string[] positional)
    {
        // Reserve a loopback port without listening. Even a broken gate cannot contact a live service.
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)reserved.LocalEndPoint!;
        string[] args = [command, "127.0.0.1", ..positional, "--port", endpoint.Port.ToString(), "--user", "fixture"];
        if (command == "drop") args = [..args, typeof(Program).Assembly.Location, "--drop-at", "1,1"];
        if (command == "relay") args = [command, "--listen", endpoint.ToString(), "--upstream", endpoint.ToString(), "--capture", "capture", "--user", "fixture"];
        foreach (string? password in new string?[] { null, "" })
        {
            var result = await CliProcess.Run(args, password);
            Assert.Equal(1, result.Code);
            Assert.Contains("nonempty ORCHARDSCREEN_PASSWORD", result.Error);
            Assert.DoesNotContain("Password:", result.Error);
        }
    }

    [Fact]
    public async Task NonemptyPasswordPassesTheGateWithoutAppearingInDiagnostics()
    {
        var result = await CliProcess.Run(["input", "192.0.2.1", "--user", "fixture"], "test-only-marker");
        Assert.Contains("IP of this Mac", result.Error);
        Assert.DoesNotContain("test-only-marker", result.Output + result.Error);
    }

    [Theory]
    [InlineData("--password=fixture-marker", "Unknown option --password.")]
    [InlineData("--password:fixture-marker", "Unknown option --password.")]
    [InlineData("fixture-marker", "Unexpected argument.")]
    [InlineData("--password=fixture-marker", "Unknown option --password.", true)]
    public async Task UnknownOptionHidesItsValue(string option, string expected, bool root = false)
    {
        var result = await CliProcess.Run(root ? [option] : ["frame", "localhost", "--user", "x", option]);
        Assert.Equal(1, result.Code);
        Assert.Contains(expected, result.Error);
        Assert.DoesNotContain("fixture-marker", result.Output + result.Error);
    }

    [Theory]
    [InlineData("metrics", "--password=fixture-marker")]
    [InlineData("drop", "127.0.0.1", "--user", "x", "--drop-at", "1,1", "--password:fixture-marker")]
    [InlineData("metrics", "-2fa=fixture-marker")]
    [InlineData("drop", "127.0.0.1", ".", "--user", "x", "--drop-at", "1,1", "--trace=fixture-marker")]
    public async Task PathArgumentsCannotConsumeAnUnknownOption(params string[] args)
    {
        var result = await CliProcess.Run(args);
        Assert.Equal(1, result.Code);
        Assert.Contains("Unknown option -", result.Error);
        Assert.DoesNotContain("fixture-marker", result.Output + result.Error);
    }

    [Theory]
    [InlineData("is given more than once", "drop", "127.0.0.1", ".", "--user", "x", "--drop-at", "10,10", "--drop-at")]
    [InlineData("is given more than once", "resize", "127.0.0.1", "2x2", "1", "--user", "x", "--media", "--media")]
    [InlineData("Unknown option -host.", "frame", "-host=127.0.0.1")]
    public async Task SwitchesMustBeWholeKnownOptionsGivenOnce(string expected, params string[] args)
    {
        var result = await CliProcess.Run(args);
        Assert.Equal(1, result.Code);
        Assert.Contains(expected, result.Error);
        Assert.DoesNotContain("ORCHARDSCREEN_PASSWORD", result.Error);
    }

    [Fact]
    public async Task ResponseFilesAreNotExpanded()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "--help");
            var result = await CliProcess.Run(["@" + file]);
            Assert.Equal(1, result.Code);
            Assert.Contains("Unexpected argument.", result.Error);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("pointer-map", "--rate requires", "1,1", "--rate", "10:1")]
    [InlineData("pointer-map", "--rate requires", "1,1/2,2", "--media", "1", "--rate", "10:1")]
    [InlineData("pointer-map", "require --media", "1,1", "--virtual-displays", "1")]
    [InlineData("pointer-map", "require --media", "1,1", "--local", "127.0.0.1")]
    [InlineData("resize", "require --media", "2x2", "1", "--dump", ".")]
    [InlineData("resize", "require --media", "2x2", "1", "--local", "127.0.0.1")]
    [InlineData("drop", "--drop-at", ".")]
    public async Task InvalidCombinationsFailDuringParsing(string command, string expected, params string[] options)
    {
        var result = await CliProcess.Run([command, "127.0.0.1", ..options, "--user", "fixture"]);
        Assert.Equal(1, result.Code);
        Assert.Contains(expected, result.Error);
        Assert.Contains("--help", result.Error);
        Assert.DoesNotContain("ORCHARDSCREEN_PASSWORD", result.Error);
    }

    [Theory]
    [InlineData("./capture.jsonl")]
    [InlineData("CAPTURE.jsonl")]
    public async Task RelayRejectsAliasedKeyLogBeforeOpeningEitherFile(string keyLog)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Relay.Run(
            new(IPAddress.Loopback, 5901), new(IPAddress.Loopback, 5900), "fixture", "capture.jsonl", keyLog,
            () => throw new InvalidOperationException("Already requested credentials."), TestContext.Current.CancellationToken));
        Assert.Contains("--media-keys", error.Message);
    }
}

[CollectionDefinition(DisableParallelization = true)]
public sealed class PasswordEnvironmentCollection;

[Collection(typeof(PasswordEnvironmentCollection))]
public class HelperEnvironmentTests
{
    [Fact]
    public async Task ChildProcessCannotAccessTheParentProbePassword()
    {
        const string key = "ORCHARDSCREEN_PASSWORD";
        string? original = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "offline-fixture");
            using var child = LiveSafety.StartSanitizedProcess("dotnet", "--version");
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, child.ExitCode);
            Assert.False(child.StartInfo.Environment.ContainsKey(key));
        }
        finally { Environment.SetEnvironmentVariable(key, original); }
    }
}

internal static class CliProcess
{
    internal static async Task<(int Code, string Output, string Error)> Run(string[] args, string? password = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false
        };
        if (password == null) info.Environment.Remove("ORCHARDSCREEN_PASSWORD");
        else info.Environment["ORCHARDSCREEN_PASSWORD"] = password;
        info.ArgumentList.Add(typeof(OrchardScreen.Cli.Program).Assembly.Location);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }
}
