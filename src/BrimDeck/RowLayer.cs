using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// How a piece's place is taken from where its element lies on the screen.
internal enum RowSnap
{
    // The picture stands on whole device pixels already; a piece that does not is left to WPF.
    Whole,
    // As WPF samples a picture drawn with BitmapScalingMode.NearestNeighbor between two pixels: the pixel whose middle it covers.
    Nearest,
    // The pixels the box touches; the part draws at the fraction left over (RowPiece.FractionX, FractionY).
    Cover
}

// A small picture of the collapsed row that changes many times a second (a turning ring, the lyric's highlight, the bars),
// drawn by the row's layer (RowLayer) instead of WPF while the row stands still.
// lost: the layer gave the piece up outside the part's own step (the panel opens, a notice covers the island): the part draws
// itself again. paint: the layer needs all of the piece's pixels again (its surface was made anew, or cleared under it).
internal sealed class RowPiece(Action lost, Action<RowPiece> paint)
{
    internal RowLayer? Layer;
    internal Visual? Host;
    internal Rect Local;
    internal RowSnap Snap;
    // When the piece's place was last worked out (Eased.Now).
    internal double LocatedAt;
    // Where the piece lies in the window's client area, in device pixels, and its size.
    internal int X, Y, W, H;
    // The share of each pixel an ancestor's clip leaves (the round of the next icon of a stack cut out of this one), or null.
    internal byte[]? Mask;
    internal Geometry? MaskCut;
    internal double MaskX, MaskY, MaskScale;
    internal Rect MaskAt;
    // The last clip that was checked against the piece and what came of it, so the same clip is not worked out on every frame.
    internal Geometry? SeenClip;
    internal Rect SeenRect;
    internal bool SeenInside;
    public bool On => Layer is not null;
    // Where the element's box starts within its first pixel (RowSnap.Cover).
    public double FractionX { get; internal set; }
    public double FractionY { get; internal set; }
    public int Width => W;
    public int Height => H;
    internal void Lost() => lost();
    internal void Paint() => paint(this);
    // Premultiplied BGRA rows of the piece's own size at source: the rectangle given is copied to the layer.
    public void Blit(IntPtr source, int stride, int x, int y, int width, int height) => Layer?.Blit(this, source, stride, x, y, width, height);
    // The part draws itself again, or is gone: the layer clears the piece once WPF's frame without need of it is on the screen.
    public void Leave() => Layer?.Remove(this, tell: false);
    // The piece was taken a moment ago and the part cannot draw it there after all: it goes before it was ever shown.
    public void Cancel() => Layer?.Unshown(this);
}

// The collapsed row's moving pictures, drawn outside WPF.
// The island's window is layered and composed in software, and WPF composes a frame of it on two threads: with a song playing
// and an agent working, the spinners, the lyric's highlight and the bars kept the render thread at about half a core and the
// UI thread at a sixth (2026-12-10, two 4K displays at 150 %), nearly all of it spent filling and blending pixels that had not
// changed, and in the fixed cost of a frame. This layer is a second layered window, a child of the island's window that lies
// over the island and passes every click through. The parts copy their finished pixels into it and Windows is handed the
// rectangle that changed, once per tick of the row clock (RowFrames): a frame then costs one call, whatever the island holds.
// WPF still draws everything that stands still, and everything at all whenever the row is not at rest: a piece is taken only
// while nothing between its element and the window fades, scales, masks or clips it (Locate), the panel is collapsed and
// settled, and no notice covers the island (MainWindow.RowLayerOpen). Otherwise the part draws itself as before; the offscreen
// renderers and the checks never see a layer. BRIMDECK_ROW_LAYER=0 turns it off, for comparing the two.
// Handing over never leaves a frame with neither picture. A piece that is taken shows on the layer at once and WPF's own
// drawing of it leaves with its next frame, the two lying on the same pixels meanwhile. A piece that is given up stays until
// the frame in which WPF draws it again is on the screen (LeavingFrame), and nothing is taken where one still lies. A piece
// does not move on the layer either: when its place changes it is given up and taken again there, so it moves in the same
// frame as everything around it.
internal sealed unsafe class RowLayer
{
    public static bool Enabled { get; private set; } = Environment.GetEnvironmentVariable("BRIMDECK_ROW_LAYER") != "0";
    private static readonly List<RowLayer> Layers = [];
    // Until when (Eased.Now) no piece is taken: a move of the island under way (Hold).
    private static double _heldUntil;
    // How long a piece in place goes without being looked up again, in seconds.
    private const double Relocate = .1;
    // Frames of WPF a piece that was given up stays for when WPF cannot be asked whether its frame is shown (Shown).
    private const int LeaveFrames = 3;
    // How long an empty layer keeps its surface, in seconds, and the size it keeps after.
    private const double EmptyKeep = 5;
    private const int EmptyWidth = 64, EmptyHeight = 16;

    private readonly MainWindow _window;
    private readonly List<RowPiece> _pieces = [];
    private readonly List<(Int32Rect Rect, int Frames)> _leaving = [];
    private IntPtr _hwnd, _dc, _dib, _stock;
    private byte* _bits;
    // The layer's window in its parent's client area, in device pixels.
    private int _left, _top, _width, _height;
    // What changed since the last commit, in the layer's own pixels; empty while _dirtyRight <= _dirtyLeft.
    private int _dirtyLeft, _dirtyTop, _dirtyRight, _dirtyBottom;
    private bool _shown, _posted, _watching, _leavingHooked, _afterPosted, _closed;
    // Since when (Eased.Now) the layer holds nothing; 0 while it holds something.
    private double _emptySince;

    internal RowLayer(MainWindow window)
    {
        _window = window;
        window.Closed += (_, _) => Close();
        Layers.Add(this);
#if MEM_BENCH
        if (System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle) is { } source)
            source.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool _) => { if (message == 0x000F) Paints++; return IntPtr.Zero; });
