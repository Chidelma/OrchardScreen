using System.Diagnostics;

namespace OrchardScreen.Desktop.Rendering;

/// <summary>A rectangle on the drawing surface, in device pixels.</summary>
internal readonly record struct PictureRect(double Left, double Top, double Width, double Height)
{
    public static PictureRect Of(Viewport view) => new(view.Left, view.Top, view.DrawWidth, view.DrawHeight);

    public static PictureRect Lerp(PictureRect from, PictureRect to, double amount) => new(
        from.Left + (to.Left - from.Left) * amount, from.Top + (to.Top - from.Top) * amount,
        from.Width + (to.Width - from.Width) * amount, from.Height + (to.Height - from.Height) * amount);

    /// <summary>A picture of this rectangle's size, scaled to fit the surface and centred on it.</summary>
    public PictureRect FitInto(SurfaceSize surface)
    {
        if (Width <= 0 || Height <= 0 || surface.Width <= 0 || surface.Height <= 0) return default;
        double scale = Math.Min(surface.Width / Width, surface.Height / Height);
        double width = Width * scale, height = Height * scale;
        return new(Math.Floor((surface.Width - width) / 2), Math.Floor((surface.Height - height) / 2), width, height);
    }
}

internal enum TransitionStage
{
    /// <summary>Draw the current picture as usual.</summary>
    None,
    /// <summary>Draw only the snapshot of the old picture, at <see cref="TransitionFrame.Rect"/>: the new picture isn't ready yet.</summary>
    Hold,
    /// <summary>Draw the snapshot, then the new picture over it at <see cref="TransitionFrame.Opacity"/>, both at
    /// <see cref="TransitionFrame.Rect"/>.</summary>
    Morph,
}

/// <param name="Capture">After drawing, copy the picture at its view rectangle: it is the snapshot a later resize
/// starts from.</param>
/// <param name="Animating">Keep presenting every refresh: the frame depends on the time.</param>
internal readonly record struct TransitionFrame(TransitionStage Stage, PictureRect Rect, double Opacity, bool Capture, bool Animating);

/// <summary>Smooths Match window resizes. While the window is being resized the renderer keeps a snapshot of the
/// picture. When the Mac's picture changes shape, the snapshot stays on screen until the new picture is ready, then
/// both stretch from the old rectangle to the new one while the new picture fades in, like a screen rotation.
/// Only the render thread calls <see cref="Next"/>; <see cref="Expect"/> may be called from any thread.</summary>
internal sealed class ResizeTransition
{
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(250);
    /// <summary>How long a resize request keeps snapshots coming, so a slow answer from the Mac still finds one.</summary>
    internal static readonly TimeSpan ExpectFor = TimeSpan.FromSeconds(4);
    /// <summary>The longest the old picture stands in for a new one that hasn't arrived.</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(2);

    private long expectedUntil;
    private int animate = 1;
    private (int Width, int Height)? snapshotShape;
    private PictureRect snapshotRect;
    private long holdSince, morphSince;
    private bool holding, morphing;

    /// <summary>A resize is coming: keep a snapshot of the picture for the next <see cref="ExpectFor"/>.
    /// With <paramref name="animate"/> false (the system's reduce motion setting) the new picture replaces
    /// the old one without the morph, but the old one still holds until it's ready.</summary>
    public void Expect(long now, bool animate)
    {
        Volatile.Write(ref this.animate, animate ? 1 : 0);
        Volatile.Write(ref expectedUntil, now + Ticks(ExpectFor));
    }

    /// <summary>The snapshot the renderer copied after the last frame Next asked to capture.</summary>
    public void Captured((int Width, int Height) shape, PictureRect rect)
    {
        snapshotShape = shape;
        snapshotRect = rect;
    }

    /// <summary>True while the renderer should keep its snapshot texture.</summary>
    public bool HasSnapshot => snapshotShape.HasValue;

    /// <param name="shape">The size of the picture this frame would show.</param>
    /// <param name="ready">Whether that picture holds real pixels yet, not a blank or stale stand-in while the Mac
    /// restarts video. Only a ready picture is captured, and a picture that isn't ready never replaces the snapshot.</param>
    /// <param name="view">Where that picture goes; <see cref="ScaleMode.Actual"/> never animates.</param>
    public TransitionFrame Next(long now, (int Width, int Height) shape, bool ready, Viewport view, ScaleMode mode)
    {
        var target = PictureRect.Of(view);
        if (morphing) return Morph(now, target);
        bool expected = now < Volatile.Read(ref expectedUntil);
        if (snapshotShape is not { } old || mode == ScaleMode.Actual)
        {
            if (!expected || mode == ScaleMode.Actual) snapshotShape = null;
            return Plain(target, capture: expected && ready && mode == ScaleMode.Fit);
        }
        var from = snapshotRect.FitInto(view.Surface);
        if (!ready)
        {
            if (!holding) (holding, holdSince) = (true, now);
            if (now - holdSince < Ticks(HoldLimit)) return new(TransitionStage.Hold, from, 0, Capture: false, Animating: true);
            return Finish(target);
        }
        // The same picture size, after no hold: the window is still being dragged, or the Mac kept its size.
        if (old == shape && !holding)
        {
            if (!expected) snapshotShape = null;
            return Plain(target, capture: expected);
        }
        holding = false;
        Volatile.Write(ref expectedUntil, 0);
        if (Volatile.Read(ref animate) == 0) return Finish(target);
        (morphing, morphSince, snapshotRect) = (true, now, from);
        return Morph(now, target);
    }

    private static TransitionFrame Plain(PictureRect target, bool capture) =>
        new(TransitionStage.None, target, 1, capture, Animating: false);

    private TransitionFrame Morph(long now, PictureRect target)
    {
        double progress = Math.Clamp((double)(now - morphSince) / Ticks(Duration), 0, 1);
        if (progress >= 1) return Finish(target);
        double eased = 1 - Math.Pow(1 - progress, 3);
        return new(TransitionStage.Morph, PictureRect.Lerp(snapshotRect, target, eased), eased, Capture: false, Animating: true);
    }

    private TransitionFrame Finish(PictureRect target)
    {
        (snapshotShape, holding, morphing) = (null, false, false);
        return Plain(target, capture: false);
    }

    private static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);
}
