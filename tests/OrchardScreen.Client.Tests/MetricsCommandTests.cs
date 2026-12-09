using OrchardScreen.Cli;

namespace OrchardScreen.Client.Tests;

public class MetricsCommandTests
{
    [Fact]
    public void FiltersSessionPrefixBeforeSelectingMostRecentAndCanShowItsTimeline()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            void Write(string id, int day, double rtt)
            {
                string utc = $"2026-01-{day:00}T00:00:00Z";
                string meta = $$"""{"kind":"meta","schema":2,"sessionId":"{{id}}","utc":"{{utc}}","appVersion":"v2","buildId":"00112233-4455-6677-8899-aabbccddeeff","os":"Windows"}""";
                string sample = $$"""{"kind":"sample","utc":"{{utc}}","path":"rfb","elapsedMs":1000,"intervalMs":1000,"tcpRttMs":{{rtt}}}""";
                File.WriteAllLines(Path.Combine(dir.FullName, $"session-{day}.jsonl"), [meta, sample]);
            }
            Write("aaaa1111-0000-0000-0000-000000000001", 1, 1);
            Write("aaaa2222-0000-0000-0000-000000000002", 2, 2);
            Write("bbbb3333-0000-0000-0000-000000000003", 3, 3);
            using var output = new StringWriter();
            MetricsCommand.Run(dir.FullName, "AAAA", 1, true, output);
            string text = output.ToString();
            Assert.Contains("aaaa2222", text);
            Assert.DoesNotContain("aaaa1111", text);
            Assert.DoesNotContain("bbbb3333", text);
            Assert.Contains("incomplete", text);
            Assert.Contains("p50 2.00 ms", text);
            Assert.Contains("00:00:00.000 | rfb", text);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("--last")]
    [InlineData("--last", "0")]
    [InlineData("--last", "abc")]
    [InlineData("--session", "not-hex")]
    [InlineData("--session")]
    public async Task RejectsInvalidOptions(params string[] args)
    {
        var result = await CliProcess.Run(["metrics", ..args]);
        Assert.Equal(1, result.Code);
        Assert.Contains("--help", result.Error);
    }
}
