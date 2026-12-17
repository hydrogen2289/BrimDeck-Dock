using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BrimDeck;

// The notices page's two lines that must keep their words at any width of the panel: the list's header and a row's text.
internal static class NoticeLines
{
    // A line of the page that is cut by its own size rather than by the page's: the header drops its count under the title when the
    // three do not fit side by side, and a row moves its time under the title when the title would be left too short to read.
    public const double HeadLine = 20, HeadGap = 2, CountLine = 15, CountLines = 2;
    public const double RowTitleLine = 18, RowPreviewLine = 17, RowGap = 1, RowTitleMinimum = 88, RowTimeReserve = 52;
    public const double Gap = 6;

    // Whether a row's time sits at the right of its title: when the title keeps at least RowTitleMinimum beside a time of the usual
    // width. It depends on the row's width alone, not on its words, so every row of the list is laid out the same way.
    public static bool TimeBesideTitle(double width) => width - Gap - RowTimeReserve >= RowTitleMinimum;

    // Whether the header's title, count and tools fit on one line.
    public static bool HeadFits(double width, double titleWidth, double countWidth, double toolsWidth)
        => titleWidth + Gap + countWidth + Gap + toolsWidth <= width;
}

// The list's header: the title with its count and, at the right, the tools (unread, all read, more). On one line while they fit; when
// they do not, the tools stay beside the title and the count, which carries the pause time, wraps under them instead of being cut.
// Children in order: title, count, tools.
internal sealed class NoticeHead : Panel
{
    private bool _stacked;

    protected override Size MeasureOverride(Size available)
    {
        var (title, count, tools) = (Children[0], Children[1], Children[2]);
        var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
        title.Measure(open); count.Measure(open); tools.Measure(open);
        double width = double.IsInfinity(available.Width) ? title.DesiredSize.Width + NoticeLines.Gap + count.DesiredSize.Width + NoticeLines.Gap + tools.DesiredSize.Width : available.Width;
        _stacked = !NoticeLines.HeadFits(width, title.DesiredSize.Width, count.DesiredSize.Width, tools.DesiredSize.Width);
        double line = Line(tools);
        if (!_stacked) return new Size(width, line);
        // The title gives way to the tools; the count has the whole width and at most two lines.
        title.Measure(new Size(Math.Max(0, width - tools.DesiredSize.Width - NoticeLines.Gap), NoticeLines.HeadLine));
        count.Measure(new Size(width, NoticeLines.CountLine * NoticeLines.CountLines));
        return new Size(width, line + NoticeLines.HeadGap + count.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (title, count, tools) = (Children[0], Children[1], Children[2]);
        double toolsX = Math.Max(0, final.Width - tools.DesiredSize.Width);
        double line = Line(tools), top = (line - NoticeLines.HeadLine) / 2;
        tools.Arrange(new Rect(toolsX, 0, tools.DesiredSize.Width, line));
        if (!_stacked)
        {
            title.Arrange(new Rect(0, top, title.DesiredSize.Width, NoticeLines.HeadLine));
            // The count sits a hair low, on the title's baseline as it did beside it.
            count.Arrange(new Rect(title.DesiredSize.Width + NoticeLines.Gap, top + 1, count.DesiredSize.Width, NoticeLines.HeadLine - 1));
            return final;
        }
        title.Arrange(new Rect(0, top, Math.Min(title.DesiredSize.Width, Math.Max(0, toolsX - NoticeLines.Gap)), NoticeLines.HeadLine));
        count.Arrange(new Rect(0, line + NoticeLines.HeadGap, final.Width, count.DesiredSize.Height));
        return final;
    }

    // The first line is as tall as the tools, at least HeadLine: the unread button, whose words are centred by their ink, can be one
    // device pixel taller (InkCentredText.FitHeight), and a shorter line cut it, which moved its words off its middle.
    private static double Line(UIElement tools) => Math.Max(NoticeLines.HeadLine, tools.DesiredSize.Height);
}

// A few pieces side by side on one line, whose last piece is left out whole when the line is too narrow for it, rather than cut:
// the turns' header ("‹ 4 轮 合计 37 分钟 · 距第一轮开始 1 小时 22 分钟") drops the time since the first turn in a narrow panel.
internal sealed class DroppingLine : Panel
{
    private bool _drop;

