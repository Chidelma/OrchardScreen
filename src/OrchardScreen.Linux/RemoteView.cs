using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OrchardScreen.Client;
using OrchardScreen.Viewer.Input;
using OrchardScreen.Viewer.Rendering;

namespace OrchardScreen.Linux;

/// <summary>Draws the Mac's framebuffer and sends the keyboard, pointer and wheel to the Mac. Framebuffer updates
/// arrive on the session's reader thread; they are copied into a staging buffer there and into the picture on the
/// UI thread, once per rendered frame however many updates arrived.</summary>
internal sealed class RemoteView : Control
{
    private const int WheelNotch = 120;
    // Linux desktops scroll three lines per wheel notch by default.
    private const int LinesPerNotch = 3;

    private readonly Lock gate = new();
    private readonly KeyboardState keys = new();
    private readonly WheelAccumulator wheel = new();
    private readonly DispatcherTimer modifierTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private RfbSession? session;
    private InputSender? sender;
    private Action? detachEvents;
    private byte[]? staging;
    private int stagingWidth, stagingHeight;
    private Rectangle? dirty;
    private bool flushPosted;
    private WriteableBitmap? picture;
    private WriteableBitmap? cursorBitmap;
    private ScaleMode scale;
    private PointerButtons buttons;
    private int lastX, lastY;
    private PresentationRegion lastRegion;

    public ModifierLayout Modifiers { get; set; }

    public ScaleMode Scale
    {
        get => scale;
        set
        {
            scale = value;
            InvalidateVisual();
        }
    }

    /// <summary>A viewer shortcut (Ctrl+Alt+Shift with F, M, G or P) that stays on this PC.</summary>
    public event Action<LocalCommand>? LocalCommand;

    public RemoteView()
    {
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        modifierTimer.Tick += (_, _) =>
        {
            modifierTimer.Stop();
            keys.FlushModifiers(SendKey);
        };
        keys.PrefixTimerChanged += restart =>
        {
            modifierTimer.Stop();
            if (restart) modifierTimer.Start();
        };
    }

    public void Attach(RfbSession next)
    {
        session = next;
        sender = new InputSender(next, () => Region);
        void Frame(FrameUpdate update) => Copy(update);
        void CursorShape(CursorShape shape) => Dispatcher.UIThread.Post(() => { if (session == next) SetCursor(shape); });
        void Layout(DisplayLayout layout) => Dispatcher.UIThread.Post(InvalidateVisual);
        next.FrameUpdated += Frame;
        next.CursorChanged += CursorShape;
        next.LayoutChanged += Layout;
        detachEvents = () =>
        {
            next.FrameUpdated -= Frame;
            next.CursorChanged -= CursorShape;
            next.LayoutChanged -= Layout;
        };
    }

    /// <summary>Releases held keys and buttons while the connection can still send them, then stops sending.</summary>
    public void Detach()
    {
        detachEvents?.Invoke();
        detachEvents = null;
        ReleaseInput();
        modifierTimer.Stop();
        sender?.Dispose();
        sender = null;
        session = null;
        Cursor = null;
    }

    /// <summary>The part of the framebuffer this session shows, in pixels and in logical desktop points.</summary>
    private PresentationRegion Region
    {
        get
        {
            int width, height;
            lock (gate) (width, height) = (stagingWidth, stagingHeight);
            if (session?.Layout?.FramebufferRegion is { LogicalWidth: > 0, LogicalHeight: > 0 } region &&
                region.Pixels is { X: >= 0, Y: >= 0, Width: > 0, Height: > 0 } pixels &&
                pixels.X + pixels.Width <= width && pixels.Y + pixels.Height <= height)
                return region;
            return new(new(0, 0, width, height), width, height);
        }
    }

