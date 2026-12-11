using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Rendering;

/// <summary>Match window needs High-Performance mode. A Mac that refuses it answers the media announcement with no
/// ports, keeps its own screen and ignores display sizes, so the viewers grey the item out and say why.</summary>
internal static class MatchWindowText
{
    internal const string Label = "Match window";
    internal const string RefusedLabel = "Match window (needs High-Performance mode)";
    internal const string RefusedNotice =
        "This Mac didn't allow High-Performance mode, so Match window can't change its screen size. The picture keeps the Mac's own shape.";

    internal static bool Refused(MediaSession media) => media is { State: MediaState.Unavailable, EndReason: MediaEndReason.NoPorts };
}
