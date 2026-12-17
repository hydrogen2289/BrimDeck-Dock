using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BrimDeck;

// A part of the open panel that changes many times a second: the music page's current lyric line as its sweep moves. While
// the panel stands still (MainWindow.RowLayerOpen, the smooth mode only) its picture goes to the window's layer (RowLayer)
// instead of WPF, and the window composes no frame for it: each frame of the sweep made WPF fill and blend the page's surface
// under the line again and present the panel. The host element then draws only a clear rectangle (it still takes the pointer),
// and paint draws the picture here. Otherwise, and whenever the layer gives it up (the panel moves, a menu comes over it), the
// host draws itself as before. The gauges of the monitor page stay with WPF: on the layer they saved no processor time and
// cost 3 to 14 MB more in Task Manager (2026-12-14).
// The pictures that changed in one frame are drawn together at the end of it (Flush): each into its own rows of one bitmap, with
// one call into WPF's software renderer.
internal sealed class LayerPicture(UIElement host, Action<DrawingContext> paint)
{
    private readonly UIElement _host = host;
    private readonly Action<DrawingContext> _paint = paint;
    private RowPiece? _piece;
    private MainWindow? _owner;
    private bool _on, _pending;
    // Where the picture's rows start in the bitmap of the flush under way.
    private int _atlasY;
    // The color the picture stands on, drawn under it on the layer, or null (then the layer's picture is see-through).
    private SolidColorBrush? _ground;
    private static readonly Dictionary<Color, SolidColorBrush> Grounds = [];
    private static SolidColorBrush Ground(Color color)
    {
        if (Grounds.TryGetValue(color, out var brush)) return brush;
        brush = new SolidColorBrush(color);
        brush.Freeze();
        return Grounds[color] = brush;
    }
    // Whether the layer draws the picture.
    public bool On => _on;
    // Whether the host draws a clear rectangle in its place (once the layer's picture is surely on the screen).
    public bool HidesHost => _on && _wpfFrames == 0;
    private int _wpfFrames;
    private const int WpfFrames = 3;
    private static readonly List<LayerPicture> Waiting = [];
    private static void Counted(object? sender, EventArgs e)
    {
        for (int i = Waiting.Count - 1; i >= 0; i--)
        {
            var picture = Waiting[i];
            if (picture._wpfFrames > 0 && --picture._wpfFrames > 0) continue;
            Waiting.RemoveAt(i);
            if (picture._on) picture._host.InvalidateVisual();
        }
        if (Waiting.Count == 0) CompositionTarget.Rendering -= Counted;
    }

    // The picture changed (or the host was drawn, render: from its OnRender, which then draws the clear rectangle itself): true
    // while the layer takes it, which draws it at the end of the frame; false when the host is to draw it, which the host is
    // then asked to (once) if it was on the layer.
    public bool Show(bool render = false)
    {
        // A window that may not use the layer now (not the smooth mode, the panel moving) is not asked anything more.
        if (!_on && (_owner ??= Window.GetWindow(_host) as MainWindow)?.RowLayerOpen != true) return false;
        return Take(render);
    }

