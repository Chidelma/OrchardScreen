using System.Text;
using OrchardScreen.Client;

namespace OrchardScreen.Cli;

// Writes test text to the Mac's pasteboard, reads it back, then restores the original flavors.
internal static class ClipboardProbe
{
    internal static async Task Run(RfbSession session, CancellationToken ct)
    {
        // The reader must outlive a Ctrl+C: restoring needs its replies.
        using var reading = new CancellationTokenSource();
        async Task ReadLoop()
        {
            while (true) await session.ReadMessageAsync(reading.Token).ConfigureAwait(false);
        }
        var reader = ReadLoop();
        try
        {
            var original = await session.FetchClipboardAsync(ct);
            Console.WriteLine($"Original flavors: {string.Join(", ", original.Select(i => $"{i.Type} ({i.Data.Length} B)"))}");
            // Finder file copies arrive as zero items and could not be put back.
            if (original.Count == 0) throw new IOException("The Mac's clipboard cannot be restored (empty or files); copy some text first.");
            try
            {
                string small = $"OrchardScreen clipboard probe {Guid.NewGuid():N} 中文";
                // Random hex stays large after compression, so the message spans several records.
                var random = new Random(6143);
                string large = string.Concat(Enumerable.Range(0, 300_000).Select(_ => "0123456789abcdef"[random.Next(16)]));
                foreach (string text in new[] { small, large })
                {
                    await session.SendClipboardAsync([new(PasteboardTypes.Utf8Text, Encoding.UTF8.GetBytes(text))], ct);
                    var back = await session.FetchClipboardAsync(ct);
                    var utf8 = back.FirstOrDefault(i => i.Type == PasteboardTypes.Utf8Text);
                    bool same = utf8 != null && Encoding.UTF8.GetString(utf8.Data) == text;
                    Console.WriteLine($"Sent {text.Length} chars, read back {string.Join(", ", back.Select(i => i.Type))}, matched={same}");
                    if (!same) throw new IOException("Clipboard text did not round-trip.");
                }
            }
            finally
            {
                await session.SendClipboardAsync(original, CancellationToken.None);
                var restored = await session.FetchClipboardAsync(CancellationToken.None);
                bool same = original.All(o => restored.Any(r => r.Type == o.Type && r.Data.AsSpan().SequenceEqual(o.Data)));
                Console.WriteLine($"Restored {original.Count} flavors, matched={same}");
                if (!same) throw new IOException("Original clipboard was not restored.");
            }
        }
        finally
        {
            await reading.CancelAsync();
            try { await reader; }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        }
    }
}
