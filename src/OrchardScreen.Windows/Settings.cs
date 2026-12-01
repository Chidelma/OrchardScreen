using System.Text.Json.Serialization;
using System.Text.Json;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Windows;

public enum DesktopResolution { FullHd = 0, UltraHd = 1, MatchWindow, Retina2x }

/// <summary>Viewer preferences shared by every Mac.</summary>
public sealed record Settings(ModifierLayout Modifiers = ModifierLayout.Positional,
    ScaleMode Scale = ScaleMode.Fit, bool SyncClipboard = true, bool PerfLog = false,
    PixelDepth Depth = PixelDepth.Bits32, bool Video = true, bool SessionMetrics = true,
    DesktopResolution Resolution = DesktopResolution.MatchWindow)
{
    internal DesktopSize InitialSize(DesktopSize? window) => Resolution switch
    {
        DesktopResolution.MatchWindow when window is { } size => size,
        DesktopResolution.UltraHd => new(3840, 2160, 3840, 2160),
        DesktopResolution.Retina2x => new(3840, 2160, 1920, 1080),
        _ => new(1920, 1080, 1920, 1080),
    };

    internal ConnectionOptions CreateConnectionOptions(SavedHost host, DesktopSize size, bool matchWindow) =>
        new(host.Host, host.User, host.Port, size.LogicalWidth, size.LogicalHeight, Depth: Depth, Media: Video,
            RenderWidth: size.RenderWidth, RenderHeight: size.RenderHeight,
            DynamicResolution: matchWindow || size.RenderWidth != size.LogicalWidth || size.RenderHeight != size.LogicalHeight);
}

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>%LOCALAPPDATA%\OrchardScreen\settings.json.</summary>
public static class SettingsStore
{
    internal static readonly string Folder = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrchardScreen");
    private static readonly string Path = System.IO.Path.Combine(Folder, "settings.json");
    internal static readonly string MetricsFolder = System.IO.Path.Combine(Folder, "metrics");

    public static Settings Load()
    {
        if (!File.Exists(Path)) return new();
        using var file = File.OpenRead(Path);
        return JsonSerializer.Deserialize(file, SettingsJson.Default.Settings) ?? new();
    }

    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.WriteAllText(Path, JsonSerializer.Serialize(settings, SettingsJson.Default.Settings));
    }
}
