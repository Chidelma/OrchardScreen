namespace OrchardScreen.Windows;

/// <summary>The card that supplied the login form and whether the user chose Edit.</summary>
internal readonly record struct LauncherForm(SavedHost? Host, bool Editing)
{
    public string Header => Host is null ? "New connection" : $"{(Editing ? "Edit" : "Sign in to")} {Host.DisplayName}";

    public (bool RememberPassword, SavedHost? ReplacedHost) Submit(SavedHost destination, bool rememberPassword) =>
        (rememberPassword, Editing && Host?.Key != destination.Key ? Host : null);
}
