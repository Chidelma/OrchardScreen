using System.Text.Json;
using System.Text.Json.Serialization;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Localization;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop;

public enum DesktopResolution { FullHd = 0, UltraHd = 1, MatchWindow, Retina2x, MacMainDisplay }

public enum LauncherLayout { Gallery, List }

/// <summary>Viewer preferences shared by every Mac, and the local usage that decides when to ask for a GitHub star.</summary>
public sealed record Settings(ModifierLayout Modifiers = ModifierLayout.Positional,
    ScaleMode Scale = ScaleMode.Fit, bool SyncClipboard = true,
    PixelDepth Depth = PixelDepth.Bits32, bool Video = true, bool SaveMetrics = false,
    DesktopResolution Resolution = DesktopResolution.MatchWindow,
    int DaysWithConnection = 0, DateOnly? LastConnectionDay = null, int StarPromptShows = 0, bool StarPromptClosed = false,
    bool SaveScreenPictures = true, LauncherLayout Layout = LauncherLayout.Gallery,
    InterfaceLanguage Language = InterfaceLanguage.System)
{
    // Days, not connections: trying settings on the first day can reach ten connections in minutes.
    internal const int StarPromptDays = 5;
    // Someone who never clicks the prompt stops seeing it after this many launches.
    internal const int StarPromptMaxShows = 3;

    internal bool StarPromptDue =>
        !StarPromptClosed && DaysWithConnection >= StarPromptDays && StarPromptShows < StarPromptMaxShows;

    internal Settings WithConnection(DateOnly today) => LastConnectionDay == today ? this
        : this with { DaysWithConnection = DaysWithConnection + 1, LastConnectionDay = today };

    internal DesktopSize InitialSize(DesktopSize? window) => Resolution switch
    {
        DesktopResolution.MatchWindow when window is { } size => size,
        DesktopResolution.UltraHd => new(3840, 2160, 3840, 2160),
        DesktopResolution.Retina2x => new(3840, 2160, 1920, 1080),
        _ => new(1920, 1080, 1920, 1080),
    };

    internal bool AllowDisplayResize => Resolution != DesktopResolution.MacMainDisplay;

    internal ConnectionOptions CreateConnectionOptions(SavedHost host, DesktopSize size) =>
        new(host.Host, host.User, host.Port, size.LogicalWidth, size.LogicalHeight, Depth: Depth, Media: Video,
            RenderWidth: size.RenderWidth, RenderHeight: size.RenderHeight, DynamicResolution: AllowDisplayResize, CreateDisplay: AllowDisplayResize);
}

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>settings.json in the local app data folder (%LOCALAPPDATA%\OrchardScreen on Windows, ~/.local/share/OrchardScreen on Linux).</summary>
public static class SettingsStore
{
    internal static readonly string Folder = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen");
    private static readonly string Path = System.IO.Path.Combine(Folder, "settings.json");
    internal static readonly string MetricsDirectory = System.IO.Path.Combine(Folder, "metrics");

    public static Settings Load()
    {
        if (!File.Exists(Path)) return new();
        using var file = File.OpenRead(Path);
        return JsonSerializer.Deserialize(file, SettingsJson.Default.Settings) ?? new();
    }

    public static void Update(Func<Settings, Settings> change)
    {
        var current = Load();
        var next = change(current);
        if (current != next) Save(next);
    }

    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.WriteAllText(Path, JsonSerializer.Serialize(settings, SettingsJson.Default.Settings));
    }
}
