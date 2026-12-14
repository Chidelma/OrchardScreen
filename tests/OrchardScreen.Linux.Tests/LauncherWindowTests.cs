using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using OrchardScreen.Desktop;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Launcher;
using OrchardScreen.Desktop.Localization;
using OrchardScreen.Desktop.Resources;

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
    public void SettingsShowStoredChoicesAndOnlyWriteUserEdits()
    {
        OnUi(() =>
        {
            var stored = new Settings(Language: InterfaceLanguage.Japanese, Resolution: DesktopResolution.Retina2x);
            int writes = 0;
            var vm = new LauncherViewModel(stored, videoAvailable: false, update: change =>
            {
                stored = change(stored);
                writes++;
            });
            var launcher = new LauncherWindow(vm);
            try
            {
                Dispatcher.UIThread.RunJobs();
                var languages = launcher.FindControl<ComboBox>("LanguageBox")!;
                var resolutions = launcher.FindControl<ComboBox>("ResolutionBox")!;
                var video = launcher.FindControl<ToggleSwitch>("VideoSwitch")!;
                Assert.Equal(AppLanguage.Label(InterfaceLanguage.Japanese), languages.SelectedItem);
                Assert.Equal(Strings.SettingsRetina, resolutions.SelectedItem);
                Assert.False(video.IsEnabled);
                Assert.False(video.IsChecked);
                Assert.Equal(0, writes);

                stored = stored with { SyncClipboard = false };
                resolutions.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, writes);
                Assert.Equal(DesktopResolution.FullHd, stored.Resolution);
                Assert.True(stored.Video);
                Assert.False(stored.SyncClipboard);
                vm.Preferences.LanguageIndex = 0;
                Assert.Equal(0, languages.SelectedIndex);
                Assert.Equal(InterfaceLanguage.System, stored.Language);
            }
            finally { launcher.Close(); }
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void NavigationAndSearchUpdateTheBoundTitleAndEmptyState()
    {
        OnUi(() =>
        {
            var launcher = new LauncherWindow();
            try
            {
                var vm = launcher.ViewModel;
                vm.ShowSaved([new("mini.local", 5900, "alice", DateTimeOffset.Now)]);
                var menu = launcher.FindControl<ListBox>("SideMenu")!;
                menu.SelectedItem = menu.Items.OfType<ListBoxItem>().Single(item => item.Tag as string == "Recent");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LauncherPage.Recent, vm.Page);
                Assert.Equal(Strings.LauncherRecent, launcher.FindControl<TextBlock>("PageTitle")!.Text);
                var search = launcher.FindControl<TextBox>("SearchBox")!;
                search.Text = "unmatched";
                Dispatcher.UIThread.RunJobs();
                var empty = launcher.FindControl<TextBlock>("EmptyText")!;
                Assert.True(empty.IsVisible);
                Assert.Equal(Strings.LauncherNoMatches, empty.Text);
                search.Text = "mini";
                Dispatcher.UIThread.RunJobs();
                Assert.False(empty.IsVisible);
                Assert.Single(launcher.FindControl<ItemsControl>("GroupList")!.Items.Cast<MacGroup>());
            }
            finally { launcher.Close(); }
        }, TestContext.Current.CancellationToken);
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
