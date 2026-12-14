using System.Globalization;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Sessions;

internal static class ViewerText
{
    internal static string Reconnecting(string name) =>
        string.Format(CultureInfo.CurrentCulture, Strings.ViewerReconnecting, name);

    internal static string MetricsSaveFailed(string error) =>
        string.Format(CultureInfo.CurrentCulture, Strings.ViewerMetricsSaveFailed, error);

    internal static string AudioStopped(Exception error) =>
        string.Format(CultureInfo.CurrentCulture, Strings.AudioStopped, error.Message);
}
