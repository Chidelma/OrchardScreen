using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OrchardScreen.Client;
using OrchardScreen.Client.Discovery;

namespace OrchardScreen.Cli;

internal static class Program
{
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

    private static Func<ArgumentResult, T> Parse<T>(Func<string, T> convert) => result =>
    {
        try { return convert(result.Tokens.Single().Value); }
        catch (Exception e) when (e is ArgumentException or OverflowException or FormatException)
        {
            result.AddError(e.Message);
            return default!;
        }
    };

    private static int Positive(string value, string message) => int.TryParse(value, out int n) && n > 0
        ? n : throw new ArgumentException(message);

    private static Messages.Mode ParseMode(string value)
    {
        int scale = value.EndsWith("@2", StringComparison.Ordinal) ? 2 : 1;
        var parts = (scale == 2 ? value[..^2] : value).Split('x', 'X');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int width) || !int.TryParse(parts[1], out int height) ||
            width < 1 || height < 1 || width > 65535 / scale || height > 65535 / scale)
            throw new ArgumentException("Expected positive logical WIDTHxHEIGHT, optionally followed by @2.");
        return new(width * scale, height * scale, width, height);
    }

    private static (int X, int Y) ParsePoint(string value, string name) =>
        value.Split(',') is [var x, var y] && ushort.TryParse(x, out var px) && ushort.TryParse(y, out var py)
            ? (px, py) : throw new ArgumentException($"Expected {name} X,Y with nonnegative logical desktop coordinates.");

    private static MediaProbe.Selection ParseSelection(string step) =>
        step.Split(':') is [var at, var target] && double.TryParse(at, out var seconds) && seconds >= 0 &&
        (target == "all" || uint.TryParse(target, out _))
            ? new(TimeSpan.FromSeconds(seconds), target == "all" ? null : uint.Parse(target))
            : throw new ArgumentException("Expected --select-display SECONDS:all|ID[,...].");

    private static int[] ParseEncodings(string value)
    {
        try { return value.Split(',').Select(e => e.StartsWith("0x") ? Convert.ToInt32(e, 16) : int.Parse(e)).ToArray(); }
        catch (FormatException) { throw new ArgumentException("Expected --encodings as comma-separated numbers, 0x for hex."); }
    }

    private static RootCommand BuildCommand()
    {
        var host = new Argument<string>("host");
        var user = new Option<string>("--user") { Required = true, HelpName = "name",
            CustomParser = Parse(s => !string.IsNullOrWhiteSpace(s) ? s : throw new ArgumentException("Missing --user.")) };
        var port = new Option<int>("--port") { HelpName = "1..65535", DefaultValueFactory = _ => 5900,
            CustomParser = Parse(s => int.TryParse(s, out int n) && n is >= 1 and <= 65535 ? n : throw new ArgumentException("Port must be in 1..65535.")) };
        var size = new Option<Messages.Mode?>("--size") { HelpName = "WIDTHxHEIGHT[@2]", Description = "Initial desktop size (default 1920x1080).", CustomParser = Parse<Messages.Mode?>(s => ParseMode(s)) };
        var trace = new Option<bool>("--trace") { Arity = ArgumentArity.Zero, Description = "Trace protocol messages." };
        var rgb565 = new Option<bool>("--rgb565") { Arity = ArgumentArity.Zero, Description = "Request 16-bit framebuffer updates." };

        var output = new Option<string>("--out") { HelpName = "path", DefaultValueFactory = _ => "out/frame.png" };
        var frame = new Command("frame", "Save the first complete framebuffer update as a PNG.")
            { host, output };
        var challenge = new Command("challenge", "Stop after the SRP challenge.")
            { host };

        var watchSeconds = new Argument<TimeSpan>("seconds") { CustomParser = Parse(s => TimeSpan.FromSeconds(Positive(s, "Watch seconds must be positive."))) };
        var duration = Parse(s => TimeSpan.FromSeconds(Positive(s, "Probe seconds must be positive.")));
        var seconds = new Argument<TimeSpan>("seconds") { CustomParser = duration };
        var push = new Option<bool>("--push") { Arity = ArgumentArity.Zero, Description = "Wait for server-pushed updates." };
        var encodings = new Option<int[]>("--encodings") { Arity = ArgumentArity.ExactlyOne, HelpName = "1,6,0x…", CustomParser = Parse(ParseEncodings) };
        var full = new Option<bool>("--full") { Arity = ArgumentArity.Zero, Description = "Request full framebuffer updates." };
        var watch = new Command("watch", "Watch framebuffer updates for the given duration.")
            { host, watchSeconds, push, encodings, full };

        var local = new Option<IPAddress>("--local") { HelpName = "ip", Description = "Bind the connection to this local address.",
            CustomParser = Parse(s => IPAddress.TryParse(s, out var ip) ? ip : throw new ArgumentException("Expected --local as an IP address.")) };
        var dump = new Option<string>("--dump") { HelpName = "dir", Description = "Write captured media to this directory." };
        var selections = new Option<MediaProbe.Selection[]>("--select-display") { HelpName = "SECONDS:all|ID[,…]",
            Description = "Switch displays at the specified times.",
            CustomParser = r => {
                try { return r.Tokens.Single().Value.Split(',').Select(ParseSelection).ToArray(); }
                catch (Exception e) when (e is ArgumentException or OverflowException) { r.AddError(e.Message); return []; }
            } };
        var displays = new Option<int>("--virtual-displays") { HelpName = "0|1", DefaultValueFactory = _ => 1,
            Description = "Create a virtual display (1) or use the existing display (0).",
            CustomParser = Parse(s => int.TryParse(s, out int n) && n is 0 or 1 ? n : throw new ArgumentException("Expected --virtual-displays 0 or 1.")) };
        var media = new Command("media", "Receive media and optionally capture it or switch displays.")
            { host, seconds, local, dump, selections, displays };

        var cycles = new Option<int>("--cycles") { DefaultValueFactory = _ => 3, CustomParser = Parse(s => Positive(s, "--cycles must be positive.")) };
        var retry = new Command("media-retry", "Repeat media negotiation on one connection.")
            { host, seconds, cycles, local };

        var newSize = new Argument<Messages.Mode>("WIDTHxHEIGHT[@2]") { CustomParser = Parse(ParseMode) };
        var withMedia = new Option<bool>("--media") { Arity = ArgumentArity.Zero, Description = "Resize during an HEVC media session instead of framebuffer updates." };
        var rotations = new Option<uint>("--rotations") { HelpName = "0|7",
            CustomParser = Parse(s => uint.TryParse(s, out uint n) && n is 0 or 7 ? n : throw new ArgumentException("Expected --rotations 0 or 7.")) };
        var reuse = new Option<bool>("--reuse-offer") { Arity = ArgumentArity.Zero };
        var resize = new Command("resize", "Resize the desktop and observe framebuffer or media updates.")
            { host, newSize, seconds, withMedia, dump, local, rotations, reuse };
        resize.Validators.Add(r => {
            if (r.GetResult(withMedia) is null && (r.GetResult(dump) != null || r.GetResult(local) != null))
                r.AddError("--dump and --local require --media.");
        });

        var input = new Command("input", "Probe input on this Mac.")
            { host };
        var points = new Argument<(int X, int Y)[]>("X,Y/X,Y…") { Arity = ArgumentArity.ExactlyOne,
            CustomParser = Parse(s => s.Split('/').Select(p => ParsePoint(p, "point")).ToArray()) };
        var mediaSeconds = new Option<TimeSpan>("--media") { HelpName = "seconds", Description = "Run the map alongside a media probe of this length.", CustomParser = duration };
        var rate = new Option<(int Hz, int Count)?>("--rate") { HelpName = "HZ:COUNT", Description = "Send COUNT pointer events at HZ from the single point.",
            CustomParser = Parse<(int, int)?>(s => s.Split(':') is [var hz, var n] && int.TryParse(hz, out int h) &&
                h > 0 && int.TryParse(n, out int c) && c > 0 ? (h, c) : throw new ArgumentException("Expected --rate HZ:COUNT.")) };
        var pointerMap = new Command("pointer-map", "Probe pointer coordinates on this Mac.")
            { host, points, mediaSeconds, rate, displays, local };
        pointerMap.Validators.Add(r => {
            bool hasMedia = r.GetResult(mediaSeconds) != null;
            if (r.GetResult(rate) != null && (!hasMedia || r.GetResult(points)?.Tokens is not [var point] || point.Value.Contains('/')))
                r.AddError("--rate requires --media and exactly one point.");
            if (!hasMedia && (r.GetResult(local) != null || r.GetResult(displays) is { Implicit: false }))
                r.AddError("--virtual-displays and --local require --media.");
        });

        var paths = new Argument<string[]>("path") { Arity = ArgumentArity.OneOrMore, Description = "One or more local files or directories." };
        paths.Validators.Add(r => {
            foreach (var t in r.Tokens)
                if (!File.Exists(t.Value) && !Directory.Exists(t.Value)) r.AddError($"Local source not found: {t.Value}");
        });
        var dropAt = new Option<(int X, int Y)>("--drop-at") { Required = true, HelpName = "X,Y", CustomParser = Parse(s => ParsePoint(s, "--drop-at")) };
        var enterAt = new Option<(int X, int Y)?>("--enter-at") { HelpName = "X,Y", Description = "Where the drag enters (default: 200 left of --drop-at).", CustomParser = Parse<(int, int)?>(s => ParsePoint(s, "--enter-at")) };
        var pointer = new Option<string>("--pointer") { HelpName = "0x05|0x10", DefaultValueFactory = _ => "0x10", Description = "Pointer message: 0x05 plain or 0x10 encrypted.",
            CustomParser = Parse(s => s is "0x05" or "0x10" ? s : throw new ArgumentException("Expected --pointer 0x05 or 0x10.")) };
        var drop = new Command("drop", "Probe dropping local files or directories onto this Mac.")
            { host, paths, dropAt, enterAt, pointer };
        var promise = new Command("promise", "Probe promised pasteboard data on this Mac.")
            { host };
        foreach (var cmd in new[] { frame, challenge, watch, media, retry, resize, input, pointerMap, drop, promise })
        {
            cmd.Add(user);
            cmd.Add(port);
            cmd.Add(size);
            if (cmd != promise) cmd.Add(trace);
            cmd.Add(rgb565);
        }

        async Task<int> Session(ParseResult r, CancellationToken ct, Func<RfbSession, Task<int>>? run = null)
        {
            var cmd = r.CommandResult.Command;
            string? password = cmd == frame || cmd == challenge ? null : RequireEnvironmentPassword();
            string address = r.GetRequiredValue(host);
            if (cmd == input || cmd == pointerMap || cmd == drop || cmd == promise) LiveSafety.RequireLocalMac(address);
            var initial = r.GetValue(size) ?? new Messages.Mode(1920, 1080, 1920, 1080);
            var connection = new ConnectionOptions(address, r.GetRequiredValue(user), r.GetValue(port), initial.LogicalWidth, initial.LogicalHeight,
                r.GetValue(trace), r.GetValue(rgb565) ? PixelDepth.Bits16 : PixelDepth.Bits32,
                Media: cmd == media || cmd == retry || r.GetValue(withMedia) || r.GetResult(mediaSeconds) != null,
                RenderWidth: initial.RenderWidth, RenderHeight: initial.RenderHeight, DynamicResolution: cmd == resize,
                CreateDisplay: r.GetResult(displays) == null || r.GetValue(displays) == 1);
            var experiment = new Experiment(Poll: !r.GetValue(push), Encodings: r.GetResult(encodings)?.GetValueOrDefault<int[]>(),
                Full: r.GetValue(full), Local: r.GetValue(local), Rotations: r.GetValue(rotations), ReuseOffer: r.GetValue(reuse));
            await using var session = new RfbSession(connection) { Probe = experiment };
            session.Log += Console.Error.WriteLine;
            try
            {
                if (cmd == promise) { await new PromiseProbe(session).Run(password!, ct); return 0; }
                await session.ConnectAsync(cmd == frame ? Password : _ => ValueTask.FromResult(password), ct);
                return run == null ? 0 : await run(session);
            }
            finally { foreach (var (name, count) in session.Counts) Console.Error.WriteLine($"{name} count={count}"); }
        }

        frame.SetAction((r, ct) => Session(r, ct, s => Done(SaveFrame(s, r.GetRequiredValue(output), ct))));
        challenge.SetAction((r, ct) => Session(r, ct));
        watch.SetAction((r, ct) => Session(r, ct, s => Done(UpdateWatch.Run(s, r.GetValue(watchSeconds), ct))));
        media.SetAction((r, ct) => Session(r, ct, s => Done(MediaProbe.Run(s, r.GetValue(dump), r.GetValue(seconds), ct, r.GetValue(selections)))));
        retry.SetAction((r, ct) => Session(r, ct, s => Done(MediaRetryProbe.Run(s, r.GetValue(cycles), r.GetValue(seconds), ct))));
        resize.SetAction((r, ct) => Session(r, ct, s => {
            var mode = r.GetValue(newSize);
            return Done(ResizeProbe.Run(s, mode.RenderWidth, mode.RenderHeight, mode.LogicalWidth, mode.LogicalHeight,
                r.GetValue(dump), r.GetValue(seconds), ct));
        }));
        input.SetAction((r, ct) => Session(r, ct, s => Done(InputProbe.Run(s, ct))));
        pointerMap.SetAction((r, ct) => Session(r, ct, s => {
            var coords = r.GetRequiredValue(points);
            if (r.GetResult(mediaSeconds) == null) return Done(PointerMapProbe.Run(s, coords, ct));
            return Done(MediaProbe.Run(s, null, r.GetValue(mediaSeconds), ct,
                alongside: token => r.GetValue(rate) is { } hz ? PointerMapProbe.RunRate(s, hz.Hz, hz.Count, coords[0], token)
                    : PointerMapProbe.RunCombined(s, coords, token)));
        }));
        drop.SetAction((r, ct) => Session(r, ct, s => {
            var point = r.GetValue(dropAt);
            var enter = r.GetValue(enterAt) ?? (Math.Max(0, point.X - 200), point.Y);
            return new DropProbe(r.GetRequiredValue(paths), enter, point, r.GetValue(pointer) == "0x10").Run(s, ct);
        }));
        promise.SetAction((r, ct) => Session(r, ct));

        return new RootCommand("OrchardScreen session probes and capture analysis.")
            { frame, challenge, watch, media, retry, resize, input, pointerMap, drop, promise, RelayCommand(user), DepacketizeCommand(), Metrics(), Discover() };
    }

    private static async Task<int> Done(Task action) { await action; return 0; }

    private static Command Discover()
    {
        var wait = new Option<TimeSpan>("--seconds") { HelpName = "seconds", DefaultValueFactory = _ => TimeSpan.FromSeconds(3),
            Description = "How long to listen for answers.", CustomParser = Parse(s => TimeSpan.FromSeconds(Positive(s, "--seconds must be positive."))) };
        var cmd = new Command("discover", "List Macs with Screen Sharing on, on the local network and on Tailscale.") { wait };
        cmd.SetAction(async (r, ct) =>
        {
            var nearby = NearbyMacBrowser.BrowseAsync(r.GetValue(wait), ct);
            var tailscale = TailscaleMacFinder.FindAsync(ct);
            var macs = (await nearby).Concat(TailscaleMacFinder.Without(await tailscale, await nearby)).ToList();
            foreach (var mac in macs)
                Console.WriteLine($"{mac.Name}\t{mac.Address}\t{mac.HostName}\t{string.Join(',', mac.Addresses)}\t{mac.Source}");
            if (macs.Count == 0) Console.Error.WriteLine("No Macs with Screen Sharing found on the local network or on Tailscale.");
            return 0;
        });
        return cmd;
    }

    private static async Task SaveFrame(RfbSession session, string output, CancellationToken ct)
    {
        bool saved = false;
        session.FrameUpdated += frame => {
            if (!frame.Framebuffer.IsComplete) return;
            var path = Path.GetFullPath(output);
            Png.Save(path, frame.Framebuffer);
            Console.Error.WriteLine($"Saved {frame.Framebuffer.Width}x{frame.Framebuffer.Height} PNG to {path}");
            saved = true;
        };
        while (!saved) await session.ReadMessageAsync(ct);
    }

    private static Command RelayCommand(Option<string> user)
    {
        static Option<IPEndPoint> Endpoint(string name) => new(name) { Required = true, HelpName = "ip:port",
            CustomParser = Parse(s => IPEndPoint.TryParse(s, out var ep) ? ep : throw new ArgumentException($"Expected {name} ip:port.")) };
        var listen = Endpoint("--listen");
        var upstream = Endpoint("--upstream");
        var capture = new Option<string>("--capture") { Required = true, HelpName = "file.jsonl" };
        var keys = new Option<string>("--media-keys") { HelpName = "file.jsonl" };
        var cmd = new Command("relay", "Relay and capture a local Screen Sharing connection.") { listen, upstream, user, capture, keys };
        cmd.SetAction((r, ct) => Relay.Run(r.GetRequiredValue(listen), r.GetRequiredValue(upstream), r.GetRequiredValue(user),
            r.GetRequiredValue(capture), r.GetValue(keys), RequireEnvironmentPassword, ct));
        return cmd;
    }

    private static Command DepacketizeCommand()
    {
        var input = new Argument<string>("in.rtp");
        var output = new Argument<string>("out.h265") { Arity = ArgumentArity.ZeroOrOne };
        var measure = new Option<bool>("--measure") { Arity = ArgumentArity.Zero, Description = "Measure in-memory replay using only the input file." };
        var cmd = new Command("depacketize", "Reassemble a captured RTP stream as HEVC.") { input, output, measure };
        cmd.Validators.Add(r => {
            bool hasOutput = r.GetResult(output)?.Tokens.Count > 0, measuring = r.GetResult(measure) != null;
            if (measuring && hasOutput) r.AddError("--measure takes only <in.rtp>.");
            if (!measuring && !hasOutput) r.AddError("Missing <out.h265>.");
        });
        cmd.SetAction(r => {
            if (r.GetValue(measure)) VideoDump.Measure(r.GetRequiredValue(input));
            else VideoDump.Replay(r.GetRequiredValue(input), r.GetRequiredValue(output));
        });
        return cmd;
    }

    private static Command Metrics()
    {
        var path = new Argument<string>("path") { Arity = ArgumentArity.ZeroOrOne };
        var session = new Option<string>("--session") { HelpName = "id-prefix", CustomParser = Parse(s => {
            var prefix = s.Replace("-", "");
            return prefix.Length is > 0 and <= 32 && prefix.All(Uri.IsHexDigit) ? prefix
                : throw new ArgumentException("Expected --session as a hexadecimal session ID prefix (up to 32 digits).");
        }) };
        var last = new Option<int?>("--last") { HelpName = "N", CustomParser = Parse<int?>(s => Positive(s, "--last must be positive.")) };
        var timeline = new Option<bool>("--timeline") { Arity = ArgumentArity.Zero };
        var cmd = new Command("metrics", "Summarize recorded session metrics.") { path, session, last, timeline };
        cmd.SetAction(r => MetricsCommand.Run(r.GetValue(path), r.GetValue(session), r.GetValue(last) ?? int.MaxValue,
            r.GetValue(timeline), Console.Out));
        return cmd;
    }

    /// <summary>Every switch must be an option this CLI defines, whole and at most once. A value then never rides
    /// in an unknown or attached form (--password=…) into an error message or a path argument, and a repeated
    /// option can't silently keep an earlier value. Option values can't start with '-'.</summary>
    private static string? RejectSwitches(Command root, string[] args)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Collect(Command command)
        {
            foreach (var option in command.Options) { names.Add(option.Name); names.UnionWith(option.Aliases); }
            foreach (var sub in command.Subcommands) Collect(sub);
        }
        Collect(root);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string arg in args.Where(a => a.StartsWith('-')))
        {
            if (!names.Contains(arg))
            {
                int end = arg.IndexOfAny(['=', ':']);
                return $"Unknown option {(end < 0 ? arg : arg[..end])}.";
            }
            if (!seen.Add(arg)) return $"{arg} is given more than once.";
        }
        return null;
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var root = BuildCommand();
            if (RejectSwitches(root, args) is { } rejected)
            {
                Console.Error.WriteLine(rejected);
                Console.Error.WriteLine("See --help for usage.");
                return 1;
            }
            var result = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
            if (result.UnmatchedTokens.Count > 0 || result.Errors.Count > 0)
            {
                // After RejectSwitches an unmatched switch is a whole option name of another command, safe to print.
                if (result.UnmatchedTokens.Count > 0)
                    foreach (var token in result.UnmatchedTokens)
                        Console.Error.WriteLine(token.StartsWith('-') ? $"Unknown option {token}." : "Unexpected argument.");
                else foreach (var error in result.Errors) Console.Error.WriteLine(error.Message);
                Console.Error.WriteLine("See --help for usage.");
                return 1;
            }
            var invocation = new InvocationConfiguration { EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null };
            // Synchronous actions (metrics, depacketize) take no token, so Ctrl+C must still end the process.
            if (result.Action is not AsynchronousCommandLineAction) return await result.InvokeAsync(invocation);
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += interrupt;
            try
            {
                return await result.InvokeAsync(invocation, cancel.Token);
            }
            finally { Console.CancelKeyPress -= interrupt; }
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
