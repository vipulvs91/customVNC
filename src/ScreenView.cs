using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace CustomVnc;

// Paints the remote screen, and turns this computer's mouse and keys into RFB events.
class ScreenView : Control
{
    public RfbClient? Client;
    public bool SwapCtrlAndWin = true;
    public Action FullScreenKey = () => { };

    static readonly bool OnMac = OperatingSystem.IsMacOS();
    RemoteScreen? screen;
    WriteableBitmap? bitmap;
    readonly List<Area> changed = new();      // areas to copy to the bitmap; also used as the lock
    bool flushWaiting;
    readonly Dictionary<(Key, PhysicalKey), uint> held = new();   // keys that are down now
    int buttons;
    double wheelY, wheelX;

    public ScreenView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Dot;
    }

    // ---- Painting

    public void SetScreen(RemoteScreen? next)
    {
        lock (changed) changed.Clear();
        if (next == null) Cursor = Dot;
        screen = next;
        bitmap?.Dispose();
        bitmap = next == null ? null
            : new WriteableBitmap(new PixelSize(next.Width, next.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        if (next != null) ScreenUpdated(new Area(0, 0, next.Width, next.Height));
        InvalidateVisual();
    }

    // May be called on any thread. Many changes in quick succession are copied and painted together.
    public void ScreenUpdated(Area area)
    {
        lock (changed)
        {
            changed.Add(area);
            if (flushWaiting) return;
            flushWaiting = true;
        }
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    public long PaintTicks;     // time spent copying and painting, for the toolbar

    void Flush()
    {
        long started = Stopwatch.GetTimestamp();
        Area[] areas;
        lock (changed) { areas = changed.ToArray(); changed.Clear(); flushWaiting = false; }
        if (screen == null || bitmap == null) return;
        using (ILockedFramebuffer target = bitmap.Lock())
            foreach (Area a in areas)
            {
                // An area can belong to a screen size that has just been replaced.
                if (a.X + a.Width > screen.Width || a.Y + a.Height > screen.Height) continue;
                for (int y = a.Y; y < a.Y + a.Height; y++)
                    Marshal.Copy(screen.Pixels, y * screen.Width + a.X, target.Address + y * target.RowBytes + a.X * 4, a.Width);
            }
        PaintTicks += Stopwatch.GetTimestamp() - started;
        InvalidateVisual();
    }

    // Two displays arrive as one wide (or tall) picture. Part picks what to show:
    // 0 = everything, 1 = the left or top half, 2 = the right or bottom half.
    public int Part;

    public bool HasTwoDisplays => screen != null && (screen.Width > screen.Height * 5 / 2 || screen.Height > screen.Width);

    public bool HasScreen => screen != null;

    public PixelRect Shown
    {
        get
        {
            int w = screen!.Width, h = screen.Height;
            if (Part == 0 || !HasTwoDisplays) return new PixelRect(0, 0, w, h);
            return w > h ? new PixelRect(Part == 1 ? 0 : w / 2, 0, w / 2, h) : new PixelRect(0, Part == 1 ? 0 : h / 2, w, h / 2);
        }
    }

    // Where the shown part sits in this control: as large as fits, centred.
    Rect Target()
    {
        PixelRect from = Shown;
        double scale = Math.Min(Bounds.Width / from.Width, Bounds.Height / from.Height);
        double w = from.Width * scale, h = from.Height * scale;
        return new Rect(Math.Floor((Bounds.Width - w) / 2), Math.Floor((Bounds.Height - h) / 2), w, h);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (screen == null || bitmap == null) return;
        Rect to = Target();
        PixelRect from = Shown;
        double devicePixels = to.Width * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        var quality = Math.Abs(devicePixels - from.Width) < 1 ? BitmapInterpolationMode.None : BitmapInterpolationMode.MediumQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = quality }))
            context.DrawImage(bitmap, new Rect(from.X, from.Y, from.Width, from.Height), to);
    }

    // Shows the remote pointer's shape as this computer's own pointer, which follows the mouse without delay.
    public void SetPointer(int[] pixels, int w, int h, int hotX, int hotY)
    {
        if (w < 1 || h < 1 || Array.TrueForAll(pixels, p => p == 0)) { Cursor = Dot; return; }
        var shape = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer f = shape.Lock())
            for (int y = 0; y < h; y++) Marshal.Copy(pixels, y * w, f.Address + y * f.RowBytes, w);
        Cursor = new Cursor(shape, new PixelPoint(Math.Min(hotX, w - 1), Math.Min(hotY, h - 1)));
    }

    // Used while the server hasn't sent a pointer shape. It then usually draws the pointer into the
    // picture itself, so ours is only a dot.
    static readonly Cursor Dot = DotCursor();

    static Cursor DotCursor()
    {
        // Black with a white edge, so it shows on any background.
        var dot = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer f = dot.Lock())
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    int d = (x - 8) * (x - 8) + (y - 8) * (y - 8);
                    Marshal.WriteInt32(f.Address + y * f.RowBytes + x * 4, d <= 3 ? unchecked((int)0xff000000) : d <= 9 ? -1 : 0);
                }
        return new Cursor(dot, new PixelPoint(8, 8));
    }

    // ---- Mouse

    void Pointer(PointerEventArgs e, int extra = 0)
    {
        e.Handled = true;
        if (Client == null || screen == null || Bounds.Width < 1 || Bounds.Height < 1) return;
        Rect to = Target();
        PixelRect from = Shown;
        Point p = e.GetPosition(this);
        int x = from.X + (int)((p.X - to.X) * from.Width / to.Width), y = from.Y + (int)((p.Y - to.Y) * from.Height / to.Height);
        Client.SendPointer(Math.Clamp(x, from.X, from.Right - 1), Math.Clamp(y, from.Y, from.Bottom - 1), buttons | extra);
    }

    void ReadButtons(PointerEventArgs e)
    {
        PointerPointProperties p = e.GetCurrentPoint(this).Properties;
        buttons = (p.IsLeftButtonPressed ? 1 : 0) | (p.IsMiddleButtonPressed ? 2 : 0) | (p.IsRightButtonPressed ? 4 : 0);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) { Focus(); ReadButtons(e); Pointer(e); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { ReadButtons(e); Pointer(e); }
    protected override void OnPointerMoved(PointerEventArgs e) { ReadButtons(e); Pointer(e); }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        // RFB treats the wheel as buttons: 4 up, 5 down, 6 left, 7 right, one click per notch.
        // Trackpads send small fractions, so add them up until they make a notch.
        wheelY += e.Delta.Y;
        wheelX += e.Delta.X;
        for (; Math.Abs(wheelY) >= 1; wheelY -= Math.Sign(wheelY)) { Pointer(e, wheelY > 0 ? 8 : 16); Pointer(e); }
        for (; Math.Abs(wheelX) >= 1; wheelX -= Math.Sign(wheelX)) { Pointer(e, wheelX > 0 ? 32 : 64); Pointer(e); }
        e.Handled = true;
    }

    // ---- Keyboard

    new bool Holding(uint keysym) => held.ContainsValue(keysym);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        e.Handled = true;
        if (Client == null) return;
        bool macFullScreen = OnMac && e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Control);
        if (e.Key == Key.F11 || macFullScreen) { ReleaseAll(); FullScreenKey(); return; }

        var id = (e.Key, e.PhysicalKey);
        uint key = Keys.Modifier(e.Key, OnMac, SwapCtrlAndWin);
        if (key != 0)
        {
            if (held.TryAdd(id, key)) Client.SendKey(key, true);
            return;
        }
        bool shortcut = Holding(Keys.Command) || Holding(Keys.Control) || Holding(Keys.Option);
        if (!held.TryGetValue(id, out key)) key = Keys.Lookup(e.Key, e.PhysicalKey, e.KeySymbol, Holding(Keys.Shift), shortcut);
        if (key == 0) return;
        Client.SendKey(key, true);     // sent again while the key repeats
        // macOS doesn't report the release of a key pressed together with Command, so release it now.
        if (OnMac && Holding(Keys.Command)) Client.SendKey(key, false);
        else held[id] = key;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        e.Handled = true;
        // Release exactly what was pressed, even if Shift changed in between.
        if (held.Remove((e.Key, e.PhysicalKey), out uint key)) Client?.SendKey(key, false);
    }

    // The Windows key, from WindowsKeyHook.
    public void WindowsKey(bool down)
    {
        var id = (Key.LWin, PhysicalKey.MetaLeft);
        uint key = Keys.Modifier(Key.LWin, OnMac, SwapCtrlAndWin);
        if (down) { if (held.TryAdd(id, key)) Client?.SendKey(key, true); }
        else if (held.Remove(id, out key)) Client?.SendKey(key, false);
    }

    // Called when the window loses focus, so that no key stays stuck down on the remote computer.
    public void ReleaseAll()
    {
        foreach (uint key in held.Values) Client?.SendKey(key, false);
        held.Clear();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e) { ReleaseAll(); base.OnLostFocus(e); }

    // Types text key by key, which works in any app and even on the login screen.
    public static void TypeText(RfbClient client, string text)
    {
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            uint key = Keys.FromChar(c);
            if (key == 0) continue;
            bool shift = Keys.NeedsShift(c);
            if (shift) client.SendKey(Keys.Shift, true);
            client.SendKey(key, true);
            client.SendKey(key, false);
            if (shift) client.SendKey(Keys.Shift, false);
        }
    }
}
