using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace OrchardScreen.Client;

public sealed partial class RfbSession
{
    private volatile MediaSession? media;
    private volatile TaskCompletionSource? retrySettled;
    private Task? framebufferResume;
    private byte[]? firstAnnouncement;
    private bool reofferRequested;
    private PresentationRegion offeredRegion; // Written by the reader and by retries; guarded by lifetime.
    private PresentationRegion OfferedRegion
    {
        get { lock (lifetime) return offeredRegion; }
        set { lock (lifetime) offeredRegion = value; }
    }
    // The display the current media session captures. Canvas is the size its answer confirmed.
    private sealed record VideoTarget(uint? DisplayId, (int Width, int Height)? Canvas);
    private volatile VideoTarget? videoTarget;
    public MediaSession? Media => media;
    public bool MediaRequested => options.Media;
    /// <summary>Raised once per media session, including retries and announcements without ports.</summary>
    public event Action<MediaSession>? MediaStarted;
    public bool IsMediaBusy => retrySettled is not null || media is { State: MediaState.Negotiating } or { ReofferPending: true };
    /// <summary>A retry completed startup or a display request settled. Recheck pending work on this connection.</summary>
    public event Action? MediaOrDisplaySettled;

    private PresentationRegion VideoRegion(DisplayLayout layout)
    {
        var target = videoTarget;
        return layout.Combined.SessionRegion(target?.DisplayId, target?.Canvas);
    }

    /// <summary>The region a decoded video canvas of this size shows. Prefers the display the session already
    /// identified, so a same-sized display elsewhere in the layout does not take over the input.</summary>
    public PresentationRegion PresentedVideoRegion(DisplayLayout layout, (int Width, int Height) canvas) =>
        videoTarget is { DisplayId: { } id } ? layout.Combined.SessionRegion(id, canvas) : layout.Combined.PresentedRegion(canvas);

    public PresentationRegion SessionDisplay(DisplayLayout layout) =>
        layout.SingleDisplaySelected ? layout.FramebufferRegion : VideoRegion(layout);

    private async ValueTask HandleMedia(byte[] payload, CancellationToken ct)
    {
        if (!options.Media || payload.Length < 4) return;
        int type = Wire.U16(payload, 2);
        if (type == 2)
        {
            Count("media answer");
            var answer = MediaAnswer.Parse(payload);
            Report($"Media answer: video SSRC={answer?.VideoSsrc} canvas={answer?.CanvasSize}");
            var answering = media;
            if (answering is not null && (answering.State == MediaState.Negotiating || answering.ReofferPending) &&
                answer?.CanvasSize is { } canvas)
            {
                var confirmed = DesktopLayout.PresentedRegion(canvas);
                // The answer only gives a size. Keep the display this offer was for whenever it is consistent.
                var displayId = OfferedRegion is { DisplayId: { } offeredId } offered &&
                    (answering.ReofferPending || offered.PixelSize == canvas) ? offeredId : (uint?)null;
                var target = new VideoTarget(displayId ?? confirmed.DisplayId, canvas);
                videoTarget = target;
                if (confirmed.DisplayId.HasValue && confirmed.DisplayId == target.DisplayId) OfferedRegion = confirmed;
                answering.SetCanvasSize(canvas);
            }
            answering?.Answered(Stopwatch.GetTimestamp(), answer?.VideoSsrc);
            await ReofferIfChanged(ct);
            return;
        }
        if (type != 1 || media is not null) return;
        Report($"Media announcement {Convert.ToHexString(payload.AsSpan(0, Math.Min(payload.Length, 32)))}");
        await StartMedia(payload, retry: false, ct);
    }

