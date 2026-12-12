using System.Diagnostics;

namespace OrchardScreen.Linux;

/// <summary>Mac passwords in the desktop keyring (GNOME Keyring, KWallet) through the Secret Service tool
/// <c>secret-tool</c> from libsecret. Arguments go as a list, never through a shell, and the password goes on
/// standard input, so it never shows in the process list.</summary>
public static class CredentialStore
{
    // Long enough to type the password when the keyring asks to be unlocked.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly System.Text.UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>False when <c>secret-tool</c> isn't installed (Debian and Ubuntu: libsecret-tools).</summary>
    public static bool IsAvailable { get; } = Find() is not null;

    // Keyring calls run one at a time in the order made: a Forget made while a save still waits for the keyring
    // to unlock must come after that save.
    private static readonly Lock order = new();
    private static Task last = Task.CompletedTask;

    private static string[] Attributes(SavedHost host) => ["application", "orchardscreen", "login", host.Key];

    public static async Task<string?> ReadAsync(SavedHost host)
    {
        var (code, output) = await RunAsync(["lookup", .. Attributes(host)], input: null);
        return code == 0 && output.Length > 0 ? output : null;
    }

    public static async Task<bool> WriteAsync(SavedHost host, string password) =>
        (await RunAsync(["store", $"--label=OrchardScreen: {host.Login}", .. Attributes(host)], password)).Code == 0;

    public static Task DeleteAsync(SavedHost host) => RunAsync(["clear", .. Attributes(host)], input: null);

    private static Task<(int Code, string Output)> RunAsync(string[] arguments, string? input)
    {
        lock (order)
        {
            var previous = last;
            var next = AfterAsync(previous, arguments, input);
            last = next;
            return next;
        }
    }

    private static async Task<(int Code, string Output)> AfterAsync(Task previous, string[] arguments, string? input)
    {
        await Task.WhenAny(previous);
        return await RunNowAsync(arguments, input);
    }

    private static async Task<(int Code, string Output)> RunNowAsync(string[] arguments, string? input)
    {
        if (Find() is not { } tool) return (-1, "");
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // A password can have any character; don't depend on the locale, and send no byte order mark.
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start)!; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, ""); }
        using (process)
        using (var limit = new CancellationTokenSource(Timeout))
        {
            try
            {
                if (input is not null) await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(limit.Token);
                _ = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                return (process.ExitCode, await output);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return (-1, "");
            }
        }
    }

    private static string? Find() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, "secret-tool")).FirstOrDefault(File.Exists);
}
