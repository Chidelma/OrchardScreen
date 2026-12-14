namespace OrchardScreen.Desktop.Display;

// Owned by the UI thread. A 0x451 may select a different size from the request.
internal sealed class WindowResolution(DesktopSize initial)
{
    private DesktopSize lastRequested = initial;
    private bool awaitingLayout;
    internal DesktopSize Current { get; private set; } = initial;
    internal DesktopSize? Desired { get; set; }

    internal void Confirm(DesktopSize accepted)
    {
        Current = accepted;
        awaitingLayout = false;
    }

    // The server can settle a request without supplying usable geometry. In that case there is
    // no LayoutChanged event. A queued event must not release a newer request that is still pending.
    internal void Settled(bool requestPending)
    {
        if (!requestPending) awaitingLayout = false;
    }

    internal void ResetRequest()
    {
        if (!awaitingLayout) lastRequested = Current;
    }

    internal DesktopSize? TakeRequest(bool mediaBusy)
    {
        if (awaitingLayout || mediaBusy || Desired is not { } size || size == lastRequested || size == Current)
            return null;
        awaitingLayout = true;
        return lastRequested = size;
    }
}
