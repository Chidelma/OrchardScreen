using System.Globalization;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Launcher;

internal enum LoginField { Address, Username, Password }

/// <summary>The card that supplied the login form and whether the user chose Edit. A Mac picked from Nearby
/// that has no saved card supplies only its name.</summary>
internal readonly record struct LauncherForm(SavedHost? Host, bool Editing, string? NearbyName = null)
{
    public bool IsEmpty => Host is null && NearbyName is null;

    public string Header => (Host?.DisplayName ?? NearbyName) is { } name
        ? string.Format(CultureInfo.CurrentCulture, Editing ? Strings.LoginEdit : Strings.LoginSignIn, name)
        : Strings.LauncherAdd;

    public static SavedHost? Validate(string? addressText, string? userText, string password,
        out (LoginField Field, string Message) error)
    {
        if (!HostStore.TryParseAddress(addressText ?? "", out string address, out int port))
        {
            error = (LoginField.Address, string.IsNullOrWhiteSpace(addressText) ? Strings.LoginAddressRequired : Strings.LoginAddressInvalid);
            return null;
        }
        if (string.IsNullOrWhiteSpace(userText))
        {
            error = (LoginField.Username, password.Length == 0 ? Strings.LoginCredentialsRequired : Strings.LoginUsernameRequired);
            return null;
        }
        if (password.Length == 0)
        {
            error = (LoginField.Password, Strings.LoginPasswordRequired);
            return null;
        }

        error = default;
        return new SavedHost(address, port, userText.Trim(), DateTimeOffset.Now);
    }

    public (bool RememberPassword, SavedHost? ReplacedHost) Submit(SavedHost destination, bool rememberPassword) =>
        (rememberPassword, Editing && Host?.Key != destination.Key ? Host : null);
}
