using System.Globalization;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Launcher;

internal static class LauncherText
{
    public static string ForgetTitle(SavedHost host) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LauncherForgetTitle, host.DisplayName);

    public static string ForgetMessage(SavedHost host) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LauncherForgetMessage, host.Login);

    public static string DeletePictureError(SavedHost host, Exception error) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LauncherDeletePictureError, host.DisplayName, error.Message);

    public static string DeletePicturesError(Exception error) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LauncherDeletePicturesError, error.Message);

    public static string Connecting(string? name) =>
        string.Format(CultureInfo.CurrentCulture, Strings.LoginConnectingTo, name);

    public static (DesktopResolution Resolution, string Label)[] Resolutions =>
    [
        (DesktopResolution.MatchWindow, Strings.SettingsMatchWindow),
        (DesktopResolution.FullHd, Strings.SettingsFullHd),
        (DesktopResolution.Retina2x, Strings.SettingsRetina),
        (DesktopResolution.UltraHd, Strings.SettingsUltraHd),
        (DesktopResolution.MacMainDisplay, Strings.SettingsMainDisplay),
    ];
}
