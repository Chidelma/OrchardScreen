using System.Text.Json;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Hosts;

namespace OrchardScreen.Desktop.Tests;

public class ResolutionSettingsTests
{
    [Fact]
    public void SavingMetricsRequiresOptIn()
    {
        Assert.False(new Settings().SaveMetrics);
        Assert.False(JsonSerializer.Deserialize("{}", SettingsJson.Default.Settings)!.SaveMetrics);
    }

    private static readonly SavedHost Host = new("mac", 5901, "user", DateTimeOffset.UnixEpoch);

    [Fact]
    public void SettingsWithoutAnExplicitDesktopSizeMatchTheWindowAndKeepTransportPreferences()
    {
        const string json = """{"Depth":"Bits16","Video":false}""";
        var settings = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings)!;

        Assert.Equal(DesktopResolution.MatchWindow, settings.Resolution);
        var window = new DesktopSize(3144, 1792, 1572, 896);
        Assert.Equal(window, settings.InitialSize(window));
        Assert.Equal(new ConnectionOptions("mac", "user", 5901, 1572, 896, Depth: PixelDepth.Bits16, Media: false,
            RenderWidth: 3144, RenderHeight: 1792, DynamicResolution: true),
            settings.CreateConnectionOptions(Host, window));
    }

    [Fact]
    public void ExistingMainDisplayStartsAtFullHdAndHidesMatchWindow()
    {
        var settings = JsonSerializer.Deserialize("""{"Resolution":"MacMainDisplay"}""", SettingsJson.Default.Settings)!;
        var size = settings.InitialSize(new(800, 600, 800, 600));
        Assert.Equal(new DesktopSize(1920, 1080, 1920, 1080), size);
        Assert.False(settings.AllowDisplayResize);
        var options = settings.CreateConnectionOptions(Host, size);
        Assert.False(options.DynamicResolution);
        Assert.False(options.CreateDisplay);
        Assert.Contains("MacMainDisplay", JsonSerializer.Serialize(settings, SettingsJson.Default.Settings));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void AcrossDisplaysActionVisibilityFollowsLayout(int count, bool visible)
    {
        var display = new DisplayInfo(1, new(0, 0, 100, 100), new(0, 0, 100, 100), 1);
        var layout = new DisplayLayout(100, 100, 100, 100, 0, 0, Enumerable.Repeat(display, count).ToArray());
        Assert.Equal(visible, layout.HasMultipleDisplays);
    }

    [Theory]
    [InlineData("\"FullHd\"", 1920, 1080, 1920, 1080)]
    [InlineData("0", 1920, 1080, 1920, 1080)]
    [InlineData("\"UltraHd\"", 3840, 2160, 3840, 2160)]
    [InlineData("1", 3840, 2160, 3840, 2160)]
    [InlineData("\"Retina2x\"", 3840, 2160, 1920, 1080)]
    public void FixedPresetsKeepTheirBackingAndLogicalSizesAndEnableDynamicResize(string value, int rw, int rh, int lw, int lh)
    {
        var settings = JsonSerializer.Deserialize($"{{\"Resolution\":{value}}}", SettingsJson.Default.Settings)!;
        var size = settings.InitialSize(new(800, 600, 800, 600));
        Assert.Equal(new DesktopSize(rw, rh, lw, lh), size);
        var options = settings.CreateConnectionOptions(Host, size);
        Assert.Equal((rw, rh, lw, lh), (options.RenderWidth!.Value, options.RenderHeight!.Value,
            options.LogicalWidth, options.LogicalHeight));
        Assert.True(options.DynamicResolution);
    }
}
