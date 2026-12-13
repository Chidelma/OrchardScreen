using OrchardScreen.Client;
using OrchardScreen.Viewer.Resources;

namespace OrchardScreen.Viewer.Rendering;

/// <summary>Match window needs High-Performance mode. A Mac that refuses it answers the media announcement with no
/// ports, keeps its own screen and ignores display sizes, so the viewers grey the item out and say why.</summary>
internal static class MatchWindowText
{
    internal static string Label => Strings.ViewerMatchWindow;
    internal static string RefusedLabel => Strings.ViewerMatchWindowRefused;
    internal static string RefusedNotice => Strings.ViewerMatchWindowRefusedNotice;
    internal static string ToolTip(bool enabled) => enabled ? Strings.ViewerMatchWindowTip : Strings.ViewerMatchWindowRefusedTip;

    internal static bool Refused(MediaSession media) => media is { State: MediaState.Unavailable, EndReason: MediaEndReason.NoPorts };
}