    private double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private Viewport View()
    {
        var region = Region;
        float dpi = (float)RenderScaling;
        return Viewport.Create(SurfaceSize.FromDips(Bounds.Width, Bounds.Height, dpi, dpi), region, scale, 0, 0,
            (region.Pixels.Width, region.Pixels.Height));
    }

    private void Copy(FrameUpdate update)
    {
        var framebuffer = update.Framebuffer;
        var source = framebuffer.Bgra.Span;
        lock (gate)
        {
            if (staging is null || stagingWidth != framebuffer.Width || stagingHeight != framebuffer.Height)
            {
                staging = new byte[framebuffer.Width * framebuffer.Height * 4];
                (stagingWidth, stagingHeight) = (framebuffer.Width, framebuffer.Height);
                source[..staging.Length].CopyTo(staging);
                dirty = new(0, 0, stagingWidth, stagingHeight);
            }
            else
            {
                foreach (var region in update.Regions)
                    if (ClipToPicture(region, stagingWidth, stagingHeight) is { } area)
                    {
                        CopyRows(source, staging, stagingWidth, area);
                        dirty = dirty is { } known ? Union(known, area) : area;
                    }
            }
            if (flushPosted || dirty is null) return;
            flushPosted = true;
        }
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    private void Flush()
    {
        lock (gate)
        {
            flushPosted = false;
            if (staging is null || dirty is not { } area) return;
            var size = new PixelSize(stagingWidth, stagingHeight);
            if (picture is null || picture.PixelSize != size)
            {
                picture?.Dispose();
                picture = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                area = new(0, 0, size.Width, size.Height);
            }
            using (var buffer = picture.Lock())
            {
                for (int y = area.Y; y < area.Y + area.Height; y++)
                    Marshal.Copy(staging, (y * stagingWidth + area.X) * 4, buffer.Address + y * buffer.RowBytes + area.X * 4, area.Width * 4);
            }
            dirty = null;
        }
        InvalidateVisual();
    }

    private static Rectangle? ClipToPicture(Rectangle r, int width, int height)
    {
        int left = Math.Max(0, r.X), top = Math.Max(0, r.Y);
        int right = Math.Min(width, r.X + r.Width), bottom = Math.Min(height, r.Y + r.Height);
        return right > left && bottom > top ? new(left, top, right - left, bottom - top) : null;
    }

    private static Rectangle Union(Rectangle a, Rectangle b)
    {
        int left = Math.Min(a.X, b.X), top = Math.Min(a.Y, b.Y);
        return new(left, top, Math.Max(a.X + a.Width, b.X + b.Width) - left, Math.Max(a.Y + a.Height, b.Y + b.Height) - top);
    }

    private static void CopyRows(ReadOnlySpan<byte> source, byte[] target, int width, Rectangle area)
    {
        for (int y = area.Y; y < area.Y + area.Height; y++)
        {
            int offset = (y * width + area.X) * 4;
            source.Slice(offset, area.Width * 4).CopyTo(target.AsSpan(offset));
        }
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (picture is null) return;
        var view = View();
        if (view.Scale <= 0) return;
        double dpi = RenderScaling;
        var pixels = view.Region.Pixels;
        context.DrawImage(picture, new Rect(pixels.X, pixels.Y, pixels.Width, pixels.Height),
            new Rect(view.Left / dpi, view.Top / dpi, view.DrawWidth / dpi, view.DrawHeight / dpi));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
        Pointer(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e) => Pointer(e);

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        e.Handled = true;
        Pointer(e);
        if (buttons == PointerButtons.None) e.Pointer.Capture(null);
    }

    private void Pointer(PointerEventArgs e)
    {
        if (sender is null) return;
        var point = e.GetCurrentPoint(this);
        var next = Buttons(point.Properties);
        var view = View();
        // A held button keeps its drag on the Mac even outside the picture, so a release always arrives.
        bool held = next != PointerButtons.None || buttons != PointerButtons.None;
        if (!view.Map(point.Position.X, point.Position.Y, clamp: held, out int x, out int y)) return;
        if (next != buttons) keys.FlushModifiers(SendKey);
        sender.Queue.Add(InputMessage.Pointer(x, y, next, move: next == buttons) with { Region = view.Region });
        (buttons, lastX, lastY, lastRegion) = (next, x, y, view.Region);
    }

    private static PointerButtons Buttons(PointerPointProperties properties) =>
        (properties.IsLeftButtonPressed ? PointerButtons.Left : 0) |
        (properties.IsRightButtonPressed ? PointerButtons.Right : 0) |
        (properties.IsMiddleButtonPressed ? PointerButtons.Middle : 0);

    /// <summary>Avalonia gives wheel notches as ±1 and touchpad motion as fractions; positive X means left.
    /// The shared accumulator takes Windows-style deltas of 120 per notch, positive for up and right.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        e.Handled = true;
        if (sender is null) return;
        var position = e.GetPosition(this);
        var view = View();
        if (!view.Map(position.X, position.Y, clamp: false, out int x, out int y)) return;
        bool touchpad = e.Delta.X % 1 != 0 || e.Delta.Y % 1 != 0;
        var vertical = wheel.Add((int)Math.Round(e.Delta.Y * WheelNotch), LinesPerNotch, horizontal: false, touchpad);
        var horizontal = wheel.Add((int)Math.Round(-e.Delta.X * WheelNotch), LinesPerNotch, horizontal: true, touchpad);
        foreach (var scroll in new[] { vertical, horizontal })
            if (scroll is { } delta) sender.Queue.Add(InputMessage.Wheel(x, y, buttons, delta) with { Region = view.Region });
    }

