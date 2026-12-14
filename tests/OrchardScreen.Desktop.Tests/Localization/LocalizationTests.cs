using System.Collections;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Clipboard;
using OrchardScreen.Desktop.FileTransfer;
using OrchardScreen.Desktop.Hosts;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Launcher;
using OrchardScreen.Desktop.Localization;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Desktop.Sessions;

namespace OrchardScreen.Desktop.Tests;

public partial class LocalizationTests
{
    [Theory]
    [InlineData("zh-Hans")]
    [InlineData("ja")]
    public void EveryStringIsTranslatedWithTheSamePlaceholders(string language)
    {
        var english = Read(CultureInfo.InvariantCulture);
        var translated = Read(CultureInfo.GetCultureInfo(language));
        Assert.Equal(english.Keys.Order(), translated.Keys.Order());
        foreach (var (key, text) in english)
        {
            Assert.False(string.IsNullOrWhiteSpace(translated[key]), key);
            Assert.True(Placeholders(text).SetEquals(Placeholders(translated[key])), $"{key}: {translated[key]}");
        }
    }

    [Theory]
    [InlineData(InterfaceLanguage.System, "en-GB", "en-GB")]
    [InlineData(InterfaceLanguage.System, "zh-CN", "zh-CN")]
    [InlineData(InterfaceLanguage.System, "zh-SG", "zh-SG")]
    [InlineData(InterfaceLanguage.System, "zh-TW", "en-US")]
    [InlineData(InterfaceLanguage.System, "ja-JP", "ja-JP")]
    [InlineData(InterfaceLanguage.System, "de-DE", "en-US")]
    [InlineData(InterfaceLanguage.System, "", "en-US")]
    [InlineData(InterfaceLanguage.English, "en-AU", "en-AU")]
    [InlineData(InterfaceLanguage.English, "ja-JP", "en-US")]
    [InlineData(InterfaceLanguage.SimplifiedChinese, "zh-TW", "zh-CN")]
    [InlineData(InterfaceLanguage.Japanese, "en-US", "ja-JP")]
    public void ChoosesATranslatedCulture(InterfaceLanguage choice, string system, string shown) =>
        Assert.Equal(shown, AppLanguage.Resolve(choice, CultureInfo.GetCultureInfo(system)).Name);

    [Theory]
    [InlineData("zh-Hans")]
    [InlineData("ja")]
    public void FormatsLauncherAndSessionText(string language)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var now = DateTimeOffset.Now;
        var host = new SavedHost("mini.local", 5900, "alice", now, "Studio Mac");
        var error = new InvalidOperationException("detail");
        Assert.Contains(host.DisplayName, new LauncherForm(host, Editing: true).Header);
        Assert.Contains(host.DisplayName, new LauncherForm(host, Editing: false).Header);
        Assert.Contains(host.DisplayName, LauncherText.ForgetTitle(host));
        Assert.Contains(host.Login, LauncherText.ForgetMessage(host));
        Assert.Contains(error.Message, LauncherText.DeletePicturesError(error));
        Assert.Contains(error.Message, LauncherText.DeletePictureError(host, error));
        Assert.Contains(host.DisplayName, LauncherText.Connecting(host.DisplayName));
        var card = MacCatalog.Groups(LauncherPage.Recent, [host], [], [], "", now, _ => null)[0].Cards[0];
        Assert.Contains(now.ToString("t", CultureInfo.CurrentCulture), card.LastUsed);
        Assert.Contains(card.LastUsed, card.Status);

        Exception[] failures = [new OperationCanceledException(), new SocketException(), new NotSupportedException(), new IOException(), error];
        foreach (var failure in failures) Assert.Contains(host.Address, Errors.Describe(failure, host));
        Assert.Contains(host.Address, Errors.DescribeEnded(new IOException(), host));
        Assert.Contains(error.Message, Errors.DescribeEnded(error, host));
        Assert.Contains(host.DisplayName, ViewerText.Reconnecting(host.DisplayName));
        Assert.Contains(error.Message, ViewerText.MetricsSaveFailed(error.Message));
        Assert.Contains(error.Message, ViewerText.AudioStopped(error));
        Assert.Contains(error.Message, ClipboardState.ErrorNotice(error));
        Assert.Contains("4.1", ClipboardFormats.ToMac(new string('a', ClipboardFormats.TextLimit + 1), null).Notice);
        Assert.Contains("24.1", ClipboardFormats.ToMac(null, null, ClipboardFormats.PngLimit + 1).Notice);
    }

    [Theory]
    [InlineData("zh-Hans")]
    [InlineData("ja")]
    public void FormatsTransferProgressAndResults(string language)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var one = new FileTransferState("photo.png", 1, 1, 1, 500, 0);
        var many = one with { ItemCount = 3, ItemIndex = 2, QueuedCount = 4 };
        Assert.Contains(one.BatchName, TransferText.Title(one));
        Assert.Contains("3", TransferText.Title(many));
        string detail = TransferText.Detail(many);
        foreach (var number in new[] { "500", "2", "3", "4" }) Assert.Contains(number, detail);

        var copied = new FileTransferItemResult(one.BatchName, new(UploadStatus.Success));
        var renamed = new FileTransferItemResult(one.BatchName, new(UploadStatus.Success, "new.png"));
        string? Success(params FileTransferItemResult[] items) =>
            TransferText.Describe(new(one.BatchName, FileTransferOutcome.Success, items));
        Assert.Contains(one.BatchName, Success(copied));
        Assert.Contains("new.png", Success(renamed));
        Assert.Contains("2", Success(copied, renamed));

        foreach (var status in new[] { UploadStatus.MacError, UploadStatus.LocalError, UploadStatus.TimedOut, UploadStatus.Disconnected })
        {
            var failed = new FileTransferItemResult("report.pdf", new(status, MacError: -36));
            string? Failure(params FileTransferItemResult[] items) =>
                TransferText.Describe(new(one.BatchName, FileTransferOutcome.PartialFailure, items));
            foreach (var message in new[] { Failure(failed), Failure(copied, failed) })
            {
                Assert.Contains(failed.Name, message);
                if (status == UploadStatus.MacError) Assert.Contains("-36", message);
            }
        }
    }

    [Fact]
    public void DatesUseTheWindowLanguageWhenTheFormatCultureSpeaksAnother()
    {
        var (format, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ja-JP");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(now.AddDays(-3).ToLocalTime().ToString("dddd", CultureInfo.GetCultureInfo("en-US")),
                MacCatalog.LastUsedText(now.AddDays(-3), now));
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
            Assert.Equal(now.AddDays(-30).ToLocalTime().ToString("d", CultureInfo.GetCultureInfo("en-GB")),
                MacCatalog.LastUsedText(now.AddDays(-30), now));
        }
        finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (format, ui); }
    }

    private static Dictionary<string, string> Read(CultureInfo culture)
    {
        var set = Strings.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(set);
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    private static HashSet<string> Placeholders(string text) => [.. Placeholder().Matches(text).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"(?<!\{)\{(\d+)[^{}]*\}")]
    private static partial Regex Placeholder();
}
