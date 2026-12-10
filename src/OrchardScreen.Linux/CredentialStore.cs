using System.Diagnostics;

namespace OrchardScreen.Linux;

/// <summary>Mac passwords in the desktop keyring (GNOME Keyring, KWallet) through the Secret Service tool
/// <c>secret-tool</c> from libsecret. Arguments go as a list, never through a shell, and the password goes on
/// standard input, so it never shows in the process list.</summary>
public static class CredentialStore
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>False when <c>secret-tool</c> isn't installed (Debian and Ubuntu: libsecret-tools).</summary>
    public static bool IsAvailable { get; } = Find() is not null;

    private static string[] Attributes(SavedHost host) => ["application", "orchardscreen", "login", host.Key];

    public static string? Read(SavedHost host)
    {
        var (code, output) = Run(["lookup", .. Attributes(host)], input: null);
        return code == 0 && output.Length > 0 ? output : null;
    }

    public static bool Write(SavedHost host, string password) =>
        Run(["store", $"--label=OrchardScreen: {host.Login}", .. Attributes(host)], password).Code == 0;

    public static void Delete(SavedHost host) => Run(["clear", .. Attributes(host)], input: null);

    private static (int Code, string Output) Run(string[] arguments, string? input)
    {
        if (Find() is not { } tool) return (-1, "");
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                process.Kill();
                return (-1, "");
            }
            return (process.ExitCode, output.Result);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (-1, "");
        }
    }

    private static string? Find() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, "secret-tool")).FirstOrDefault(File.Exists);
}
