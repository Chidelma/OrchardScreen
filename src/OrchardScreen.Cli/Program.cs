using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal static class Program
{
    private const string Usage = "orchardscreen-cli <host> [--port 5900] --user <name> [--size 1920x1080] [--out out/frame.png] [--trace] [--challenge-only | --probe-input | --probe-clipboard | --probe-media <seconds> [--local <ip>] [--dump out/video] | --watch <seconds> [--push] [--encodings 1,6,0] [--rgb565] [--full]]";

    private sealed record Arguments(ConnectionOptions Connection, string Output, bool ChallengeOnly, bool ProbeInput, bool ProbeClipboard, int Watch,
        int ProbeMedia, string? Dump, Experiment Experiment)
    {
        internal static Arguments Parse(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith('-')) throw new ArgumentException(Usage);
            int port = 5900, width = 1920, height = 1080, watch = 0, probeMedia = 0;
            System.Net.IPAddress? local = null;
            string? dump = null;
            string? user = null;
            string output = "out/frame.png";
            bool trace = false, challengeOnly = false, probeInput = false, probeClipboard = false, push = false, rgb565 = false, full = false;
            int[]? encodings = null;
            for (int i = 1; i < args.Length; i++)
            {
                string option = args[i];
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {option}.");
                switch (option)
                {
                    case "--probe-input": probeInput = true; break;
                    case "--probe-clipboard": probeClipboard = true; break;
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
                    case "--out": output = Value(); break;
                    case "--user": user = Value(); break;
                    case "--port":
                        if (!int.TryParse(Value(), out port) || port is < 1 or > 65535) throw new ArgumentException("Port must be in 1..65535.");
                        break;
                    case "--size":
                        var parts = Value().Split('x', 'X');
                        if (parts.Length != 2 || !int.TryParse(parts[0], out width) || !int.TryParse(parts[1], out height) ||
                            width is < 1 or > 65535 || height is < 1 or > 65535) throw new ArgumentException("Expected --size WIDTHxHEIGHT (1..65535).");
                        break;
                    default: throw new ArgumentException($"Unknown option {option}. {Usage}");
                }
            }
            if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException($"Missing --user. {Usage}");
            if (probeInput && (challengeOnly || !OperatingSystem.IsMacOS() ||
                !System.Net.IPAddress.TryParse(args[0], out var address) || !System.Net.IPAddress.IsLoopback(address)))
                throw new ArgumentException("--probe-input requires a macOS loopback IP and a full session.");
            if (probeClipboard && (challengeOnly || probeInput))
                throw new ArgumentException("--probe-clipboard requires a full session and no other probe.");
            if (watch > 0 && (challengeOnly || probeInput || probeClipboard))
                throw new ArgumentException("--watch requires a full session and no probe.");
            if (dump != null && probeMedia == 0) throw new ArgumentException("--dump requires --probe-media.");
            if (probeMedia > 0 && (challengeOnly || probeInput || probeClipboard || watch > 0))
                throw new ArgumentException("--probe-media requires a full session and no other probe.");
            if ((push || encodings != null || full) && watch == 0) throw new ArgumentException("--push, --encodings and --full require --watch.");
            return new(new(args[0], user, port, width, height, trace, rgb565 ? PixelDepth.Bits16 : PixelDepth.Bits32, Media: probeMedia > 0), output, challengeOnly, probeInput, probeClipboard, watch,
                probeMedia, dump, new(Poll: !push, Encodings: encodings, Full: full, Local: local));
        }
    }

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
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); Console.WriteLine(Relay.Usage); Console.WriteLine(VideoDump.Usage); Console.WriteLine(MetricsReport.Usage); return 0; }
        try
        {
            if (args is ["relay", .. var rest]) return await Relay.Run(rest, Password);
            if (args is ["depacketize", .. var files]) return VideoDump.Replay(files);
            if (args is ["metrics"] or ["metrics", _])
            {
                MetricsReport.Write(args.Length == 2 ? args[1] : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen", "metrics"),
                    Console.Out);
                return 0;
            }
            var a = Arguments.Parse(args);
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
                await session.ConnectAsync(a.ChallengeOnly ? _ => ValueTask.FromResult<string?>(null) : Password, cancel.Token);
                if (a.ProbeInput)
                {
                    await InputProbe.Run(session, cancel.Token);
                }
                else if (a.ProbeClipboard)
                {
                    await ClipboardProbe.Run(session, cancel.Token);
                }
                else if (a.ProbeMedia > 0)
                {
                    await MediaProbe.Run(session, a.Dump, TimeSpan.FromSeconds(a.ProbeMedia), cancel.Token);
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
        catch (Exception e) when (e is IOException or InvalidDataException or SocketException or ArgumentException
            or CryptographicException or OverflowException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