    protected override void OnKeyDown(KeyEventArgs e) => Key(e, down: true);
    protected override void OnKeyUp(KeyEventArgs e) => Key(e, down: false);

    private void Key(KeyEventArgs e, bool down)
    {
        int code = KeyCodes.Set1(e.PhysicalKey);
        if (code == 0 || sender is null) return;
        e.Handled = true;
        if (keys.Change(code, down, Modifiers, SendKey, buttons != PointerButtons.None) is { } command) LocalCommand?.Invoke(command);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseInput();
    }

    /// <summary>Releases every key and button the Mac thinks is held, e.g. when the window loses focus.</summary>
    public void ReleaseInput()
    {
        keys.Blur(SendKey);
        wheel.Clear();
        if (buttons != PointerButtons.None && sender is not null)
            sender.Queue.Add(InputMessage.Pointer(lastX, lastY, PointerButtons.None) with { Region = lastRegion });
        buttons = PointerButtons.None;
    }

    private void SendKey(uint symbol, bool down) => sender?.Queue.Add(InputMessage.Key(symbol, down));

    /// <summary>The Mac draws no pointer into the framebuffer; it sends the pointer image with straight alpha.</summary>
    private void SetCursor(CursorShape shape)
    {
        var r = shape.Geometry;
        if (r.Width <= 0 || r.Height <= 0 || shape.Bgra.Length < r.Width * r.Height * 4)
        {
            Cursor = new Cursor(StandardCursorType.None);
            return;
        }
        var bitmap = new WriteableBitmap(new PixelSize(r.Width, r.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var buffer = bitmap.Lock())
        {
            byte[] pixels = shape.Bgra.ToArray();
            for (int y = 0; y < r.Height; y++)
                Marshal.Copy(pixels, y * r.Width * 4, buffer.Address + y * buffer.RowBytes, r.Width * 4);
        }
        Cursor = new Cursor(bitmap, new PixelPoint(Math.Clamp(r.X, 0, r.Width - 1), Math.Clamp(r.Y, 0, r.Height - 1)));
        cursorBitmap?.Dispose();
        cursorBitmap = bitmap;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        picture?.Dispose();
        picture = null;
        cursorBitmap?.Dispose();
        cursorBitmap = null;
    }
}
