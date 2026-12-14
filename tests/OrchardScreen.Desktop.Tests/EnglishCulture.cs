using System.Globalization;
using System.Runtime.CompilerServices;

namespace OrchardScreen.Desktop.Tests;

/// <summary>Tests assert English text and formats, whatever language the machine running them uses.</summary>
internal static class EnglishCulture
{
    [ModuleInitializer]
    internal static void Set() =>
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
}