    protected override Size MeasureOverride(Size available)
    {
        var open = new Size(double.PositiveInfinity, available.Height);
        double width = 0, height = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(open);
            width += child.DesiredSize.Width; height = Math.Max(height, child.DesiredSize.Height);
        }
        _drop = InternalChildren.Count > 1 && width > available.Width;
        if (_drop) width -= InternalChildren[^1].DesiredSize.Width;
        return new Size(Math.Min(width, available.Width), height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (_drop && i == InternalChildren.Count - 1) { child.Arrange(new Rect(0, 0, 0, 0)); break; }
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, final.Height));
            x += child.DesiredSize.Width;
        }
        return final;
    }
}

// One line of text that ends in "…" where it is cut, measured for a panel whose width keeps changing. WPF lays out a TextBlock
// that trims its text again for every new width it is given, which costs 50 to 550 µs a line, against about 2 µs for one measured
// at a width it was measured at before (ReadmeMedia notice-resize, 2026-11-24). Dragging the panel's edges gave each of the notices
// page's lines a new width every frame, and those lines took most of the frame. A line that fits is measured once at its own width
// and keeps that measurement whatever width it is given; only a line that is cut is measured at the width it has. A line whose
// words, font or size changed (WPF marks its measurement out of date) is measured at its own width again.
internal sealed class FitLine(UIElement line)
{
    private static readonly Size Open = new(double.PositiveInfinity, double.PositiveInfinity);
    private double _natural = double.NaN;
    private bool _open;

    // The line's whole width.
    public double Natural { get { Refresh(); return _natural; } }

    public void Measure(double width, double height)
    {
        Refresh();
        if (_natural <= width) { if (!_open) { line.Measure(Open); _open = true; } }
        else { line.Measure(new Size(width, height)); _open = false; }
    }

    // A line that fits takes its own width, at the start of the room it has: at the right for one that runs right to left. Drawn
    // where WPF would draw it had it been measured at the whole width.
    public void Arrange(Rect room)
    {
        if (!_open || _natural >= room.Width) { line.Arrange(room); return; }
        bool turned = line is FrameworkElement element && element.Parent is FrameworkElement parent && element.FlowDirection != parent.FlowDirection;
        line.Arrange(new Rect(turned ? room.Right - _natural : room.X, room.Y, _natural, room.Height));
    }

    private void Refresh()
    {
        if (!double.IsNaN(_natural) && line.IsMeasureValid) return;
        line.Measure(Open);
        _natural = line.DesiredSize.Width; _open = true;
    }
}

// A FitLine as an element, for a line inside an ordinary panel.
internal sealed class FitLineBox : Decorator
{
    private FitLine? _fit;
    private UIElement? _for;

    private FitLine? Fit()
    {
        if (Child is null) return null;
        if (!ReferenceEquals(_for, Child)) { _fit = new FitLine(Child); _for = Child; }
        return _fit;
    }

