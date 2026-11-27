using System.Text.Json;
using System.Text.Json.Serialization;
using RfbDesk.App.Remote;

namespace RfbDesk.App;

/// <summary>Viewer preferences shared by every Mac.</summary>
public sealed record Settings(ModifierLayout Modifiers = ModifierLayout.Positional,
    ScaleMode Scale = ScaleMode.Fit, bool SyncClipboard = true);

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>%LOCALAPPDATA%\RfbDesk\settings.json.</summary>
public static class SettingsStore
{
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RfbDesk", "settings.json");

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
