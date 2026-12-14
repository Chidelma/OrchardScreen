using OrchardScreen.Client;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Rendering;

namespace OrchardScreen.Desktop.Tests;

public class DesktopSizeTests
{
    [Fact]
    public void SettledResizeWithoutNewGeometryReleasesTheNextRequest()
    {
        var initial = new DesktopSize(800, 600, 800, 600);
        var state = new WindowResolution(initial) { Desired = new(1000, 600, 1000, 600) };
        Assert.NotNull(state.TakeRequest(false));
        state.Desired = new(1200, 800, 1200, 800);
        // As in LayoutWithoutGeometryStillRearmsAndKeepsTheDesktop, only Settled fires.
        state.Settled(requestPending: true);
        Assert.Null(state.TakeRequest(false));
        state.Settled(requestPending: false);
        Assert.Equal(state.Desired, state.TakeRequest(false));
        Assert.Equal(initial, state.Current);
    }

    [Fact]
    public async Task MatchWindowConfirmsTheSessionDisplayInsteadOfTheCombinedDesktop()
    {
        var layout = new DisplayLayout(3626, 1200, 7252, 2400, uint.MaxValue, 0,
            [new(89, new(1706, 0, 1920, 1200), new(3412, 0, 3840, 2400), 0),
             new(81, new(0, 0, 1706, 1066), new(0, 0, 3412, 2132), 1)]);
        await using var session = new RfbSession(new("localhost", "fixture"));
        var desired = new DesktopSize(3412, 2132, 1706, 1066);
        var resolution = new WindowResolution(default) { Desired = desired };
        resolution.Confirm(DesktopSize.From(session.SessionDisplay(layout)));
        Assert.Equal(desired, resolution.Current);
        Assert.Null(resolution.TakeRequest(false));
        Assert.Equal(new DesktopSize(3840, 2400, 1920, 1200), DesktopSize.From(layout.SessionRegion(89, null)));
    }

    [Theory]
    [InlineData(1572, 896, 1.5, 3144, 1792, 1572, 896)]
    [InlineData(1573, 897, 2.0, 3144, 1792, 1572, 896)]
    [InlineData(1280, 720, 1.25, 1600, 900, 1600, 900)]
    [InlineData(2560, 1440, 2.0, 3840, 2160, 1920, 1080)]
    [InlineData(3840, 1440, 1.25, 3840, 1440, 3840, 1440)]
    [InlineData(1280, 1440, 2.0, 1920, 2160, 960, 1080)]
    public void PlansEvenBackingAndLogicalDimensions(double width, double height, double dpi,
        int rw, int rh, int lw, int lh) =>
        Assert.Equal(new DesktopSize(rw, rh, lw, lh), DesktopSize.Match(width, height, dpi, dpi));

    [Fact]
    public void HonorsAnExplicitOddBackingLimit() =>
        Assert.Equal(new DesktopSize(1920, 1080, 960, 540), DesktopSize.Match(1920, 1080, 2, 2, 1921, 1081));

    [Fact]
    public void FractionalDipLayoutMatchesThePhysicalSizeUsedForTheHandshake()
    {
        const int width = 1282, height = 900;
        const double dpi = 1.25;
        var initial = DesktopSize.Match(width / dpi, height / dpi, dpi, dpi);
        var measured = DesktopSize.Match((float)(width / dpi), (float)(height / dpi), dpi, dpi);
        Assert.Equal(new DesktopSize(width, height, width, height), initial);
        Assert.Equal(initial, measured);
    }

    [Fact]
    public void FirstWindowAt150PercentKeepsTheViewportRequestedInTheHandshake()
    {
        const int targetWidth = 2304, targetHeight = 1327;
        const int outerWidth = 2326, outerHeight = 1455;
        const float dpi = 1.5f;
        // The extended WinUI title bar left a 1372 px viewport after ResizeClient.
        var measured = SurfaceSize.FromDips(1536, 1372 / dpi, dpi, dpi);
        var (nextWidth, nextHeight) = measured.WindowForViewport(outerWidth, outerHeight, targetWidth, targetHeight);
        var requested = DesktopSize.Match(targetWidth / dpi, targetHeight / dpi, dpi, dpi)!.Value;
        var state = new WindowResolution(requested)
        {
            Desired = DesktopSize.Match((measured.Width + nextWidth - outerWidth) / dpi,
                (measured.Height + nextHeight - outerHeight) / dpi, dpi, dpi)
        };
        Assert.Equal(new DesktopSize(3072, 1768, 1536, 884), requested);
        Assert.Null(state.TakeRequest(false));
        // Subsequent changes in the viewport come from the user.
        state.Desired = DesktopSize.Match(1400, 800, dpi, dpi);
        Assert.Equal(new DesktopSize(2800, 1600, 1400, 800), state.TakeRequest(false));
    }

    [Theory]
    [InlineData(319, 800)]
    [InlineData(800, 199)]
    [InlineData(0, 0)]
    public void IgnoresSmallViewports(double width, double height) =>
        Assert.Null(DesktopSize.Match(width, height, 2, 2));

    [Fact]
    public void MergesWindowChangesWhileAwaitingLayoutAndMediaAnswer()
    {
        var fullHd = new DesktopSize(1920, 1080, 1920, 1080);
        var retina = new DesktopSize(3840, 2160, 1920, 1080);
        var custom = new DesktopSize(3144, 1792, 1572, 896);
        var state = new WindowResolution(fullHd) { Desired = fullHd };
        Assert.Null(state.TakeRequest(false)); // Initial handshake already requested it.
        state.Desired = retina;
        Assert.Equal(retina, state.TakeRequest(false));
        state.Desired = new(2560, 1440, 1280, 720);
        Assert.Null(state.TakeRequest(false));
        state.Desired = custom;
        state.Confirm(retina);
        Assert.Null(state.TakeRequest(true));
        Assert.Equal(custom, state.TakeRequest(false));

        state.Confirm(fullHd); // Server selected a different layout for the same viewport.
        Assert.Equal(fullHd, state.Current);
        Assert.Null(state.TakeRequest(false));
        state.Desired = retina;
        Assert.Equal(retina, state.TakeRequest(false));
        state.Desired = null; // Match window switched off during the next resize.
        state.Confirm(custom);
        Assert.Null(state.TakeRequest(false));
        Assert.Equal(custom, state.Current);
    }

    [Fact]
    public void ReenablingMatchWindowRequestsTheWindowSizeAfterAnExternalResize()
    {
        var window = new DesktopSize(3144, 1792, 1572, 896);
        var external = new DesktopSize(1280, 720, 1280, 720);
        var state = new WindowResolution(window) { Desired = null };
        state.Confirm(external);
        state.Desired = window;
        Assert.Null(state.TakeRequest(false)); // Unsolicited change alone does not fight the Mac.

        state.ResetRequest();
        Assert.Equal(window, state.TakeRequest(false));
        // Resetting while a request is already in flight must not clear the pending guard.
        state.ResetRequest();
        Assert.Null(state.TakeRequest(false));
    }
}