    protected override Size MeasureOverride(Size available)
    {
        if (Fit() is not { } fit) return default;
        if (double.IsInfinity(available.Width)) return new Size(fit.Natural, Math.Min(available.Height, Child!.DesiredSize.Height));
        fit.Measure(available.Width, available.Height);
        return new Size(Math.Min(available.Width, fit.Natural), Child!.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        Fit()?.Arrange(new Rect(final));
        return final;
    }

    // The line's words changed: its whole width is measured again. A FitLine keeps the width it measured while the line's measure
    // stays valid, and a line measured again by the layout at its last room is valid again with that width out of date.
    public void Reset() { _for = null; InvalidateMeasure(); }

    // The line's whole width, and whether it is cut at the width it has now.
    public double Natural => Fit()?.Natural ?? 0;
    public bool Cut => Natural > ActualWidth + .5;
}

// A vertical stack in a scroll viewer that lays out again only the children in view. The notices page lists every notice of the
// day, and while the panel's edges were dragged each of them was laid out again for each frame, scrolled out of view or not: with
// thirty rows that was about sixty lines cut with an ellipsis a frame (ReadmeMedia notice-resize, 2026-11-24). A child out of view
// keeps the width it was last laid out at, and is laid out at the stack's width as it comes into view (the viewer's scrolling asks
// for that). Out of view, a child keeps the height it had, so a child whose height follows its width (the focus's wrapped messages)
// is laid out at the new width once the size has stopped changing for SettleAfter. The children starting above the view that change
// height move the view with them, while the width changes and as it settles, so what is in view stays where it is.
internal sealed class ViewportStack : Panel
{
    // How far beyond the viewer's edges a child still counts as in view.
    private const double Slack = 48;
    private static readonly TimeSpan SettleAfter = TimeSpan.FromMilliseconds(160);
    // The width each child was last measured at, and the children left at that width by the last measuring.
    private readonly Dictionary<UIElement, double> _widths = [];
    private readonly HashSet<UIElement> _held = [];
    private ScrollViewer? _viewer;
    private System.Windows.Threading.DispatcherTimer? _settle;
    // The next measuring lays out every child, held or not.
    private bool _all;

    public ViewportStack()
    {
        Loaded += (_, _) => Watch(FindViewer());
        Unloaded += (_, _) => { Watch(null); _settle?.Stop(); };
    }

    // Lays out the held children at the stack's width once no new width has come for SettleAfter.
    private void SettleLater()
    {
        if (_settle is null)
        {
            _settle = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = SettleAfter };
            _settle.Tick += (_, _) => { _settle.Stop(); if (_held.Count > 0) { _all = true; InvalidateMeasure(); } };
        }
        _settle.Stop(); _settle.Start();
    }

    private ScrollViewer? FindViewer()
    {
        for (var node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer) return viewer;
        return null;
    }

    private void Watch(ScrollViewer? viewer)
    {
        if (ReferenceEquals(viewer, _viewer)) return;
        if (_viewer is not null) _viewer.ScrollChanged -= Scrolled;
        _viewer = viewer;
        if (_viewer is not null) _viewer.ScrollChanged += Scrolled;
    }

    private void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_held.Count > 0 && ReferenceEquals(e.OriginalSource, _viewer) && (e.VerticalChange != 0 || e.ViewportHeightChange != 0)) InvalidateMeasure();
    }

    // The part of the stack the viewer shows, in the stack's own coordinates, from the last layout; null when that is not known.
    private Rect? View()
    {
        if (_viewer is not { ViewportHeight: > 0 } viewer || RenderSize.Height <= 0 || !viewer.IsAncestorOf(this)) return null;
        try
        {
            var shown = TransformToAncestor(viewer).Inverse?.TransformBounds(new Rect(0, 0, viewer.ViewportWidth, viewer.ViewportHeight));
            return shown is { } rect ? new Rect(rect.X, rect.Y - Slack, rect.Width, rect.Height + 2 * Slack) : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    protected override Size MeasureOverride(Size available)
    {
        var view = double.IsInfinity(available.Width) ? null : View();
        bool all = _all;
        _all = false;
        _held.Clear();
        // before: where the children were laid out last; above: how much the children that start above the view grew. The first
        // child that starts in view keeps its place in the view, as a browser keeps the content in view in place.
        double y = 0, before = 0, above = 0, widest = 0;
        foreach (UIElement child in InternalChildren)
        {
            double height = child.DesiredSize.Height;
            bool known = _widths.TryGetValue(child, out double width);
            if (!all && known && width != available.Width && child.IsMeasureValid && view is { } shown && (y + height < shown.Top || y > shown.Bottom))
                _held.Add(child);
            else
            {
                child.Measure(new Size(available.Width, double.PositiveInfinity));
                _widths[child] = available.Width;
                if (known && view is { } at && before < at.Top + Slack - .5) above += child.DesiredSize.Height - height;
            }
            y += child.DesiredSize.Height; before += height;
            widest = Math.Max(widest, child.DesiredSize.Width);
        }
        if (_held.Count > 0) SettleLater();
        if (above != 0 && _viewer is { } viewer) viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset + above));
        return new Size(double.IsInfinity(available.Width) ? widest : Math.Min(widest, available.Width), y);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double y = 0;
        foreach (UIElement child in InternalChildren)
        {
            double height = child.DesiredSize.Height;
            child.Arrange(new Rect(0, y, _held.Contains(child) ? _widths[child] : final.Width, height));
            y += height;
        }
        return final;
    }

    protected override void OnVisualChildrenChanged(DependencyObject? added, DependencyObject? removed)
    {
        base.OnVisualChildrenChanged(added, removed);
        if (removed is UIElement gone) { _widths.Remove(gone); _held.Remove(gone); }
    }
}