    private async ValueTask StartMedia(byte[] payload, bool retry, CancellationToken ct)
    {
        MediaSession created;
        string? bindError = null;
        byte[]? offer = null;
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (payload.Length < 22 || Wire.U16(payload, 8) == 0 || Wire.U16(payload, 14) == 0)
                created = new(MediaState.Unavailable, MediaEndReason.NoPorts);
            else
            {
                var local = ((IPEndPoint)client.Client.LocalEndPoint!).Address;
                try { created = new(local, Wire.U16(payload, 8), Wire.U16(payload, 14), PendingDisplayRequest, retry); }
                catch (SocketException error)
                {
                    bindError = error.Message;
                    created = new(MediaState.Failed, MediaEndReason.BindFailed);
                }
            }
            framebufferResume = null;
            reofferRequested = false;
            created.StateChanged += state =>
            {
                if (state == MediaState.Failed) _ = ResumeFramebuffer(created);
                if (retry) Report($"Media retry: {state} {created.EndReason}");
            };
            if (created.State == MediaState.Negotiating)
            {
                firstAnnouncement ??= payload;
                // A retry offers the previously captured display again, but only its answer confirms it.
                videoTarget = videoTarget?.DisplayId is { } previous ? new(previous, null) : null;
                offeredRegion = VideoRegion(DesktopLayout);
                if (displayLayout is not null) created.SetCanvasSize(offeredRegion.PixelSize);
                offer = created.CreateOffer(Probe.ReuseOffer);
            }
            media = created;
        }
        try
        {
            if (bindError is not null) Report($"Media UDP bind failed: {bindError}");
            MediaStarted?.Invoke(created);
            // No ports or no sockets: framebuffer updates need 0x3f2 withdrawn, as after media.
            if (offer is null)
            {
                if (retry) Report($"Media retry: {created.State} {created.EndReason}");
                await ResumeFramebuffer(created);
                return;
            }
            ValueTask combine;
            lock (lifetime)
                combine = created.State == MediaState.Negotiating && selectedDisplayId.HasValue
                    ? SetDisplay(null, ct) : ValueTask.CompletedTask;
            await combine;
            // A subscriber may already have stopped media.
            ValueTask sending;
            lock (lifetime)
            {
                if (created.State != MediaState.Negotiating) return;
                sending = retry
                    ? io.Send("SetEncodings", Messages.SetEncodings([0x3f2, .. Encodings]), ct, ("MediaStreamOptions", offer))
                    : io.Send("MediaStreamOptions", offer, ct);
            }
            await sending.ConfigureAwait(false);
            created.OfferSent(Stopwatch.GetTimestamp());
        }
        catch
        {
            created.Stop("Sending the media offer failed.", MediaEndReason.ReceiveFailed);
            throw;
        }
        finally
        {
            if (offer is not null) CryptographicOperations.ZeroMemory(offer);
        }
    }

    private async ValueTask ReofferIfChanged(CancellationToken ct)
    {
        if (media is not { State: MediaState.Active, ReofferPending: false } active ||
            displayLayout is not { } layout) return;
        var region = VideoRegion(layout);
        var offered = OfferedRegion;
        if (!reofferRequested && region.PixelSize == offered.PixelSize && region.LogicalSize == offered.LogicalSize) return;
        var offer = active.BeginReoffer(region.PixelSize, Probe.ReuseOffer);
        if (offer is null) return;
        OfferedRegion = region;
        reofferRequested = false;
        try
        {
            await io.Send("MediaStreamOptions", offer, ct);
            active.OfferSent(Stopwatch.GetTimestamp());
            Count("media re-offer");
        }
        finally { CryptographicOperations.ZeroMemory(offer); }
    }

    /// <summary>Back on the framebuffer path after media fails or stops. While 0x3f2 stays advertised the Mac
    /// answers framebuffer requests with metadata only, so first advertise the list without it, then ask
    /// for a full frame, which restarts the request-per-update cycle. Live 2026-11-29: the full frame came
    /// 770 ms after media ended. The pixels from before video are stale, so the reader
    /// starts a fresh framebuffer that is complete again only once the full frame has covered it.
    /// A closed session surfaces its error on the reader.</summary>
    internal Task ResumeFramebuffer(MediaSession ended)
    {
        lock (lifetime)
        {
            if (disposed || !ReferenceEquals(media, ended)) return Task.CompletedTask;
            return framebufferResume ??= WithdrawMedia();
        }
    }

    private async Task WithdrawMedia()
    {
        Volatile.Write(ref resync, 1);
        try
        {
            await io.Send("SetEncodings", Messages.SetEncodings(Encodings), CancellationToken.None);
            await SelectFramebufferDisplay(CancellationToken.None, resuming: true);
            await RearmFramebuffer(CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Report($"Resuming framebuffer updates failed: {e.Message}");
        }
    }

    private ValueTask SelectFramebufferDisplay(CancellationToken ct, bool resuming = false)
    {
        lock (lifetime)
        {
            if (resuming) probeCombined = false;
            if (displayLayout is not { HasMultipleDisplays: true } layout ||
                media is { State: MediaState.Negotiating or MediaState.Active } || probeCombined)
                return ValueTask.CompletedTask;
            if (!resuming && selectedDisplayId.HasValue) return ValueTask.CompletedTask;
            var id = layout.Find(videoTarget?.DisplayId)?.Id ?? layout.Displays.FirstOrDefault(d => (d.Flags & 1) != 0)?.Id;
            return id.HasValue && id != selectedDisplayId ? SetDisplay(id, ct) : ValueTask.CompletedTask;
        }
    }

    private int[] Encodings => [.. (Probe.Encodings ?? Messages.Encodings).Where(e => e != 0x3f2)];

    /// <summary>Starts a fresh offer on the first announcement's UDP ports after framebuffer fallback.</summary>
    public async Task<bool> RetryMediaAsync(CancellationToken ct)
    {
        MediaSession previous;
        byte[] announcement;
        Task resumed;
        lock (lifetime)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!options.Media || IsMediaBusy || DisplayRequestPending || firstAnnouncement is null ||
                media is not { State: MediaState.Failed } failed || failed.EndReason == MediaEndReason.BindFailed)
                return false;
            previous = failed;
            announcement = firstAnnouncement;
            retrySettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            resumed = ResumeFramebuffer(previous);
        }
        try
        {
            await resumed.WaitAsync(ct).ConfigureAwait(false);
            previous.Dispose();
            ct.ThrowIfCancellationRequested();
            Report($"Retrying HEVC after {previous.EndReason} on the existing connection");
            await StartMedia(announcement, retry: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = FinishRetry(media);
        }
        return true;
    }

    private async Task FinishRetry(MediaSession? attempt)
    {
        if (attempt?.RetryStartup is { } startup)
        {
            await startup.ConfigureAwait(false);
            if (attempt.State == MediaState.Active) Report("HEVC retry delivered video");
        }
        lock (lifetime)
        {
            retrySettled!.TrySetResult();
            retrySettled = null;
        }
        MediaOrDisplaySettled?.Invoke();
    }
}
