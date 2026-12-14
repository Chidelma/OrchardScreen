using System.Globalization;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Desktop.Localization;

public enum InterfaceLanguage { System, English, SimplifiedChinese, Japanese }

public static class AppLanguage
{
    public static readonly InterfaceLanguage[] Choices =
        [InterfaceLanguage.System, InterfaceLanguage.English, InterfaceLanguage.SimplifiedChinese, InterfaceLanguage.Japanese];

    /// <summary>Each language in its own words, so someone who picked one they can't read can still find theirs.</summary>
    public static string Label(InterfaceLanguage language) => language switch
    {
        InterfaceLanguage.English => "English",
        InterfaceLanguage.SimplifiedChinese => "简体中文",
        InterfaceLanguage.Japanese => "日本語",
        _ => Strings.SettingsLanguageSystem,
    };

    /// <summary>Sets the culture before any window reads a string; windows don't switch language while open.
    /// Returns the culture shown, whose name the apps also give their own controls.</summary>
    public static CultureInfo Apply(InterfaceLanguage choice)
    {
        var shown = Resolve(choice, CultureInfo.CurrentUICulture);
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = shown;
        return shown;
    }

    /// <summary>Formats dates in words. The system format culture stays for comparisons and numbers (Turkish search
    /// rules, say), but its weekday names would be in another language than the window's.</summary>
    public static CultureInfo DateCulture =>
        CultureInfo.CurrentCulture.TwoLetterISOLanguageName == CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            ? CultureInfo.CurrentCulture : CultureInfo.CurrentUICulture;

    /// <summary>A system culture under a translated language stays, keeping e.g. en-GB or zh-SG; any other gets the
    /// language's main region. Traditional Chinese has no translation, so it shows English.</summary>
    internal static CultureInfo Resolve(InterfaceLanguage choice, CultureInfo system)
    {
        string language = choice switch
        {
            InterfaceLanguage.English => "en",
            InterfaceLanguage.SimplifiedChinese => "zh-Hans",
            InterfaceLanguage.Japanese => "ja",
            _ => Translated(system) ?? "en",
        };
        return Translated(system) == language ? system : CultureInfo.GetCultureInfo(language switch
        {
            "zh-Hans" => "zh-CN",
            "ja" => "ja-JP",
            _ => "en-US",
        });
    }

    private static string? Translated(CultureInfo culture)
    {
        for (var c = culture; c.Name.Length > 0; c = c.Parent)
            if (c.Name is "en" or "zh-Hans" or "ja") return c.Name;
        return null;
    }
}