// What a row says: the title and when, and a line of preview. The time sits at the right of the title; when that would leave the
// title under RowTitleMinimum it moves to the front of the preview line, so the title is read whole. Children in order: title,
// time, preview. EndRoom is kept free at the right end of the title line for a button over the row (the row's bin, shown under the
// pointer), which the time gives its place to.
internal sealed class NoticeRowTexts : Panel
{
    private FitLine? _title, _preview;
    private double _endRoom;

    // The raster includes transparent padding around the ink. Keep each bitmap
    // inside its line so the title's padding cannot obscure the preview's backdrop.
    protected override void OnVisualChildrenChanged(DependencyObject? added, DependencyObject? removed)
    {
        base.OnVisualChildrenChanged(added, removed);
        if (added is BrowserLabel line) line.ClipToBounds = true;
    }

    public double EndRoom
    {
        get => _endRoom;
        set
        {
            if (_endRoom == value) return;
            _endRoom = value;
            Children[1].Visibility = value > 0 && NoticeLines.TimeBesideTitle(ActualWidth) ? Visibility.Hidden : Visibility.Visible;
            InvalidateArrange();
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        // The two line heights are fixed. An auto scrollbar can measure the list
        // at two widths before arranging it once. Only shape text at the final width.
        double width = available.Width;
        if (double.IsPositiveInfinity(width))
        {
            var time = Children[1];
            time.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _title ??= new FitLine(Children[0]);
            width = _title.Natural + NoticeLines.Gap + time.DesiredSize.Width;
        }
        return new Size(width, NoticeLines.RowTitleLine + NoticeLines.RowGap + NoticeLines.RowPreviewLine);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var time = Children[1];
        var title = _title ??= new FitLine(Children[0]);
        var preview = _preview ??= new FitLine(Children[2]);
        time.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double timeWidth = time.DesiredSize.Width;
        double secondY = NoticeLines.RowTitleLine + NoticeLines.RowGap;
        bool beside = NoticeLines.TimeBesideTitle(final.Width);
        double remaining = Math.Max(0, final.Width - timeWidth - NoticeLines.Gap);
        // The title's width beside the time, or alone on its line; either leaves EndRoom free.
        double titleWidth = Math.Max(0, beside ? final.Width - Math.Max(timeWidth, _endRoom) - NoticeLines.Gap
            : _endRoom > 0 ? final.Width - _endRoom - NoticeLines.Gap : final.Width);
        title.Measure(titleWidth, NoticeLines.RowTitleLine);
        preview.Measure(beside ? final.Width : remaining, NoticeLines.RowPreviewLine);
        if (beside)
        {
            time.Arrange(new Rect(Math.Max(0, final.Width - timeWidth), 0, timeWidth, NoticeLines.RowTitleLine));
            title.Arrange(new Rect(0, 0, titleWidth, NoticeLines.RowTitleLine));
            preview.Arrange(new Rect(0, secondY, final.Width, NoticeLines.RowPreviewLine));
        }
        else
        {
            title.Arrange(new Rect(0, 0, titleWidth, NoticeLines.RowTitleLine));
            time.Arrange(new Rect(0, secondY, timeWidth, NoticeLines.RowPreviewLine));
            preview.Arrange(new Rect(timeWidth + NoticeLines.Gap, secondY, remaining, NoticeLines.RowPreviewLine));
        }
        return final;
    }
}

// The focus's buttons: delete and the actions flow from the left, Gap apart (the panel sets the space; the buttons' own margins are
// added to it), and wrap to a new line where one does not fit; with MainLast, the last child (the main button) sits at the right
// end of the last line it lands on. To keep the row on one line as the column narrows, in this order: the main button shows an
// icon instead of its words (CompactMain), the Optional button is left out, and the space between the buttons shrinks down to
// LeastGap. Only where even that does not fit do the buttons wrap, all of them shown, so none is cut off.
internal sealed class NoticeButtons : Panel
{
    public const double LineGap = 8, Gap = 8, LeastGap = 6;
    public bool MainLast { get; set; }
    // Turns the main button, last, into a round icon (true) or back into its words (false).
    public Action<bool>? CompactMain { get; set; }
    // A button that is left out where the row would not otherwise fit one line (copy: the right-click menu on the words copies too).
    public UIElement? Optional { get; set; }
    private bool _compact, _dropped;
    private double _fullMain, _optionalWidth, _gap = Gap;
    private readonly List<Point> _at = [];

