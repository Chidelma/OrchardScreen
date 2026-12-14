using Avalonia;
using OrchardScreen.Desktop.Localization;

namespace OrchardScreen.Linux;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppLanguage.Apply(SettingsStore.Load().Language);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    // Also used by the Avalonia previewer and the headless tests.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
