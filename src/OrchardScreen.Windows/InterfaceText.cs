using System.Runtime.InteropServices;
using Microsoft.Windows.Globalization;
using OrchardScreen.Desktop.Localization;

namespace OrchardScreen.Windows;

internal static partial class InterfaceText
{
    private const uint MuiLanguageName = 0x8;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessPreferredUILanguages(uint flags, string languages, out uint count);

    /// <summary>The language tag the windows show, also set as each window's Language so CJK text gets
    /// Chinese or Japanese glyphs to match.</summary>
    public static string Tag { get; private set; } = "en-US";

    /// <summary>WinUI's own control strings come from its resources.pri and its .mui files; both follow the app's
    /// choice, so a Traditional Chinese Windows doesn't get Traditional Chinese controls around English text. They get
    /// a language whose .mui files the release ships (WindowsMuiLanguages): for e.g. en-GB, Windows would fall back
    /// along the user's other languages, maybe to Japanese.</summary>
    public static void Apply(InterfaceLanguage choice)
    {
        var shown = AppLanguage.Apply(choice);
        Tag = shown.Name;
        string shipped = shown.TwoLetterISOLanguageName switch { "zh" => "zh-CN", "ja" => "ja-JP", _ => "en-US" };
        ApplicationLanguages.PrimaryLanguageOverride = shipped;
        SetProcessPreferredUILanguages(MuiLanguageName, shipped + "\0\0", out _);
    }
}