    protected override Size MeasureOverride(Size available)
    {
        _at.Clear();
        var open = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (UIElement child in Children) child.Measure(open);
        _gap = Gap;
        if (!double.IsInfinity(available.Width)) Fit(available.Width, open);
        double x = 0, y = 0, line = 0, widest = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            if (child.Visibility == Visibility.Collapsed) { _at.Add(default); continue; }
            var (w, h) = (child.DesiredSize.Width, child.DesiredSize.Height);
            if (x > 0 && x + w > available.Width) { y += line + LineGap; x = 0; line = 0; }
            // The main button, last, goes to the right end of its line (or, on a line of its own, of the row).
            double at = MainLast && i == Children.Count - 1 && !double.IsInfinity(available.Width) ? Math.Max(x, available.Width - w) : x;
            _at.Add(new Point(at, y));
            x = at + w + _gap; line = Math.Max(line, h); widest = Math.Max(widest, at + w);
        }
        return new Size(double.IsInfinity(available.Width) ? widest : available.Width, y + line);
    }

    // Chooses the main button's face, whether the optional button shows and the space between the buttons for this width.
    private void Fit(double width, Size open)
    {
        var main = MainLast && Children.Count > 1 ? Children[^1] : null;
        var optional = Optional is not null && Children.Contains(Optional) ? Optional : null;
        // The widths with the words and with the optional button, kept from when they showed.
        if (main is not null && !_compact) _fullMain = main.DesiredSize.Width;
        if (optional is not null && !_dropped) _optionalWidth = optional.DesiredSize.Width;
        double rest = 0; int count = 0;
        foreach (UIElement child in Children)
            if (!ReferenceEquals(child, main) && !ReferenceEquals(child, optional) && child.Visibility != Visibility.Collapsed) { rest += child.DesiredSize.Width; count++; }
        static double Row(double widths, int count, double gap) => widths + Math.Max(0, count - 1) * gap;
        int mains = main is null ? 0 : 1, optionals = optional is null ? 0 : 1;

        bool compact = main is not null && CompactMain is not null && Row(rest + _optionalWidth * optionals + _fullMain, count + optionals + mains, Gap) > width;
        if (compact != _compact && CompactMain is { } compactMain) { _compact = compact; compactMain(compact); main!.Measure(open); }
        double mainWidth = main is null ? 0 : _compact ? main.DesiredSize.Width : _fullMain;

        // The optional button is left out only where the row then fits one line: where it wraps anyway, there is room for it.
        bool drop = optional is not null && Row(rest + _optionalWidth + mainWidth, count + 1 + mains, Gap) > width
            && Row(rest + mainWidth, count + mains, LeastGap) <= width;
        if (optional is not null && drop != _dropped)
        {
            _dropped = drop;
            optional.Visibility = drop ? Visibility.Collapsed : Visibility.Visible;
            optional.Measure(open);
        }

        int shown = count + mains + (optional is not null && !_dropped ? 1 : 0);
        double widths = rest + mainWidth + (optional is not null && !_dropped ? _optionalWidth : 0);
        if (shown > 1 && Row(widths, shown, Gap) > width && Row(widths, shown, LeastGap) <= width)
            _gap = Math.Floor((width - widths) / (shown - 1) * 2) / 2;
    }

