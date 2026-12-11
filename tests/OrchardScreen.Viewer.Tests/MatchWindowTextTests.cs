using OrchardScreen.Client;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Viewer.Tests;

public class MatchWindowTextTests
{
    [Theory]
    [InlineData(MediaState.Unavailable, MediaEndReason.NoPorts, true)]
    [InlineData(MediaState.Failed, MediaEndReason.BindFailed, false)]
    [InlineData(MediaState.Failed, MediaEndReason.NegotiationTimeout, false)]
    public void OnlyAMacThatOffersNoPortsRefusedHighPerformanceMode(MediaState state, MediaEndReason reason, bool refused) =>
        Assert.Equal(refused, MatchWindowText.Refused(new MediaSession(state, reason)));
}
