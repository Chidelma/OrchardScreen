using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using OrchardScreen.Viewer.Localization;
using OrchardScreen.Viewer.Resources;

namespace OrchardScreen.Linux.Tests;

[Collection("Avalonia headless")]
public class LauncherWindowTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    private static void OnUi(Action test, CancellationToken ct)
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(LauncherWindowTests));
        ui.Dispatch(test, ct).GetAwaiter().GetResult();
    }

    [Fact]
    public void LauncherLoadsJapaneseResources()
    {
        OnUi(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            var launcher = new LauncherWindow();
            try
            {
                Assert.Equal(Strings.LauncherAdd, launcher.FindControl<TextBlock>("AddText")!.Text);
                var languages = launcher.FindControl<ComboBox>("LanguageBox")!;
                Assert.Equal(AppLanguage.Choices.Select(AppLanguage.Label), languages.Items.Cast<string>());
            }
            finally { launcher.Close(); }
        }, TestContext.Current.CancellationToken);
    }
}