    protected override Size ArrangeOverride(Size final)
    {
        for (int i = 0; i < Children.Count && i < _at.Count; i++)
            Children[i].Arrange(new Rect(_at[i], Children[i].DesiredSize));
        return final;
    }
}

// A scrolling column that fades out at its foot into the panel, whatever the panel is made of: the fade is a mask on the viewer
// (the content shows through it less and less), not a color laid over it that would have to match the surface, its gradient, its
// texture or the glass. The content leaves the same height free below it, so scrolled to its end the last line is not in the fade.
// The mask is there only while more of the content lies below: under a mask WPF draws the text in a layer of its own, where a
// light theme's text stays grayscale even with the ClearType hint (TextClarity). Content that fits, or a column scrolled to its
// end, has no mask.
internal static class NoticeFade
{
    // A mask on the whole viewer also puts the fully visible rows on a transparent
    // layer. Limit the list's fade to the rows crossing its foot. The stack is the
    // viewer's direct content and scrolls in DIPs, with only a bottom margin.
    public static void Rows(ScrollViewer viewer, Panel list, double height)
    {
        void Fit()
        {
            double end = viewer.VerticalOffset + viewer.ViewportHeight;
            double start = Math.Max(viewer.VerticalOffset, end - height);
            bool more = viewer.ViewportHeight > 0 && viewer.VerticalOffset < viewer.ScrollableHeight - 1;
            foreach (UIElement row in list.Children)
            {
                double y = VisualTreeHelper.GetOffset(row).Y;
                bool fade = more && y < end && y + row.RenderSize.Height > start;
                if (fade)
                {
                    var mask = row.OpacityMask as LinearGradientBrush ?? new LinearGradientBrush(Colors.Black, Colors.Transparent, 90)
                        { MappingMode = BrushMappingMode.Absolute };
                    mask.StartPoint = new Point(0, start - y);
                    mask.EndPoint = new Point(0, end - y);
                    if (row.OpacityMask == mask) continue;
                    row.OpacityMask = mask;
                }
                else if (row.OpacityMask != null) row.OpacityMask = null;
                else continue;
                BrowserLabel.RefreshBackground(row);
            }
        }
        viewer.ScrollChanged += (_, _) => Fit();
        list.SizeChanged += (_, _) => Fit();
        viewer.Loaded += (_, _) => Fit();
    }

    public static void Foot(ScrollViewer viewer, double height)
    {
        // Only the alpha of the mask's colors counts: opaque down to the fade, transparent at the foot.
        var shown = new GradientStop(Color.FromArgb(255, 0, 0, 0), 1);
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0));
        mask.GradientStops.Add(shown);
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1));
        void Fit()
        {
            shown.Offset = viewer.ActualHeight > height ? 1 - height / viewer.ActualHeight : 0;
            bool more = viewer.ScrollableHeight > 1 && viewer.VerticalOffset < viewer.ScrollableHeight - 1;
            if (!ReferenceEquals(viewer.OpacityMask, more ? mask : null)) viewer.OpacityMask = more ? mask : null;
        }
        viewer.SizeChanged += (_, _) => Fit();
        viewer.ScrollChanged += (_, _) => Fit();
        Fit();
    }
}
