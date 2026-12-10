namespace OrchardScreen.Viewer.Hosts;

/// <summary>The card that supplied the login form and whether the user chose Edit. A Mac picked from Nearby
/// that has no saved card supplies only its name.</summary>
internal readonly record struct LauncherForm(SavedHost? Host, bool Editing, string? NearbyName = null)
{
    public bool IsEmpty => Host is null && NearbyName is null;

    public string Header => Host is not null ? $"{(Editing ? "Edit" : "Sign in to")} {Host.DisplayName}"
        : NearbyName is not null ? $"Sign in to {NearbyName}" : "New connection";

    public (bool RememberPassword, SavedHost? ReplacedHost) Submit(SavedHost destination, bool rememberPassword) =>
        (rememberPassword, Editing && Host?.Key != destination.Key ? Host : null);
}
