using CommunityToolkit.Mvvm.ComponentModel;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Localization;

namespace OrchardScreen.Desktop.Launcher;

/// <summary>Preferences shown by the launcher. Each edit patches the latest settings, including changes
/// made by other windows since the launcher opened.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly Action<Func<Settings, Settings>> update;
    private readonly (DesktopResolution Resolution, string Label)[] resolutions = LauncherText.Resolutions;

    private int languageIndex, resolutionIndex, depthIndex;
    private bool video, saveMetrics;

    internal SettingsViewModel(Settings settings, bool videoAvailable, Action<Func<Settings, Settings>> update)
    {
        Resolutions = resolutions.Select(r => r.Label).ToList();
        VideoAvailable = videoAvailable;
        languageIndex = Math.Max(0, Array.IndexOf(AppLanguage.Choices, settings.Language));
        resolutionIndex = Math.Max(0, Array.FindIndex(resolutions, r => r.Resolution == settings.Resolution));
        depthIndex = settings.Depth == PixelDepth.Bits16 ? 1 : 0;
        video = settings.Video && videoAvailable;
        saveMetrics = settings.SaveMetrics;
        this.update = update;
    }

    public List<string> Languages { get; } = AppLanguage.Choices.Select(AppLanguage.Label).ToList();
    public List<string> Resolutions { get; }
    public bool VideoAvailable { get; }

    // Combo boxes briefly clear their selection while items change. -1 is never a user choice.
    public int LanguageIndex
    {
        get => languageIndex;
        set
        {
            if (value >= 0 && value < Languages.Count && SetProperty(ref languageIndex, value))
                update(s => s with { Language = AppLanguage.Choices[value] });
        }
    }

    public int ResolutionIndex
    {
        get => resolutionIndex;
        set
        {
            if (value >= 0 && value < resolutions.Length && SetProperty(ref resolutionIndex, value))
                update(s => s with { Resolution = resolutions[value].Resolution });
        }
    }

    public int DepthIndex
    {
        get => depthIndex;
        set
        {
            if (value is 0 or 1 && SetProperty(ref depthIndex, value))
                update(s => s with { Depth = value == 1 ? PixelDepth.Bits16 : PixelDepth.Bits32 });
        }
    }

    public bool Video
    {
        get => video;
        set
        {
            if (VideoAvailable && SetProperty(ref video, value)) update(s => s with { Video = value });
        }
    }

    public bool SaveMetrics
    {
        get => saveMetrics;
        set
        {
            if (SetProperty(ref saveMetrics, value)) update(s => s with { SaveMetrics = value });
        }
    }
}
