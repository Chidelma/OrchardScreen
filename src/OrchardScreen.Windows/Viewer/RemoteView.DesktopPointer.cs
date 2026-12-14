using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Desktop.Resources;
using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows;

public sealed partial class RemoteView
{
    private readonly Canvas cursorLayer = new() { IsHitTestVisible = false };
    private readonly Image cursorImage = new() { Visibility = Visibility.Collapsed };
    private readonly DesktopPointer desktopPointer = new();
    private RelativeMouse? relativeMouse;
    private PointerWarp? lastWarp;
    private CursorShape? cursorShape;
    private uint? desktopContact;
    internal bool DesktopPointerActive => desktopPointer.Active;
    internal bool ShowingVideo => renderer?.ShowingVideo == true;
    internal event Action<string?>? DesktopPointerStopped;

    private nint WindowHandle => Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private Rectangle ClipBounds(Viewport view, out double originX, out double originY)
    {
        var offset = picture.TransformToVisual(null).TransformPoint(default);
        var origin = RelativeMouse.ClientOrigin(WindowHandle);
        originX = origin.X + offset.X * view.Surface.DpiX;
        originY = origin.Y + offset.Y * view.Surface.DpiY;
        int left = (int)Math.Ceiling(originX + Math.Max(0, view.Left));
        int top = (int)Math.Ceiling(originY + Math.Max(0, view.Top));
        int right = (int)Math.Floor(originX + Math.Min(view.Surface.Width, view.Left + view.DrawWidth));
        int bottom = (int)Math.Floor(originY + Math.Min(view.Surface.Height, view.Top + view.DrawHeight));
        return new(left, top, right - left, bottom - top);
    }

    internal bool StartDesktopPointer()
    {
        var view = InputView;
        var display = session?.Layout?.Displays.FirstOrDefault(d => d.Id == view.Region.DisplayId);
        if (display == null || !ShowingVideo || view.Scale <= 0 || keyboard?.IsForeground != true) return false;
        var clip = ClipBounds(view, out double originX, out double originY);
        if (clip.Width <= 0 || clip.Height <= 0) return false;
        var start = RelativeMouse.Position;
        ReleasePointer();
        relativeMouse = new RelativeMouse(WindowHandle, clip, DesktopMotion);
        // Live: neither ShowCursor, a transparent ProtectedCursor nor owning WM_SETCURSOR hid the Windows
        // pointer, so it stays visible at the anchor while the overlay shows the Mac pointer.
        picture.SetCursor(null);
        try
        {
            RememberWarp(view, originX, originY);
            sender!.Queue.Add(desktopPointer.Start(display.GlobalBounds, view, start.X - originX, start.Y - originY));
            dragGeneration++;
            drop?.Leave();
            picture.AllowDrop = false;
            SetOverlayShape();
            UpdatePointerClip();
        }
        catch (Exception error) { StopDesktopPointer(error.Message); }
        return DesktopPointerActive;
    }

    private void DesktopMotion(int dx, int dy)
    {
        var view = InputView;
        if (!DesktopPointerActive || !ShowingVideo || view.DrawWidth <= 0 ||
            session?.Layout is not { HasMultipleDisplays: true } layout) return;
        DrainKeys();
        if (!DesktopPointerActive) return;
        keys.FlushModifiers(SendKey);
        sender?.Queue.Add(desktopPointer.Move(layout, dx, dy, view.Region.LogicalWidth / view.DrawWidth));
        UpdateOverlay(view);
    }

    private void SampleDesktopPointer()
    {
        try { relativeMouse?.Sample(); }
        catch (Exception error) { StopDesktopPointer(error.Message); }
    }

    private void RememberWarp(Viewport view, double originX, double originY)
    {
        var anchor = relativeMouse!.Anchor;
        lastWarp = new(anchor.X - originX, anchor.Y - originY, view.Surface.DpiX, view.Surface.DpiY);
    }

    internal void UpdatePointerClip()
    {
        if (relativeMouse == null) return;
        try { UpdateCapturedArea(); }
        catch (Exception error) { StopDesktopPointer(error.Message); }
    }

    private void UpdateCapturedArea()
    {
        if (relativeMouse == null || XamlRoot == null) return;
        if (!ShowingVideo)
        {
            StopDesktopPointer(Strings.ViewerPointerVideoStopped);
            return;
        }
        var view = InputView;
        if (view.Scale <= 0) { cursorImage.Visibility = Visibility.Collapsed; return; }
        var clip = ClipBounds(view, out double originX, out double originY);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        relativeMouse.SetBounds(clip);
        RememberWarp(view, originX, originY);
        cursorLayer.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(
            (clip.X - originX) / view.Surface.DpiX, (clip.Y - originY) / view.Surface.DpiY,
            clip.Width / view.Surface.DpiX, clip.Height / view.Surface.DpiY) };
        UpdateOverlay(view);
    }

    private void SetOverlayShape()
    {
        cursorImage.Source = cursorShape is { Bgra.IsEmpty: false } shape ? CursorCache.Overlay(shape) : null;
        UpdateOverlay(InputView);
    }

    private void UpdateOverlay(Viewport view)
    {
        var pos = desktopPointer.Position;
        var display = session?.Layout?.Displays.FirstOrDefault(d => d.Id == view.Region.DisplayId);
        if (display == null || view.Scale <= 0 || cursorImage.Source == null || cursorShape == null ||
            pos.X < display.GlobalBounds.X || pos.X >= display.GlobalBounds.X + display.GlobalBounds.Width ||
            pos.Y < display.GlobalBounds.Y || pos.Y >= display.GlobalBounds.Y + display.GlobalBounds.Height)
        {
            cursorImage.Visibility = Visibility.Collapsed;
            return;
        }
        var r = display.GlobalBounds;
        var shape = cursorShape.Geometry;
        double x = view.Left + (pos.X - r.X) * view.DrawWidth / r.Width;
        double y = view.Top + (pos.Y - r.Y) * view.DrawHeight / r.Height;
        double dpiX = view.Surface.DpiX, dpiY = view.Surface.DpiY;
        cursorImage.Width = shape.Width * view.Scale / dpiX;
        cursorImage.Height = shape.Height * view.Scale / dpiY;
        Canvas.SetLeft(cursorImage, (x - shape.X * view.Scale) / dpiX);
        Canvas.SetTop(cursorImage, (y - shape.Y * view.Scale) / dpiY);
        cursorImage.Visibility = Visibility.Visible;
    }

    private void ReleaseDesktopButtons()
    {
        desktopContact = null;
        if (desktopPointer.Buttons != 0) sender?.Queue.Add(desktopPointer.SetButtons(0));
    }

    internal void StopDesktopPointer(string? notice = null)
    {
        if (relativeMouse == null && !DesktopPointerActive) return;
        relativeMouse?.Dispose();
        relativeMouse = null;
        if (desktopPointer.Stop() is { } release) sender?.Queue.Add(release);
        desktopContact = null;
        picture.ReleasePointerCaptures();
        picture.SetCursor(showingRemote ? remoteCursor : null);
        picture.AllowDrop = true;
        wheel.Clear();
        cursorImage.Visibility = Visibility.Collapsed;
        DesktopPointerStopped?.Invoke(notice);
    }
}