#endif
    }

    // Pieces drawn now, on every display: for the bench.
    internal static int Count { get { int n = 0; foreach (var layer in Layers) n += layer._pieces.Count; return n; } }
    internal static string Describe()
    {
        var text = new System.Text.StringBuilder();
        foreach (var layer in Layers)
        {
            text.Append($"[{layer._width}x{layer._height}:");
            foreach (var piece in layer._pieces) text.Append($" {piece.Host?.GetType().Name} {piece.W}x{piece.H}@{piece.X},{piece.Y}{(piece.Mask is null ? "" : " masked")}");
            text.Append("] ");
        }
        return text.ToString();
    }
    // Why pieces were last refused, by the kind of element: for the bench.
    private static readonly Dictionary<string, string> Refused = [];
    internal static string LastRefusal = "";
    private static bool No(Visual host, string why, object? what = null, object? more = null)
    {
#if MEM_BENCH
        Refused[host.GetType().Name] = LastRefusal = why + (what is Visual ? " " + what.GetType().Name : what is null ? "" : " " + what) + (more is Geometry shape ? " " + shape.GetType().Name + " " + shape.Bounds : more is null ? "" : " " + more);
#endif
        return false;
    }
    internal static void Note(string kind, string why) => Refused[kind] = why;
    internal static string Refusals() { var text = string.Join("; ", Refused.Select(pair => pair.Key + ": " + pair.Value)); Refused.Clear(); return text; }
    internal static long Commits { get; private set; }
    internal static long Holds { get; private set; }

    // Something is about to move or fade the row (an animation of the island, a crossfade of its content): every piece goes
    // back to WPF now, before the first frame of the move, and none is taken until it is over.
    public static void Hold(double milliseconds)
    {
        if (!Enabled) return;
        Holds++;
        double until = Eased.Now + Math.Max(0, milliseconds) / 1000;
        if (until > _heldUntil) _heldUntil = until;
        foreach (var layer in Layers) layer.LoseAll();
    }

    // A state of the window changed that the pieces depend on (MainWindow.RowLayerOpen): those no longer allowed go back to WPF.
    public static void Check(MainWindow window) => window.RowLayerIfAny?.Verify();

    // Takes the piece for the layer of the window host stands in, or keeps it there, at the place local (in host's own
    // coordinates) has on the screen; width and height are the picture's size in device pixels (RowSnap.Cover works them out).
    // False: the piece is not on a layer (it was taken off one if need be) and the part draws it.
    public static bool Place(RowPiece piece, Visual host, Rect local, int width, int height, RowSnap snap) => Place(piece, host, local, width, height, snap, force: false);

    // force: look the piece up again whenever it was last looked up.
    private static bool Place(RowPiece piece, Visual host, Rect local, int width, int height, RowSnap snap, bool force)
    {
        double now = Eased.Now;
        // A piece in place is looked up again ten times a second, not on every frame: whatever moves the row says so beforehand
        // (Hold, Check), the layout tells of a move (LayoutMoved), and the window's own state is asked each time. In the open
        // panel the layout's word is taken at once (Verify): a page scrolls, and a menu or a card comes over a gauge, with no
        // Hold beforehand.
        if (!force && Enabled && now >= _heldUntil && piece.Layer is { _closed: false } held && ReferenceEquals(piece.Host, host) && piece.Local == local && piece.Snap == snap
            && now - piece.LocatedAt < Relocate && held._window.RowLayerOpen && host is not UIElement { IsVisible: false }) return true;
#if MEM_BENCH
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return Located(piece, host, local, width, height, snap, now); }
        finally { Lookups++; LookupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started; }
    }
    internal static long Lookups, LookupTicks, CoverTicks, ClipTicks;
    private static string Ms(long ticks) => (ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0");
    internal static string LookupStats() => $"lookups {Lookups} ms {Ms(LookupTicks)} cover {Ms(CoverTicks)} clip {Ms(ClipTicks)}";

    private static bool Located(RowPiece piece, Visual host, Rect local, int width, int height, RowSnap snap, double now)
    {
#endif
        piece.LocatedAt = now;
        if (!Enabled || now < _heldUntil || !Locate(piece, host, local, out var window, out var at, out var cut, out var cutAt, out double scale))
        {
            piece.Layer?.Remove(piece, tell: false);
            return false;
        }
        double fx = 0, fy = 0;
        int x, y;
        switch (snap)
        {
            case RowSnap.Whole:
                x = (int)Math.Round(at.X); y = (int)Math.Round(at.Y);
                if (Math.Abs(at.X - x) > .02 || Math.Abs(at.Y - y) > .02) { piece.Layer?.Remove(piece, tell: false); return No(host, "between pixels"); }
                break;
            case RowSnap.Nearest:
                x = (int)Math.Ceiling(at.X - .5); y = (int)Math.Ceiling(at.Y - .5);
                break;
            default:
                x = (int)Math.Floor(at.X + 1e-6); y = (int)Math.Floor(at.Y + 1e-6);
                fx = at.X - x; fy = at.Y - y;
                width = Math.Max(1, (int)Math.Ceiling(at.X + local.Width * scale - 1e-6) - x);
                height = Math.Max(1, (int)Math.Ceiling(at.Y + local.Height * scale - 1e-6) - y);
                break;
        }
        if (width <= 0 || height <= 0 || width > 8192 || height > 1024) { piece.Layer?.Remove(piece, tell: false); return false; }
        var layer = window.RowLayerFor();
        if (layer is null || layer._closed) { piece.Layer?.Remove(piece, tell: false); return false; }
        if (piece.Layer is not null && !ReferenceEquals(piece.Layer, layer)) piece.Layer.Remove(piece, tell: false);
        piece.Host = host; piece.Local = local; piece.Snap = snap;
        byte[]? mask = null;
        if (cut is not null)
        {
            double mx = at.X - x, my = at.Y - y;
            if (piece.Mask is { } known && SameCut(piece.MaskCut, cut) && known.Length == width * height && piece.MaskAt == cutAt
                && Math.Abs(piece.MaskX - mx) < 1e-3 && Math.Abs(piece.MaskY - my) < 1e-3 && piece.MaskScale == scale) mask = known;
            else
            {
                mask = MaskOf(cut, cutAt, scale, mx, my, width, height);
                piece.MaskCut = cut; piece.MaskAt = cutAt; piece.MaskX = mx; piece.MaskY = my; piece.MaskScale = scale;
            }
        }
        else piece.MaskCut = null;
        bool masked = !ReferenceEquals(mask, piece.Mask);
        piece.Mask = mask;
        return layer.Take(piece, x, y, width, height, fx, fy, masked);
    }

    // Where local lies in device pixels of the window's client area, when nothing between host and the window changes how it
    // is drawn there: every element on the way is seen through as it is (no opacity, mask, effect or cache of its own), is only
    // moved and not scaled or turned, and clips nothing of the piece. One clip may cut it (cut, with the piece's box in that
    // clip's coordinates): the layer then draws the piece through the clip's own coverage.
    private static bool Locate(RowPiece piece, Visual host, Rect local, out MainWindow window, out Point at, out Geometry? cut, out Rect cutAt, out double scale)
    {
        window = null!; at = default; cut = null; cutAt = default; scale = 1;
        if (host is UIElement { IsVisible: false }) return No(host, "hidden");
        // The window's own state first: a part that may not go to the layer anyway (the saver mode, the panel moving,
        // BRIMDECK_PANEL_LAYER=0) walks nothing. Walking the open page's siblings for what lies over a piece (Covered) on every
        // change of a gauge or the lyric's sweep brought pages Windows had trimmed back into the working set: about 10 MB more
        // in Task Manager on the open monitor page with the layer off (2026-12-14).
        if (Window.GetWindow(host) is not MainWindow owner) return No(host, "no window");
#if MEM_BENCH
        if (!owner.RowLayerOpen) { Forget(); return No(host, "window not at rest:", owner.RowLayerWhy); }
#else
        if (!owner.RowLayerOpen) { Forget(); return false; }
#endif
        // Only the open panel has anything over its pieces; the collapsed row's are held off beforehand (Hold).
        bool expanded = owner.RowLayerExpanded;
        if (!expanded) Forget();
        var box = local;
        Visual? visual = host, top = host, over = null;
        while (visual is not null)
        {
            if (VisualTreeHelper.GetOpacity(visual) < .9995) return No(host, "opacity of", visual);
            if (VisualTreeHelper.GetEffect(visual) is not null || VisualTreeHelper.GetCacheMode(visual) is not null) return No(host, "effect or cache of", visual);
            if (VisualTreeHelper.GetOpacityMask(visual) is not null && !(visual is IRowLayerMask masked && masked.Clear(box))) return No(host, "mask of", visual);
#if MEM_BENCH
            long clipStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try {
#endif
            if (VisualTreeHelper.GetClip(visual) is { } clip && !Inside(piece, clip, box))
            {
                // One clip may cut the piece, of a shape that never changes or a plain rectangle (a layout clip, which WPF makes
                // anew at each arrange: taken by its value); the layer draws the piece through that clip's coverage.
#if MEM_BENCH
                if (cut is not null || !clip.IsFrozen && clip is not RectangleGeometry) Note(host.GetType().Name + " box", box + (cut is not null ? " second cut" : " not frozen"));
#endif
                if (cut is not null) return No(host, "clip of", visual, clip);
                if (clip.IsFrozen) cut = clip;
                else if (clip is RectangleGeometry { Transform: null or { Value.IsIdentity: true } } plain)
                {
                    var copy = new RectangleGeometry(plain.Rect, plain.RadiusX, plain.RadiusY);
                    copy.Freeze(); cut = copy;
                }
                else return No(host, "clip of", visual, clip);
                cutAt = box;
            }
#if MEM_BENCH
            } finally { ClipTicks += System.Diagnostics.Stopwatch.GetTimestamp() - clipStart; }
#endif
            if (VisualTreeHelper.GetTransform(visual) is { } transform)
            {
                var m = transform.Value;
                if (Math.Abs(m.M11 - 1) > 1e-6 || Math.Abs(m.M22 - 1) > 1e-6 || Math.Abs(m.M12) > 1e-6 || Math.Abs(m.M21) > 1e-6) return No(host, "transform of", visual);
                box.Offset(m.OffsetX, m.OffsetY);
            }
            var offset = VisualTreeHelper.GetOffset(visual);
            box.Offset(offset.X, offset.Y);
            top = visual;
            var parent = VisualTreeHelper.GetParent(visual) as Visual;
            // In the open panel, anything the parent draws after this child lies over it: a piece under it would be drawn over it
            // instead (a menu, a card, a page leaving). The collapsed row has nothing over its pieces but what is held off (Hold).
#if MEM_BENCH
            long coverStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            if (expanded && over is null && parent is not null) over = Covered(parent, visual, box);
#if MEM_BENCH
            CoverTicks += System.Diagnostics.Stopwatch.GetTimestamp() - coverStart;
#endif
            visual = parent;
        }
        if (top is not MainWindow main || !ReferenceEquals(main, owner)) return false;
        if (over is not null) return No(host, "covered by", over, (over as FrameworkElement)?.Name);
        window = main;
        scale = main.RowLayerScale;
        if (!(scale > 0)) return false;
        at = new Point(box.X * scale, box.Y * scale);
        return double.IsFinite(at.X) && double.IsFinite(at.Y);
    }

    // The first child of parent drawn after child that draws anything over box (in parent's coordinates), or null. A child
    // that is hidden or wholly see-through draws nothing; one that is moved by a transform is taken where the transform puts it.
    private static Visual? Covered(Visual parent, Visual child, Rect box)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        if (count < 2) return null;
        bool after = false;
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not Visual sibling) continue;
            if (!after) { after = ReferenceEquals(sibling, child); continue; }
            foreach (var (rect, over, origin, drawn) in Drawn(sibling))
            {
                if (!Overlaps(rect, box)) continue;
                if (over is null) return drawn;
                var own = box; own.Offset(-origin.X, -origin.Y);
                if (over.Covers(own)) return drawn;
            }
        }
        return null;
    }

    // The one opaque color WPF draws under the element's box, or null: the background of the nearest ancestor that has one (a
    // card, the panel's surface), with nothing drawn between them (a sibling under the element). A picture on the layer that
    // stands on it hides WPF's own drawing wholly in the frame both show (LayerPicture), where text drawn twice over the same
    // place would look bolder for that frame.
    internal static Color? GroundOf(Visual host, Rect box)
    {
        Visual visual = host;
        while (VisualTreeHelper.GetParent(visual) is Visual parent)
        {
            if (VisualTreeHelper.GetTransform(visual) is { } transform)
            {
                var m = transform.Value;
                if (m.M11 != 1 || m.M22 != 1 || m.M12 != 0 || m.M21 != 0) return null;
                box.Offset(m.OffsetX, m.OffsetY);
            }
            var offset = VisualTreeHelper.GetOffset(visual);
            box.Offset(offset.X, offset.Y);
            if (Under(parent, visual, box)) return null;
            var brush = parent switch { System.Windows.Controls.Panel panel => panel.Background, System.Windows.Controls.Border border => border.Background, System.Windows.Controls.Control control => control.Background, _ => null };
            if (brush is null or SolidColorBrush { Color.A: 0 }) { visual = parent; continue; }
            if (brush is not SolidColorBrush { Opacity: >= 1 } solid || solid.Color.A != 255) return null;
            // The island's surface is one color only where the theme says so (no overlay, not see-through).
            if (parent is IslandBorder && (Window.GetWindow(parent) as MainWindow)?.Look.MarqueeBackdrop != solid.Color) return null;
            return solid.Color;
        }
        return null;
    }

    private static bool Under(Visual parent, Visual child, Rect box)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not Visual sibling) continue;
            if (ReferenceEquals(sibling, child)) return false;
            foreach (var (rect, _, _, _) in Drawn(sibling))
                if (Overlaps(rect, box)) return true;
        }
        return false;
    }

    // What a visual drawn over the pieces draws, in the coordinates of its parent: the boxes of its own drawing and its
    // children's (a panel of the page, the toolbar's grid, spans much more than it draws, and what lies under the empty parts of
    // its box is not covered). Turned or deep trees count as drawing wherever their bounds reach; an element that knows which
    // of its pixels are drawn (IRowLayerOver) is asked with the piece's box. An element faded out entirely counts only while
    // it is animated (a card fading in comes up with no layout). Worked out once after each layout (Verify), and again at
    // most every half second, for all the pieces: the same siblings lie over all the pieces of a page.
    private static readonly Dictionary<Visual, List<(Rect Rect, IRowLayerOver? Over, Vector Origin, Visual Drawn)>> DrawnKnown = [];
    // What was found is let go of once the panel is closed or may not use the layer: it holds the page's elements.
    internal static void Forget() { if (DrawnKnown.Count > 0) DrawnKnown.Clear(); }
    private static int _drawnPass = -1, _pass;
    private static double _drawnAt;
    private const double DrawnKeep = .5;
    private static List<(Rect, IRowLayerOver?, Vector, Visual)> Drawn(Visual sibling)
    {
        double now = Eased.Now;
        if (_drawnPass != _pass || now - _drawnAt > DrawnKeep) { DrawnKnown.Clear(); _drawnPass = _pass; _drawnAt = now; }
        if (DrawnKnown.TryGetValue(sibling, out var known)) return known;
        var list = new List<(Rect, IRowLayerOver?, Vector, Visual)>();
        Collect(sibling, default, Rect.Empty, 0, list);
        DrawnKnown[sibling] = list;
        return list;
    }

    // origin: where the coordinates of visual's parent start in those of the sibling's parent; limit: a clip on the way there,
    // in those coordinates (empty for none).
    private static void Collect(Visual visual, Vector origin, Rect limit, int depth, List<(Rect, IRowLayerOver?, Vector, Visual)> list)
    {
        if (visual is UIElement { IsVisible: false }) return;
        if (VisualTreeHelper.GetOpacity(visual) <= 0 && visual is not UIElement { HasAnimatedProperties: true }) return;
        var transform = VisualTreeHelper.GetTransform(visual);
        var offset = VisualTreeHelper.GetOffset(visual) + origin;
        // A move alone (the lyric lines' slide) is taken as it stands: the children are where it puts them.
        if (transform is not null && transform.Value is { M11: 1, M22: 1, M12: 0, M21: 0 } moved)
        {
            offset += new Vector(moved.OffsetX, moved.OffsetY);
            transform = null;
        }
        void Add(Rect rect, IRowLayerOver? over, Visual drawn)
        {
            rect.Offset(offset.X, offset.Y);
            if (!limit.IsEmpty) rect.Intersect(limit);
            if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0) list.Add((rect, over, offset, drawn));
        }
        if (transform is not null && !transform.Value.IsIdentity || depth >= 10)
        {
            var all = VisualTreeHelper.GetDescendantBounds(visual);
            if (all.IsEmpty) return;
            if (transform is not null) all = transform.TransformBounds(all);
            Add(all, null, visual);
            return;
        }
        if (visual is IRowLayerOver over) { var all = VisualTreeHelper.GetDescendantBounds(visual); if (!all.IsEmpty) Add(all, over, visual); return; }
        if (VisualTreeHelper.GetClip(visual) is { } clip)
        {
            var bound = clip.Bounds; bound.Offset(offset.X, offset.Y);
            limit = limit.IsEmpty ? bound : Rect.Intersect(limit, bound);
            if (limit.IsEmpty) return;
        }
        var content = VisualTreeHelper.GetContentBounds(visual);
        if (!content.IsEmpty) Add(content, null, visual);
        int count = VisualTreeHelper.GetChildrenCount(visual);
        for (int i = 0; i < count; i++)
            if (VisualTreeHelper.GetChild(visual, i) is Visual child) Collect(child, offset, limit, depth + 1, list);
    }

    // Overlapping by more than an edge: neighbours that only touch (two gauges side by side) do not cover each other.
    private static bool Overlaps(Rect a, Rect b) => a.Left < b.Right - .01 && b.Left < a.Right - .01 && a.Top < b.Bottom - .01 && b.Top < a.Bottom - .01;

    private static bool SameCut(Geometry? known, Geometry cut) => ReferenceEquals(known, cut)
        || known is RectangleGeometry a && cut is RectangleGeometry b && a.Rect == b.Rect && a.RadiusX == b.RadiusX && a.RadiusY == b.RadiusY && a.Transform is null or { Value.IsIdentity: true } && b.Transform is null or { Value.IsIdentity: true };

    // Whether the clip leaves the whole box.
    private static bool Inside(RowPiece piece, Geometry clip, Rect box)
    {
        if (clip is RectangleGeometry { Transform: null or { Value.IsIdentity: true } } rectangle)
        {
            var rect = rectangle.Rect;
            double rx = rectangle.RadiusX, ry = rectangle.RadiusY;
            rect = new Rect(rect.X + rx - .01, rect.Y + ry - .01, Math.Max(0, rect.Width - 2 * rx + .02), Math.Max(0, rect.Height - 2 * ry + .02));
            return rect.Contains(box);
        }
        if (!clip.IsFrozen) return false;
        if (ReferenceEquals(piece.SeenClip, clip) && piece.SeenRect == box) return piece.SeenInside;
        bool inside = clip.Bounds.Contains(box) && clip.FillContains(new RectangleGeometry(box));
        piece.SeenClip = clip; piece.SeenRect = box; piece.SeenInside = inside;
        return inside;
    }

    // The clip's coverage of each pixel of the piece, as WPF rasterizes it.
    private static byte[] MaskOf(Geometry cut, Rect at, double scale, double fx, double fy, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var place = new MatrixTransform(scale, 0, 0, scale, fx - at.X * scale, fy - at.Y * scale); place.Freeze();
            dc.PushTransform(place);
            dc.DrawGeometry(Brushes.White, null, cut);
            dc.Pop();
        }
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var pixels = new byte[width * height * 4];
        target.CopyPixels(pixels, width * 4, 0);
        var mask = new byte[width * height];
        for (int i = 0; i < mask.Length; i++) mask[i] = pixels[i * 4 + 3];
        return mask;
    }

    // The piece at its place; true once the layer shows it there. A piece whose place or size changed is given up instead
    // (the part draws it, and takes it again once the old picture is cleared), and none is taken where a picture given up
    // still lies: the layer would show the new one a frame before WPF has moved the rest.
    private bool Take(RowPiece piece, int x, int y, int width, int height, double fx, double fy, bool masked)
    {
        bool known = ReferenceEquals(piece.Layer, this);
        bool same = known && piece.X == x && piece.Y == y && piece.W == width && piece.H == height
            && Math.Abs(piece.FractionX - fx) < 1e-3 && Math.Abs(piece.FractionY - fy) < 1e-3;
        if (same && !masked) return true;
        if (known && !same) { Remove(piece, tell: false); return false; }
        if (!known)
        {
            foreach (var (rect, _) in _leaving)
                if (x < rect.X + rect.Width && rect.X < x + width && y < rect.Y + rect.Height && rect.Y < y + height) return false;
        }
        if (!Fit(x, y, width, height)) { if (known) Drop(piece); return false; }
        piece.X = x; piece.Y = y; piece.W = width; piece.H = height; piece.FractionX = fx; piece.FractionY = fy;
        if (!known)
        {
            piece.Layer = this; _pieces.Add(piece);
            if (!_watching) { _watching = true; _window.LayoutUpdated += LayoutMoved; }
        }
        Clear(x, y, width, height);
        piece.Paint();
        return true;
    }

    // The window covers the rectangle given (in the parent's pixels) and every piece it holds.
    private bool Fit(int x, int y, int width, int height)
    {
        if (_hwnd != IntPtr.Zero && x >= _left && y >= _top && x + width <= _left + _width && y + height <= _top + _height) return true;
        int left = x, top = y, right = x + width, bottom = y + height;
        foreach (var piece in _pieces)
        {
            if (piece.W <= 0) continue;
            left = Math.Min(left, piece.X); top = Math.Min(top, piece.Y);
            right = Math.Max(right, piece.X + piece.W); bottom = Math.Max(bottom, piece.Y + piece.H);
        }
        foreach (var (rect, _) in _leaving)
        {
            left = Math.Min(left, rect.X); top = Math.Min(top, rect.Y);
            right = Math.Max(right, rect.X + rect.Width); bottom = Math.Max(bottom, rect.Y + rect.Height);
        }
        // In steps, so a piece that moves a little does not make the surface anew each time.
        left = (int)Math.Floor(left / 64.0) * 64; right = (int)Math.Ceiling(right / 64.0) * 64;
        top = (int)Math.Floor(top / 16.0) * 16; bottom = (int)Math.Ceiling(bottom / 16.0) * 16;
        return Surface(left, top, right - left, bottom - top);
    }

    // The window at another place or size. What the old surface showed is copied to the new one where the two overlap, and
    // the window is moved and handed its new picture in two calls one after the other, so no frame shows the old picture at
    // the new place or an empty one.
    private bool Surface(int left, int top, int width, int height)
    {
        if (_closed) return false;
        IntPtr parent = new WindowInteropHelper(_window).Handle;
        if (parent == IntPtr.Zero) return false;
        IntPtr screen = Win.GetDC(IntPtr.Zero);
        IntPtr dc = Win.CreateCompatibleDC(screen);
        Win.ReleaseDC(IntPtr.Zero, screen);
        var info = new Win.BITMAPINFOHEADER { biSize = 40, biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
        IntPtr bits = IntPtr.Zero;
        IntPtr dib = dc == IntPtr.Zero ? IntPtr.Zero : Win.CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (dib != IntPtr.Zero) Win.DeleteObject(dib);
            if (dc != IntPtr.Zero) Win.DeleteDC(dc);
            Fail(); return false;
        }
        IntPtr stock = Win.SelectObject(dc, dib);
        byte* fresh = (byte*)bits;
        new Span<byte>(fresh, width * height * 4).Clear();
        if (_bits != null)
        {
            int x0 = Math.Max(left, _left), x1 = Math.Min(left + width, _left + _width), y0 = Math.Max(top, _top), y1 = Math.Min(top + height, _top + _height);
            long bytes = (x1 - x0) * 4L;
            if (bytes > 0)
                for (int y = y0; y < y1; y++)
                    Buffer.MemoryCopy(_bits + ((y - _top) * _width + x0 - _left) * 4, fresh + ((y - top) * width + x0 - left) * 4, bytes, bytes);
        }
        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = Win.Create(parent, left, top, width, height);
            if (_hwnd == IntPtr.Zero) { Win.SelectObject(dc, stock); Win.DeleteDC(dc); Win.DeleteObject(dib); Fail(); return false; }
        }
        else _moving = true;
        FreeSurface();
        _dc = dc; _dib = dib; _stock = stock; _bits = fresh;
        _left = left; _top = top; _width = width; _height = height;
        _dirtyLeft = 0; _dirtyTop = 0; _dirtyRight = width; _dirtyBottom = height;
        Commit();
        return true;
    }

    private void FreeSurface()
    {
        if (_dc != IntPtr.Zero) { if (_stock != IntPtr.Zero) Win.SelectObject(_dc, _stock); Win.DeleteDC(_dc); }
        if (_dib != IntPtr.Zero) Win.DeleteObject(_dib);
        _dc = _dib = _stock = IntPtr.Zero; _bits = null;
    }

    // The layer cannot be shown on this system: every part draws itself, as before.
    private static void Fail()
    {
        Enabled = false;
        foreach (var layer in Layers.ToArray()) layer.LoseAll();
    }

    internal void Blit(RowPiece piece, IntPtr source, int stride, int x, int y, int width, int height)
    {
        if (!ReferenceEquals(piece.Layer, this) || _bits == null) return;
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(piece.W, x + width), y1 = Math.Min(piece.H, y + height);
        if (x1 <= x0 || y1 <= y0) return;
        int left = piece.X - _left, top = piece.Y - _top;
        if (left < 0 || top < 0 || left + piece.W > _width || top + piece.H > _height) return;
        byte* from = (byte*)source;
        if (piece.Mask is { } mask && mask.Length == piece.W * piece.H)
        {
            fixed (byte* share = mask)
                for (int row = y0; row < y1; row++)
                {
                    byte* s = from + row * stride + x0 * 4, d = _bits + ((top + row) * _width + left + x0) * 4, m = share + row * piece.W + x0;
                    for (int i = x0; i < x1; i++, s += 4, d += 4, m++)
                    {
                        int c = *m;
                        if (c == 255) { *(uint*)d = *(uint*)s; continue; }
                        if (c == 0) { *(uint*)d = 0; continue; }
                        d[0] = (byte)((s[0] * c + 127) / 255); d[1] = (byte)((s[1] * c + 127) / 255);
                        d[2] = (byte)((s[2] * c + 127) / 255); d[3] = (byte)((s[3] * c + 127) / 255);
                    }
                }
        }
        else
        {
            long bytes = (x1 - x0) * 4;
            for (int row = y0; row < y1; row++)
                Buffer.MemoryCopy(from + row * stride + x0 * 4, _bits + ((top + row) * _width + left + x0) * 4, bytes, bytes);
        }
        Dirty(left + x0, top + y0, left + x1, top + y1);
    }

    // Clears a rectangle given in the parent's pixels.
    private void Clear(int x, int y, int width, int height)
    {
        if (_bits == null) return;
        int x0 = Math.Max(0, x - _left), y0 = Math.Max(0, y - _top), x1 = Math.Min(_width, x - _left + width), y1 = Math.Min(_height, y - _top + height);
        if (x1 <= x0 || y1 <= y0) return;
        for (int row = y0; row < y1; row++) new Span<byte>(_bits + (row * _width + x0) * 4, (x1 - x0) * 4).Clear();
        Dirty(x0, y0, x1, y1);
    }

    private void Dirty(int x0, int y0, int x1, int y1)
    {
        if (_dirtyRight <= _dirtyLeft) { _dirtyLeft = x0; _dirtyTop = y0; _dirtyRight = x1; _dirtyBottom = y1; }
        else
        {
            _dirtyLeft = Math.Min(_dirtyLeft, x0); _dirtyTop = Math.Min(_dirtyTop, y0);
            _dirtyRight = Math.Max(_dirtyRight, x1); _dirtyBottom = Math.Max(_dirtyBottom, y1);
        }
        Post();
    }

    // The row clock commits at the end of its tick; a change that comes outside one is committed with WPF's own next frame.
    private void Post()
    {
        if (_posted || RowFrames.Ticking) return;
        _posted = true;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Render, () => { _posted = false; Commit(); });
    }

    internal static void CommitAll() { foreach (var layer in Layers) layer.Commit(); }

    // Hands Windows what changed since the last commit.
    // A new surface at another place or size goes to Windows in the same call as its pixels: moved first (SetWindowPos) and
    // handed its picture after, the window was composed in between with the old picture at the new place, and the pieces
    // already shown were gone or shifted for a frame when a piece was taken outside the surface (the open panel's gauges,
    // 2026-12-14). How Windows reads the place given for a child window is found out the first time (DestinationKnown).
    private bool _moving;
    private static bool s_destinationKnown, s_destinationOnScreen;
    private Win.POINT Destination(IntPtr parent)
    {
        var point = new Win.POINT { x = _left, y = _top };
        if (s_destinationOnScreen) Win.ClientToScreen(parent, ref point);
        return point;
    }
    private bool Placed(IntPtr parent)
    {
        if (!Win.GetWindowRect(_hwnd, out var rect)) return true;
        var point = new Win.POINT { x = rect.left, y = rect.top };
        Win.ScreenToClient(parent, ref point);
        return point.x == _left && point.y == _top && rect.right - rect.left == _width && rect.bottom - rect.top == _height;
    }

    private void Commit()
    {
        if (_closed || _hwnd == IntPtr.Zero || _dc == IntPtr.Zero) return;
        bool wanted = _pieces.Count > 0 || _leaving.Count > 0;
        if (_dirtyRight > _dirtyLeft || _moving)
        {
            var size = new Win.SIZE { cx = _width, cy = _height }; var zero = new Win.POINT();
            var blend = new Win.BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            var dirty = new Win.RECT { left = _dirtyLeft, top = _dirtyTop, right = _dirtyRight, bottom = _dirtyBottom };
            IntPtr parent = _moving ? new WindowInteropHelper(_window).Handle : IntPtr.Zero;
            var destination = _moving ? Destination(parent) : default;
            var info = new Win.UPDATELAYEREDWINDOWINFO
            {
                cbSize = sizeof(Win.UPDATELAYEREDWINDOWINFO), hdcSrc = _dc, psize = &size, pptSrc = &zero, pblend = &blend, dwFlags = 2 /* ULW_ALPHA */,
                prcDirty = _moving ? null : &dirty, pptDst = _moving ? &destination : null
            };
            _dirtyRight = _dirtyLeft = 0;
            if (!Win.UpdateLayeredWindowIndirect(_hwnd, ref info)) { Fail(); return; }
            Commits++;
            if (_moving)
            {
                _moving = false;
#if MEM_BENCH
                LayerPicture.Note($"surface {_left},{_top} {_width}x{_height} placed {Placed(parent)} screen {s_destinationOnScreen} known {s_destinationKnown}");
#endif
                if (!Placed(parent))
                {
                    // Read the other way (or not at all): put right, and the place given that way from now on.
                    if (!s_destinationKnown) { s_destinationOnScreen = !s_destinationOnScreen; s_destinationKnown = true; }
                    destination = Destination(parent);
                    info.pptDst = &destination;
                    if (!Win.UpdateLayeredWindowIndirect(_hwnd, ref info) || !Placed(parent))
                        Win.SetWindowPos(_hwnd, IntPtr.Zero, _left, _top, _width, _height, Win.Quietly);
                }
                else s_destinationKnown = true;
            }
        }
        // Once shown the window stays shown, empty: each time it was hidden or shown again, the island's own window showed
        // a frame without its content (two or three times in half a minute of lyrics, 2026-12-10). Left empty for a while
        // it keeps only a small surface.
        if (wanted && !_shown) { _shown = true; Win.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, Win.Quietly | Win.SWP_NOMOVE | Win.SWP_NOSIZE | Win.SWP_SHOWWINDOW); }
        if (wanted) _emptySince = 0;
        else if (_emptySince == 0) _emptySince = Eased.Now;
        else if (Eased.Now - _emptySince > EmptyKeep && (_width > EmptyWidth || _height > EmptyHeight)) Surface(_left, _top, EmptyWidth, EmptyHeight);
    }

    // Takes the piece off the layer. Its pixels stay until WPF's own drawing of it is on the screen.
    internal void Remove(RowPiece piece, bool tell)
    {
        if (!ReferenceEquals(piece.Layer, this)) return;
#if MEM_BENCH
        if (_window.RowLayerExpanded) LayerPicture.Note($"remove {piece.Host?.GetType().Name} tell {tell}");
#endif
        var rect = new Int32Rect(piece.X, piece.Y, piece.W, piece.H);
        Drop(piece);
        if (rect.Width > 0 && _bits != null)
        {
            _leaving.Add((rect, LeaveFrames));
            if (!_leavingHooked) { _leavingHooked = true; CompositionTarget.Rendering += LeavingFrame; }
        }
        else Post();
        if (tell) piece.Lost();
    }

    // A piece taken in this step and not yet handed to Windows is cleared at once.
    internal void Unshown(RowPiece piece)
    {
        if (!ReferenceEquals(piece.Layer, this)) return;
        var rect = new Int32Rect(piece.X, piece.Y, piece.W, piece.H);
        Drop(piece);
        Clear(rect.X, rect.Y, rect.Width, rect.Height);
        Repaint(rect);
        Post();
    }

    private void Drop(RowPiece piece)
    {
        piece.Layer = null; piece.Host = null; piece.W = piece.H = 0;
        _pieces.Remove(piece);
        if (_pieces.Count == 0 && _watching) { _watching = false; _window.LayoutUpdated -= LayoutMoved; }
    }

    // WPF starts a frame, and that frame holds the part's own drawing of every piece given up before it. Once WPF has drawn
    // it (AfterFrame, the next thing the window's thread does) and it is on the screen (Shown.Wait), the layer's copies are
    // cleared in the same step. WPF is asked only there, straight after it has drawn a whole frame: asked at any other
    // moment it would show what it has been told so far, and a row whose parts were taken out to be put back in the same
    // step showed empty for a frame (2026-12-10). Where WPF cannot be asked, frames are counted instead (LeaveFrames).
    private void LeavingFrame(object? sender, EventArgs e)
    {
        bool due = false;
        for (int i = 0; i < _leaving.Count; i++)
        {
            var (rect, frames) = _leaving[i];
            frames = Shown.Known ? 0 : frames - 1;
            _leaving[i] = (rect, frames);
            if (frames <= 0) due = true;
        }
        if (!due) return;
        if (!Shown.Known) { ClearLeft(); return; }
        if (_afterPosted) return;
        _afterPosted = true;
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Send, AfterFrame);
    }

    private void AfterFrame()
    {
        _afterPosted = false;
        if (_closed) return;
        // What has changed in the window since its last frame is laid out first: the wait below hands Windows the window as
        // it stands, and a row built again a moment ago (a lyric line of another width) has nothing drawn in it yet. Handed
        // over like that, the island showed without its content until WPF's next frame (seen 2026-12-10).
        bool late = false;
        EventHandler seen = (_, _) => late = true;
        _window.LayoutUpdated += seen;
        try { _window.UpdateLayout(); } finally { _window.LayoutUpdated -= seen; }
        if (late) LateLayouts++;
        Shown.Wait(_window.Dispatcher);
        ClearLeft();
    }
    // How often the window had to be laid out before the wait: for the bench.
    internal static long LateLayouts { get; private set; }
    // Paint requests Windows sent the island's windows: for the bench.
    internal static long Paints;

    // Clears what was given up and is due, and draws again whatever still lies there.
    private void ClearLeft()
    {
        var cleared = new List<Int32Rect>();
        for (int i = _leaving.Count - 1; i >= 0; i--)
        {
            if (_leaving[i].Frames > 0) continue;
            var rect = _leaving[i].Rect;
            _leaving.RemoveAt(i);
            Clear(rect.X, rect.Y, rect.Width, rect.Height);
            cleared.Add(rect);
        }
#if MEM_BENCH
        if (cleared.Count > 0 && _window.RowLayerExpanded) LayerPicture.Note($"clearLeft {cleared.Count}");
#endif
        foreach (var rect in cleared) Repaint(rect);
        if (cleared.Count > 0) { _posted = false; Commit(); }
        if (_leaving.Count == 0 && _leavingHooked) { _leavingHooked = false; CompositionTarget.Rendering -= LeavingFrame; }
    }

    // Waits until what WPF has drawn is on the screen. WPF composes on its own thread and says nothing of when a frame is
    // shown, and counting frames is not enough: with two frames counted, the layer's copy of a piece was cleared before the
    // frame holding WPF's own had been shown about once in three hand-overs, and the lyric's sung part was gone for a frame
    // (2026-12-10). WPF's own way of waiting for that (MediaContext.CompleteRender, which it uses itself whenever a window
    // is resized) is not public, so it is called by name; where the name is gone, frames are counted.
    private static class Shown
    {
        private static readonly System.Reflection.MethodInfo? From, Complete;
        public static bool Known { get; private set; }
        static Shown()
        {
            try
            {
                var context = typeof(Visual).Assembly.GetType("System.Windows.Media.MediaContext");
                const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                From = context?.GetMethod("From", any, null, [typeof(Dispatcher)], null);
                Complete = context?.GetMethod("CompleteRender", any, null, Type.EmptyTypes, null);
                Known = From is not null && Complete is not null && From.IsStatic && !Complete.IsStatic;
            }
            catch { Known = false; }
        }
        // Returns once every frame WPF has drawn is on the screen; at once where that cannot be asked.
        public static void Wait(Dispatcher dispatcher)
        {
            if (!Known) return;
            try { Complete!.Invoke(From!.Invoke(null, [dispatcher]), null); }
            catch { Known = false; }
        }
    }

    // The pieces that lie in a rectangle just cleared are drawn again.
    private void Repaint(Int32Rect rect)
    {
        foreach (var piece in _pieces.ToArray())
            if (ReferenceEquals(piece.Layer, this) && piece.X < rect.X + rect.Width && rect.X < piece.X + piece.W && piece.Y < rect.Y + rect.Height && rect.Y < piece.Y + piece.H)
                piece.Paint();
    }

    private void LoseAll()
    {
        foreach (var piece in _pieces.ToArray()) Remove(piece, tell: true);
    }

    // The layout moved something: each piece is looked up again, and one that may no longer be drawn here goes back to WPF.
    private void LayoutMoved(object? sender, EventArgs e) => Verify();

    private void Verify()
    {
        if (_pieces.Count == 0) return;
        // One pass: what lies over the pieces is worked out once for all of them (Drawn).
        _pass++;
        VerifyPieces();
    }

    private void VerifyPieces()
    {
        foreach (var piece in _pieces.ToArray())
        {
            if (!ReferenceEquals(piece.Layer, this) || piece.Host is not { } host) continue;
            int w = piece.W, h = piece.H;
            // Place takes the piece off the layer when it may not stay; the part is told, as this is not its own step.
            if (!Place(piece, host, piece.Local, w, h, piece.Snap, force: _window.RowLayerExpanded)) piece.Lost();
        }
    }

    private void Close()
    {
        if (_closed) return;
        foreach (var piece in _pieces.ToArray()) { Drop(piece); piece.Lost(); }
        _closed = true;
        _leaving.Clear();
        if (_leavingHooked) { _leavingHooked = false; CompositionTarget.Rendering -= LeavingFrame; }
        if (_hwnd != IntPtr.Zero) { Win.DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        FreeSurface();
        Layers.Remove(this);
    }

    private static class Win
    {
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOREDRAW = 8, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOCOPYBITS = 0x100;
        // Moved, resized or shown without asking the island's window to paint what lies under the layer: the layer's own
        // picture is handed to Windows (UpdateLayeredWindow) and needs no painting, and WPF answers a request to paint by
        // showing at once whatever it has been told so far, which is a row without its content while the row is being
        // built anew (a frame of an empty island about once in twenty lines of lyrics, 2026-12-10).
        public const uint Quietly = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW | SWP_NOCOPYBITS;
        private const string ClassName = "BrimDeckRowLayer";
        private static WndProc? s_proc;
        private static ushort s_class;

        // A child of the island's window that is never the target of a click, a key or a focus: layered, so Windows composes
        // it over its parent's picture from the pixels it is handed.
        public static IntPtr Create(IntPtr parent, int x, int y, int width, int height)
        {
            if (s_class == 0)
            {
                s_proc = Proc;
                var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_proc), hInstance = GetModuleHandle(null), lpszClassName = ClassName };
                s_class = RegisterClassEx(ref wc);
                if (s_class == 0) return IntPtr.Zero;
            }
            const int WS_CHILD = 0x40000000, WS_DISABLED = 0x08000000;
            const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x08000000;
            return CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE, ClassName, "", WS_CHILD | WS_DISABLED, x, y, width, height, parent, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        }

        private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l) => msg == 0x84 /* WM_NCHITTEST */ ? -1 /* HTTRANSPARENT */ : DefWindowProc(hwnd, msg, w, l);

        private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
        [StructLayout(LayoutKind.Sequential)]
        public struct UPDATELAYEREDWINDOWINFO
        {
            public int cbSize; public IntPtr hdcDst; public POINT* pptDst; public SIZE* psize; public IntPtr hdcSrc; public POINT* pptSrc; public uint crKey; public BLENDFUNCTION* pblend; public uint dwFlags; public RECT* prcDirty;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref UPDATELAYEREDWINDOWINFO info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    }
}

// An element drawn over the open panel that draws over only part of its box (the resize grips: clear strips along the edges,
// and the hints only while they show) says where, so that a piece of the layer under the rest may stay (RowLayer.Covered).
internal interface IRowLayerOver
{
    // Whether anything is drawn over box (in this element's coordinates) now.
    bool Covers(Rect box);
}

// An element whose opacity mask leaves part of it untouched (a fade at its ends only) says so here, so that a piece of the row's
// layer lying wholly in that part may stay on the layer (RowLayer.Locate).
internal interface IRowLayerMask
{
    // Whether the mask leaves everything in box (in this element's coordinates) as it is.
    bool Clear(Rect box);
}
