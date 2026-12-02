using System.Text.Json;

namespace OrchardScreen.Windows.Tests;

public class StarPromptTests
{
    private static readonly DateOnly Day = new(2026, 12, 2);

    private static Settings ConnectedOn(int days) =>
        Enumerable.Range(0, days).Aggregate(new Settings(), (s, i) => s.WithConnection(Day.AddDays(i)));

    [Fact]
    public void ManyConnectionsOnOneDayCountOnce()
    {
        var settings = Enumerable.Range(0, 20).Aggregate(new Settings(), (s, _) => s.WithConnection(Day));
        Assert.Equal(1, settings.DaysWithConnection);
        Assert.False(settings.StarPromptDue);
    }

    [Fact]
    public void ThePromptIsDueFromTheFifthDayUntilClosedOrShownThreeTimes()
    {
        Assert.False(ConnectedOn(Settings.StarPromptDays - 1).StarPromptDue);
        var due = ConnectedOn(Settings.StarPromptDays);
        Assert.True(due.StarPromptDue);
        Assert.False((due with { StarPromptClosed = true }).StarPromptDue);
        Assert.False((due with { StarPromptShows = Settings.StarPromptMaxShows }).StarPromptDue);
    }

    [Fact]
    public void UsageSurvivesASaveAndLoad()
    {
        var saved = ConnectedOn(2) with { StarPromptShows = 1 };
        var loaded = JsonSerializer.Deserialize(JsonSerializer.Serialize(saved, SettingsJson.Default.Settings), SettingsJson.Default.Settings);
        Assert.Equal(saved, loaded);
    }
}
