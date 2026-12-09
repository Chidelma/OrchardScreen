using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class Program
{
    private const string Usage = "orchardscreen-cli <host> [--port 5900] --user <name> [--size WIDTHxHEIGHT[@2]] [--out out/frame.png] [--trace] [--challenge-only | --probe-input | --probe-pointer-map X,Y/X,Y... [--probe-media <seconds> [--pointer-rate HZ:COUNT]] | --probe-promise | --probe-drop <file-or-directory> [<path> ...] --drop-at X,Y [--enter-at X,Y] [--pointer 0x05|0x10] | --probe-media <seconds> [--local <ip>] [--dump out/video | --retry-media [cycles]] [--select-display SECONDS:all|ID,...] [--virtual-displays 0|1] | --watch <seconds> [--push] [--encodings 1,6,0] [--rgb565] [--full]] [--resize LOGICAL_WIDTHxHEIGHT[@2] [--rotations 0|7] [--reuse-offer]]";

    private sealed record Arguments(ConnectionOptions Connection, string Output, bool ChallengeOnly, bool ProbeInput, bool ProbePromise, int Watch,
        int ProbeMedia, string? Dump, Experiment Experiment, Messages.Mode? Resize, DropProbe? Drop, int RetryCycles, IReadOnlyList<MediaProbe.Selection> Selections, IReadOnlyList<(int X, int Y)>? PointerMap, (int Hz, int Count)? PointerRate)
    {
        internal static Arguments Parse(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith('-')) throw new ArgumentException(Usage);
            int port = 5900, watch = 0, probeMedia = 0;
            Messages.Mode initial = new(1920, 1080, 1920, 1080);
            Messages.Mode? resize = null;
            uint rotations = 0;
            bool reuseOffer = false, promise = false;
            int retryCycles = 0, virtualDisplays = 1;
            List<MediaProbe.Selection> selections = [];
            List<(int X, int Y)>? pointerMap = null;
            (int Hz, int Count)? pointerRate = null;
            System.Net.IPAddress? local = null;
            string? dump = null;
            string? user = null;
            List<string> dropPaths = [];
            bool? encryptedPointer = null;
            (int X, int Y)? dropAt = null, enterAt = null;
            string output = "out/frame.png";
            bool trace = false, challengeOnly = false, probeInput = false, push = false, rgb565 = false, full = false;
            int[]? encodings = null;
            for (int i = 1; i < args.Length; i++)
            {
                string option = args[i];
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {option}.");
                switch (option)
                {
                    case "--probe-promise": promise = true; break;
                    case "--probe-input": probeInput = true; break;
                    case "--pointer-rate":
                        pointerRate = Value().Split(':') is [var hz, var n] && int.TryParse(hz, out var h) && h > 0 && int.TryParse(n, out var c) && c > 0
                            ? (h, c) : throw new ArgumentException("Expected --pointer-rate HZ:COUNT.");
                        break;
                    case "--probe-pointer-map":
                        pointerMap = [.. Value().Split('/').Select(point => ParsePoint(point, option))];
                        break;
                    case "--probe-drop":
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                            throw new ArgumentException("--probe-drop requires a local file or directory.");
                        do { dropPaths.Add(args[++i]); }
                        while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal));
                        break;
                    case "--pointer":
                        encryptedPointer = Value() switch
                        {
                            "0x05" => false,
                            "0x10" => true,
                            _ => throw new ArgumentException("Expected --pointer 0x05 or 0x10.")
                        };
                        break;
                    case "--drop-at": dropAt = ParsePoint(Value(), option); break;
                    case "--enter-at": enterAt = ParsePoint(Value(), option); break;
                    case "--trace": trace = true; break;
                    case "--push": push = true; break;
                    case "--rgb565": rgb565 = true; break;
                    case "--full": full = true; break;
                    case "--encodings":
                        try { encodings = Value().Split(',').Select(e => e.StartsWith("0x") ? Convert.ToInt32(e, 16) : int.Parse(e)).ToArray(); }
                        catch (FormatException) { throw new ArgumentException("Expected --encodings as comma-separated numbers, 0x for hex."); }
                        break;
                    case "--watch":
                        if (!int.TryParse(Value(), out watch) || watch < 1) throw new ArgumentException("Watch seconds must be positive.");
                        break;
                    case "--challenge-only": challengeOnly = true; break;
                    case "--probe-media":
                        if (!int.TryParse(Value(), out probeMedia) || probeMedia < 1) throw new ArgumentException("Probe seconds must be positive.");
                        break;
                    case "--local":
                        if (!System.Net.IPAddress.TryParse(Value(), out local)) throw new ArgumentException("Expected --local as an IP address.");
                        break;
                    case "--dump": dump = Value(); break;
                    case "--retry-media":
                        retryCycles = 3;
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                            (!int.TryParse(Value(), out retryCycles) || retryCycles < 1))
                            throw new ArgumentException("--retry-media cycles must be positive.");
                        break;
                    case "--select-display":
                        foreach (var step in Value().Split(','))
                            selections.Add(step.Split(':') is [var at, var target] && double.TryParse(at, out var seconds) && seconds >= 0 &&
                                (target == "all" || uint.TryParse(target, out _))
                                ? new(TimeSpan.FromSeconds(seconds), target == "all" ? null : uint.Parse(target))
                                : throw new ArgumentException("Expected --select-display SECONDS:all|ID[,...]."));
                        break;
                    case "--virtual-displays":
                        if (!int.TryParse(Value(), out virtualDisplays) || virtualDisplays is not (0 or 1))
                            throw new ArgumentException("Expected --virtual-displays 0 or 1.");
                        break;
                    case "--out": output = Value(); break;
                    case "--user": user = Value(); break;
                    case "--port":
                        if (!int.TryParse(Value(), out port) || port is < 1 or > 65535) throw new ArgumentException("Port must be in 1..65535.");
                        break;
                    case "--size":
                        initial = ParseMode(Value());
                        break;
                    case "--resize": resize = ParseMode(Value()); break;
                    case "--reuse-offer": reuseOffer = true; break;
                    case "--rotations":
                        if (!uint.TryParse(Value(), out rotations) || rotations is not (0 or 7))
                            throw new ArgumentException("Expected --rotations 0 or 7.");
                        break;
                    default: throw UnknownOption(option, Usage);
                }
            }
            if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException($"Missing --user. {Usage}");
            DropProbe? drop = null;
            if (dropPaths.Count != 0)
            {
                if (challengeOnly || probeInput || watch > 0 || probeMedia > 0 || local != null)
                    throw new ArgumentException("--probe-drop requires a full session and no other probe.");
                if (dropAt is not { } point) throw new ArgumentException("--probe-drop requires --drop-at X,Y.");
                foreach (var path in dropPaths)
                    if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"Local source not found: {path}");
                drop = new(dropPaths, enterAt ?? (Math.Max(0, point.X - 200), point.Y), point, encryptedPointer ?? true);
            }
            else if (dropAt.HasValue || enterAt.HasValue || encryptedPointer.HasValue)
                throw new ArgumentException("--drop-at, --enter-at and --pointer require --probe-drop.");
            if (promise && (challengeOnly || probeInput || drop != null || watch > 0 ||
                probeMedia > 0 || trace || local != null))
                throw new ArgumentException("--probe-promise requires a macOS loopback IP and a dedicated session.");
            if (pointerRate != null && (pointerMap is not [_] || probeMedia == 0))
                throw new ArgumentException("--pointer-rate requires --probe-media and one --probe-pointer-map start point.");
            if (pointerMap != null && (challengeOnly || probeInput || promise || dropPaths.Count != 0 || watch > 0 || resize.HasValue ||
                (probeMedia > 0 && (dump != null || retryCycles > 0 || selections.Count != 0))))
                throw new ArgumentException("--probe-pointer-map requires this Mac's IP and no other probe, or a plain --probe-media.");
            if (probeInput && challengeOnly)
                throw new ArgumentException("--probe-input requires a macOS loopback IP and a full session.");
            if (watch > 0 && (challengeOnly || probeInput))
                throw new ArgumentException("--watch requires a full session and no probe.");
            if (dump != null && probeMedia == 0) throw new ArgumentException("--dump requires --probe-media.");
            if (retryCycles > 0 && (probeMedia == 0 || dump != null || resize.HasValue))
                throw new ArgumentException("--retry-media requires --probe-media without --dump or --resize.");
            if ((selections.Count != 0 || virtualDisplays != 1) && (probeMedia == 0 || retryCycles > 0 || resize.HasValue))
                throw new ArgumentException("--select-display and --virtual-displays require --probe-media without --retry-media or --resize.");
            if (probeMedia > 0 && (challengeOnly || probeInput || watch > 0))
                throw new ArgumentException("--probe-media requires a full session and no other probe.");
            if ((push || encodings != null || full) && watch == 0) throw new ArgumentException("--push, --encodings and --full require --watch.");
            if (resize.HasValue && watch == 0 && probeMedia == 0)
                throw new ArgumentException("--resize requires --watch or --probe-media.");
            if ((rotations != 0 || reuseOffer) && !resize.HasValue)
                throw new ArgumentException("--rotations and --reuse-offer require --resize.");
            return new(new(args[0], user, port, initial.LogicalWidth, initial.LogicalHeight, trace,
                rgb565 ? PixelDepth.Bits16 : PixelDepth.Bits32, Media: probeMedia > 0,
                RenderWidth: initial.RenderWidth, RenderHeight: initial.RenderHeight, DynamicResolution: resize.HasValue, CreateDisplay: virtualDisplays != 0),
                output, challengeOnly, probeInput, promise, watch, probeMedia, dump,
                new(Poll: !push, Encodings: encodings, Full: full, Local: local, Rotations: rotations, ReuseOffer: reuseOffer), resize, drop, retryCycles, selections, pointerMap, pointerRate);
        }

        private static (int X, int Y) ParsePoint(string value, string option)
        {
            if (value.Split(',') is [var x, var y] && ushort.TryParse(x, out var px) && ushort.TryParse(y, out var py))
                return (px, py);
            throw new ArgumentException($"Expected {option} X,Y with nonnegative logical desktop coordinates.");
        }

        private static Messages.Mode ParseMode(string value)
        {
            int scale = value.EndsWith("@2", StringComparison.Ordinal) ? 2 : 1;
            var parts = (scale == 2 ? value[..^2] : value).Split('x', 'X');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
                width < 1 || height < 1 || width > 65535 / scale || height > 65535 / scale)
                throw new ArgumentException("Expected positive logical WIDTHxHEIGHT, optionally followed by @2.");
            return new(width * scale, height * scale, width, height);
        }
    }

    internal static ArgumentException UnknownOption(string option, string usage)
    {
        if (!option.StartsWith('-')) return new($"Unexpected argument. {usage}");
        int end = option.IndexOfAny(['=', ':']);
        return new($"Unknown option {(end < 0 ? option : option[..end])}. {usage}");
    }

    internal static string RequireEnvironmentPassword() =>
        Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD") is { Length: > 0 } password
            ? password : throw new IOException("Live probes require a nonempty ORCHARDSCREEN_PASSWORD.");

    internal static async ValueTask<string?> Password(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("ORCHARDSCREEN_PASSWORD") is string value) return value;
        if (Console.IsInputRedirected) throw new IOException("Password requires a terminal or ORCHARDSCREEN_PASSWORD.");
        Console.Error.Write("Password: ");
        var text = new StringBuilder();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) { await Task.Delay(40, ct); continue; }
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) return text.ToString();
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0) text.Length--;
                }
                else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
            }
        }
        finally { Console.Error.WriteLine(); }
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); Console.WriteLine(Relay.Usage); Console.WriteLine(VideoDump.Usage); Console.WriteLine(MetricsCommand.Usage); return 0; }
        try
        {
            if (args is ["relay", .. var rest]) return await Relay.Run(rest, _ => ValueTask.FromResult<string?>(RequireEnvironmentPassword()));
            if (args is ["depacketize", .. var files]) return VideoDump.Replay(files);
            if (args is ["metrics", .. var options])
            {
                MetricsCommand.Run(options, Console.Out);
                return 0;
            }
            var a = Arguments.Parse(args);
            string? livePassword = a.PointerMap != null || a.ProbeInput || a.ProbePromise || a.Drop != null || a.ProbeMedia > 0 || a.Watch > 0 || a.Resize.HasValue
                ? RequireEnvironmentPassword() : null;
            if (a.PointerMap != null || a.ProbeInput || a.ProbePromise || a.Drop != null) LiveSafety.RequireLocalMac(a.Connection.Host);
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += interrupt;
            await using var session = new RfbSession(a.Connection) { Probe = a.Experiment };
            session.Log += Console.Error.WriteLine;
            bool saved = false;
            void SaveFrame(FrameUpdate frame)
            {
                if (!frame.Framebuffer.IsComplete) return;
                var path = Path.GetFullPath(a.Output);
                Png.Save(path, frame.Framebuffer);
                Console.Error.WriteLine($"Saved {frame.Framebuffer.Width}x{frame.Framebuffer.Height} PNG to {path}");
                saved = true;
            }
            try
            {
                if (a.ProbePromise)
                {
                    await new PromiseProbe(session).Run(livePassword!, cancel.Token);
                    return 0;
                }
                await session.ConnectAsync(a.ChallengeOnly || livePassword != null ? _ => ValueTask.FromResult(livePassword) : Password, cancel.Token);
                if (a.PointerMap is { } pointerPoints && a.ProbeMedia > 0)
                {
                    await MediaProbe.Run(session, null, TimeSpan.FromSeconds(a.ProbeMedia), cancel.Token,
                        alongside: token => a.PointerRate is { } rate
                            ? PointerMapProbe.RunRate(session, rate.Hz, rate.Count, pointerPoints[0], token)
                            : PointerMapProbe.RunCombined(session, pointerPoints, token));
                }
                else if (a.PointerMap is { } points)
                {
                    await PointerMapProbe.Run(session, points, cancel.Token);
                }
                else if (a.ProbeInput)
                {
                    await InputProbe.Run(session, cancel.Token);
                }
                else if (a.Drop is { } drop)
                {
                    return await drop.Run(session, cancel.Token);
                }
                else if (a.Resize is { } size)
                {
                    await ResizeProbe.Run(session, size.RenderWidth, size.RenderHeight, size.LogicalWidth, size.LogicalHeight,
                        a.Dump, TimeSpan.FromSeconds(Math.Max(a.Watch, a.ProbeMedia)), cancel.Token);
                }
                else if (a.RetryCycles > 0)
                {
                    await MediaRetryProbe.Run(session, a.RetryCycles, TimeSpan.FromSeconds(a.ProbeMedia), cancel.Token);
                }
                else if (a.ProbeMedia > 0)
                {
                    await MediaProbe.Run(session, a.Dump, TimeSpan.FromSeconds(a.ProbeMedia), cancel.Token, a.Selections);
                }
                else if (a.Watch > 0)
                {
                    await UpdateWatch.Run(session, TimeSpan.FromSeconds(a.Watch), cancel.Token);
                }
                else
                {
                    session.FrameUpdated += SaveFrame;
                    while (!saved) await session.ReadMessageAsync(cancel.Token);
                }
                return 0;
            }
            finally
            {
                Console.CancelKeyPress -= interrupt;
                foreach (var (name, count) in session.Counts) Console.Error.WriteLine($"{name} count={count}");
            }
        }
        catch (OperationCanceledException e) { Console.Error.WriteLine(e.Message); return 2; }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidDataException or SocketException or ArgumentException
            or CryptographicException or OverflowException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
