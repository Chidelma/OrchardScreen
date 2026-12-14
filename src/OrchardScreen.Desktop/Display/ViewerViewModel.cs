using CommunityToolkit.Mvvm.ComponentModel;
using OrchardScreen.Client;

namespace OrchardScreen.Desktop.Display;

internal readonly record struct MatchWindowState(bool Visible, bool Enabled, bool Checked)
{
    public bool Active => Visible && Enabled && Checked;
    public string Label => Enabled ? MatchWindowText.Label : MatchWindowText.RefusedLabel;
    public string ToolTip => MatchWindowText.ToolTip(Enabled);
}

/// <summary>Window state survives reconnects. Each attachment observes exactly one RFB session on the UI thread.</summary>
internal sealed partial class ViewerViewModel : ObservableObject
{
    private WindowResolution resolution = new(default);
    private RfbSession? attached;
    private Action? unsubscribe;
    private CancellationToken stopping;

    internal ViewerViewModel(Settings settings) => Match =
        new(settings.AllowDisplayResize, true, settings.Resolution == DesktopResolution.MatchWindow);

    [ObservableProperty]
    public partial MatchWindowState Match { get; private set; }
    public DesktopSize Current => resolution.Current;
    [ObservableProperty]
    public partial bool HasMultipleDisplays { get; private set; }

    public event Action? MatchRefused;
    public event Action? VideoStopped;
    public event Action<int, int>? FitRequested;
    public event Action? ResizeExpected;
    public event Action<Exception>? ResizeFailed;

    public void SelectMatch(bool value)
    {
        if (!Match.Visible || !Match.Enabled) return;
        if (value) resolution.ResetRequest();
        Match = Match with { Checked = value };
    }

    // Only an announcement without ports means the Mac declined High Performance mode.
    internal static bool Refused(MediaSession media) =>
        media is { State: MediaState.Unavailable, EndReason: MediaEndReason.NoPorts };

    internal void ObserveAvailability(MediaSession media)
    {
        bool enabled = !Refused(media);
        if (Match.Enabled == enabled) return;
        Match = Match with { Enabled = enabled };
        if (!enabled && Match.Checked) MatchRefused?.Invoke();
    }

    public void Attach(RfbSession session, DesktopSize desktop, bool allowResize, bool fitFirstLayout,
        Action<Action> post, CancellationToken stopping)
    {
        Detach();
        this.stopping = stopping;
        attached = session;
        resolution = new(desktop);
        Match = new(allowResize, true, allowResize && Match.Checked);

        void Dispatch(Action update) => post(() =>
        {
            if (attached == session && !stopping.IsCancellationRequested) update();
        });

        void Confirm(DisplayLayout layout)
        {
            var region = session.SessionDisplay(layout);
            if (!session.DisplayRequestPending) resolution.Confirm(DesktopSize.From(region));
            HasMultipleDisplays = layout.HasMultipleDisplays;
            if (!fitFirstLayout) return;
            fitFirstLayout = false;
            // The first RFB layout can describe the combined framebuffer while selection is pending.
            var pixels = layout.Displays.FirstOrDefault(d => d.Id == region.DisplayId)?.ScaledBounds ?? region.Pixels;
            FitRequested?.Invoke(pixels.Width, pixels.Height);
        }

        void LayoutChanged(DisplayLayout layout) => Dispatch(() =>
        {
            Confirm(layout);
            SendResize();
        });
        void Settled() => Dispatch(() =>
        {
            resolution.Settled(session.DisplayRequestPending);
            SendResize();
        });
        void Reconfirm()
        {
            if (!session.DisplayRequestPending && session.Layout is { } current) Confirm(current);
            SendResize();
        }

        MediaSession? observed = null;
        Action<MediaState>? stateChanged = null;
        void MediaStarted(MediaSession media) => Dispatch(() =>
        {
            if (media != session.Media || media == observed) return;
            if (observed is not null) observed.StateChanged -= stateChanged;
            observed = media;
            stateChanged = state => Dispatch(() =>
            {
                if (media != session.Media) return;
                if (state == MediaState.Failed) VideoStopped?.Invoke();
                Reconfirm();
            });
            media.StateChanged += stateChanged;
            ObserveAvailability(media);
            Reconfirm();
        });

        session.LayoutChanged += LayoutChanged;
        session.MediaStarted += MediaStarted;
        session.MediaOrDisplaySettled += Settled;
        unsubscribe = () =>
        {
            session.LayoutChanged -= LayoutChanged;
            session.MediaStarted -= MediaStarted;
            session.MediaOrDisplaySettled -= Settled;
            if (observed is not null) observed.StateChanged -= stateChanged;
        };
        if (session.Layout is { } initial) Confirm(initial);
        if (session.Media is { } media) MediaStarted(media);
    }

    public void Detach()
    {
        if (attached?.Layout is { } last) resolution.Confirm(DesktopSize.From(attached.SessionDisplay(last)));
        attached = null;
        unsubscribe?.Invoke();
        unsubscribe = null;
        HasMultipleDisplays = false;
    }

    // Clear the previous target immediately. The UI timer supplies a new one once placement settles.
    public bool WindowChanged(bool placing)
    {
        resolution.Desired = null;
        return !placing && Match.Active && attached is not null;
    }

    public void WindowSettled(DesktopSize? size)
    {
        resolution.Desired = size;
        SendResize();
    }

    private async void SendResize()
    {
        if (!Match.Active || attached is not { } session || stopping.IsCancellationRequested) return;
        if (resolution.TakeRequest(session.IsMediaBusy || session.DisplayRequestPending) is not { } size) return;
        ResizeExpected?.Invoke();
        try
        {
            await session.SetDisplaySizeAsync(size.RenderWidth, size.RenderHeight,
                size.LogicalWidth, size.LogicalHeight, stopping);
        }
        catch (Exception error)
        {
            if (attached == session && !stopping.IsCancellationRequested) ResizeFailed?.Invoke(error);
        }
    }
}