    private bool Take(bool render)
    {
        var size = _host.RenderSize;
        bool on = _host.IsVisible && size.Width > 0 && size.Height > 0
            && RowLayer.Place(_piece ??= new RowPiece(Lost, _ => Repaint()), _host, new Rect(size), 0, 0, RowSnap.Cover);
        if (!on)
        {
            // Place took the piece off the layer if it was there; WPF draws it again from this frame.
            if (_on) { _on = false; _wpfFrames = 0; if (!render) _host.InvalidateVisual(); }
#if MEM_BENCH
            Note($"refused {_host.GetType().Name} {RowLayer.LastRefusal}");
#endif
            return false;
        }
        if (!_on)
        {
            // Taken: the layer shows it now, before WPF draws the frame without it (RowLayer: the two lie on the same pixels
            // meanwhile, never neither), and both show the same picture. Over one opaque color (GroundOf) the layer's picture is
            // drawn on it and covers WPF's wholly; see-through, text drawn twice in one place looks bolder for that frame.
            _on = true;
            _ground = RowLayer.GroundOf(_host, new Rect(size)) is { } ground ? Ground(ground) : null;
#if MEM_BENCH
            Takes++; if (_ground is not null) Grounded++;
            Note($"take {_host.GetType().Name} ground {_ground is not null}");
#endif
            Queue();
            if (!s_flushing) { Flush(); RowLayer.CommitAll(); }
            if (_ground is not null)
            {
                // WPF goes on drawing it for a few frames: Windows shows a layer just grown a frame late, and the pieces taken
                // in the part grown were gone for that frame when WPF stopped drawing them at once (2026-12-14). On its ground
                // the layer's picture covers WPF's wholly meanwhile, whatever either shows.
                _wpfFrames = WpfFrames;
                if (Waiting.Count == 0) CompositionTarget.Rendering += Counted;
                if (!Waiting.Contains(this)) Waiting.Add(this);
            }
            else if (!render) _host.InvalidateVisual();
            return true;
        }
        Queue();
        return true;
    }

    // The layer cleared the piece's pixels (a picture given up next to it, a new surface) and hands them to Windows next: drawn
    // again at once. Queued for the end of the frame, the pixels were handed over empty, and the gauges at the top of the monitor
    // page were gone for a frame when the page settled after opening (2026-12-14).
    private void Repaint()
    {
        if (!_on) return;
#if MEM_BENCH
        Note($"repaint {_host.GetType().Name} flushing {s_flushing}");
#endif
        Queue();
        if (!s_flushing) Flush();
    }

    // The host is out of sight (another page, the panel closed): the layer's picture goes with it.
    public void Off()
    {
        if (!_on) return;
#if MEM_BENCH
        Note($"off {_host.GetType().Name}");
#endif
        _piece?.Leave(); _on = false; _wpfFrames = 0; _host.InvalidateVisual();
        RowLayer.Forget();
    }

    // The layer gave the piece up outside the host's own step (the panel is about to move): WPF draws it again.
    private void Lost()
    {
        if (!_on) return;
#if MEM_BENCH
        Note($"lost {_host.GetType().Name}");
#endif
        _on = false; _wpfFrames = 0;
        _host.InvalidateVisual();
    }

    // Drawn together at the end of the frame (Flush): the pictures, the bitmap, and its pixels.
    private static List<LayerPicture> Pending = [], s_spare = [];
    private static bool s_flushPosted, s_flushing;
    private static DrawingVisual? s_visual;
    private static RenderTargetBitmap? s_target;
    private static byte[]? s_pixels;
    // Rows left between two pictures in the bitmap, for what a drawing puts a little outside its box.
    private const int Gap = 4;
    // How long the shared bitmap is kept once nothing has been drawn into it, in milliseconds.
    private const int KeepBitmap = 3000;
    private static DispatcherTimer? s_release;

    private void Queue()
    {
        // A picture drawn in this flush is drawn as it stands now.
        if (_pending || s_flushing) return;
        _pending = true;
        Pending.Add(this);
        if (s_flushPosted) return;
        s_flushPosted = true;
        // After the frame's steps (Motion runs on CompositionTarget.Rendering, the sweep on the row clock) and before the layer
        // hands Windows what changed, which it does at the same priority, posted later by the copies made here.
        _host.Dispatcher.BeginInvoke(DispatcherPriority.Render, Flush);
    }

