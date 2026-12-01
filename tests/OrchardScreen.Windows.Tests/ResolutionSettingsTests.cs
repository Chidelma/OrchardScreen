using System.Text.Json;
using OrchardScreen.Client;

namespace OrchardScreen.Windows.Tests;

public class ResolutionSettingsTests
{
    private static readonly SavedHost Host = new("mac", 5901, "user", DateTimeOffset.UnixEpoch);

    [Fact]
    public void ExistingSettingsRequest1080pAndKeepTheConfiguredTransportAndColorDepth()
    {
        const string json = """{"Depth":"Bits16","Video":false}""";
        var settings = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings)!;

        Assert.Equal(DesktopResolution.FullHd, settings.Resolution);
        Assert.Equal(new ConnectionOptions("mac", "user", 5901, 1920, 1080, Depth: PixelDepth.Bits16, Media: false),
            settings.CreateConnectionOptions(Host));
    }

    [Fact]
    public void Saved4kSelectionRequests3840By2160OnTheNextConnection()
    {
        var json = JsonSerializer.Serialize(new Settings(Resolution: DesktopResolution.UltraHd), SettingsJson.Default.Settings);
        var settings = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings)!;

        Assert.Equal(new ConnectionOptions("mac", "user", 5901, 3840, 2160, Media: true), settings.CreateConnectionOptions(Host));
    }
}