    private static unsafe void Flush()
    {
        s_flushPosted = false;
        // The list drawn now and the one queued meanwhile trade places, so a frame allocates no list.
        var pictures = Pending;
        (Pending, s_spare) = (s_spare, Pending);
        Pending.Clear();
        long started = Stopwatch.GetTimestamp();
        int width = 0, height = 0, count = 0;
        foreach (var picture in pictures)
        {
            picture._pending = false;
            if (picture._piece is not { On: true } piece || !picture._on) continue;
            picture._atlasY = height;
            width = Math.Max(width, piece.Width);
            height += piece.Height + Gap;
            count++;
        }
        if (count == 0 || width <= 0 || height <= 0) { pictures.Clear(); return; }
        // A size that changes a little from frame to frame keeps its bitmap. One call into the renderer for all the pictures of
        // a frame: a call for each cost the UI thread about three and a half points more on the open monitor page (2026-12-14).
        width = (width + 63) / 64 * 64; height = (height + 63) / 64 * 64;
        s_visual ??= new DrawingVisual();
        s_flushing = true;
        try
        {
#if MEM_BENCH
            long painting = Stopwatch.GetTimestamp();
#endif
            using var dc = s_visual.RenderOpen();
            foreach (var picture in pictures)
            {
                if (picture._piece is not { On: true } piece || !picture._on) continue;
                if (picture._ground is { } ground) dc.DrawRectangle(ground, null, new Rect(0, picture._atlasY, piece.Width, piece.Height));
                double scale = VisualTreeHelper.GetDpi(picture._host).DpiScaleX;
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, piece.FractionX, picture._atlasY + piece.FractionY));
                picture._paint(dc);
                dc.Pop();
            }
#if MEM_BENCH
            PaintTicks += Stopwatch.GetTimestamp() - painting;
#endif
        }
        finally { s_flushing = false; }
#if MEM_BENCH
        long rendering = Stopwatch.GetTimestamp();
#endif
        if (s_target is null || s_target.PixelWidth < width || s_target.PixelHeight < height)
            s_target = new RenderTargetBitmap(Math.Max(width, s_target?.PixelWidth ?? 0), Math.Max(height, s_target?.PixelHeight ?? 0), 96, 96, PixelFormats.Pbgra32);
        else s_target.Clear();
        s_target.Render(s_visual);
#if MEM_BENCH
        RenderTicks += Stopwatch.GetTimestamp() - rendering;
#endif
        // Each picture's rows are read out on their own, through a buffer the size of the largest picture, not the bitmap's.
        foreach (var picture in pictures)
        {
            if (picture._piece is not { On: true } piece || !picture._on) continue;
            int w = Math.Min(piece.Width, s_target.PixelWidth), h = Math.Min(piece.Height, s_target.PixelHeight - picture._atlasY);
            if (w <= 0 || h <= 0) continue;
            int stride = w * 4;
            if (s_pixels is null || s_pixels.Length < stride * h) s_pixels = new byte[stride * h];
            s_target.CopyPixels(new Int32Rect(0, picture._atlasY, w, h), s_pixels, stride, 0);
            fixed (byte* pixels = s_pixels) piece.Blit((IntPtr)pixels, stride, 0, 0, w, h);
        }
        pictures.Clear();
        // The bitmap and its pixels go once nothing has been drawn for a while (the panel closed, or left on a still page).
        s_release ??= new DispatcherTimer(TimeSpan.FromMilliseconds(KeepBitmap), DispatcherPriority.Background, (_, _) =>
        {
            s_release!.Stop();
            s_target = null; s_pixels = null; s_visual = null;
        }, Dispatcher.CurrentDispatcher);
        s_release.Stop(); s_release.Start();
#if MEM_BENCH
        Flushes++; Pictures += count; FlushTicks += Stopwatch.GetTimestamp() - started;
#endif
    }

#if MEM_BENCH
    internal static readonly List<string> Events = [];
    internal static void Note(string what) { if (Events.Count < 4000) Events.Add(DateTime.Now.ToString("HH:mm:ss.fff") + " " + what); }
    internal static string TakeEvents() { var text = string.Join(" | ", Events); Events.Clear(); return text; }
    internal static long Takes, Grounded, Flushes, Pictures, FlushTicks, PaintTicks, RenderTicks;
    private static string Ms(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("0.0");
    internal static string Stats() => $"takes {Takes} grounded {Grounded} flushes {Flushes} drawn {Pictures} ms {Ms(FlushTicks)} paint {Ms(PaintTicks)} render {Ms(RenderTicks)}";
#endif
}
