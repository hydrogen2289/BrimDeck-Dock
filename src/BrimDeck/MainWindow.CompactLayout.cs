using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BrimDeck.Core;

namespace BrimDeck;

// The collapsed row's sizes for any width and height the user sets. The collapsed shape (CollapsedGeometry) gives the row's
// width in DIPs and a height scale; nothing is scaled by a transform. Sizes and font sizes are computed directly and
// positions fall on whole device pixels, so the text keeps ClearType and the pixel snapping of the default size.
public partial class MainWindow
{
    // The shape the collapsed row was last built for; a new shape rebuilds it. The hook runs on every shape change and on every
    // open and close, so it only rebuilds when something it depends on has changed.
    private CollapsedShape? _compactRendered;
    private bool _compactRendering;

    // The row's width. The notch's shoulders and bottom corners keep their sizes at every height while its inset shrinks with
    // the height, so the row also keeps clear of both curves: at least the shoulder plus the corner radius from each end,
    // which is within the default 30 DIP inset at the default height.
    private static double CompactContentWidth(CollapsedShape shape)
    {
        double width = double.IsFinite(shape.ContentWidth) ? Math.Max(0, shape.ContentWidth) : 0;
        if (shape.Style != CompactStyle.Notch) return width;
        double curves = (double.IsFinite(shape.Shoulder) ? Math.Max(0, shape.Shoulder) : 0) + (double.IsFinite(shape.BottomRadius) ? Math.Max(0, shape.BottomRadius) : 0);
        double surface = double.IsFinite(shape.Surface.Width) ? Math.Max(0, shape.Surface.Width) : 0;
        return Math.Min(width, Math.Max(0, surface - 2 * curves));
    }

    // While an end of the surface is dragged (ApplyResize), the row is built again at most once in RowWait: building it, laying it
    // out and drawing it took about 6.5 ms a frame with a full row (2026-12-07), more than a 165 Hz frame. The surface follows the
    // pointer every frame; between builds the row keeps the box it was built for, centred, so the moving ends uncover or cover a
    // few DIPs of the margin beside it and nothing is cut. The wait is four times what the last build took, between 16 and 40 ms,
    // so a row that builds quickly still follows at about 60 builds a second. The size the drag stops at is built at once
    // (CatchUpRow). Not for the line or a notch on a side edge, which are laid out in other ways.
    private bool _rowWaits;
    private long _rowBuiltAt;
    private double _rowWait;
    private const double RowWaitLeast = 16, RowWaitMost = 40;

    private bool RowWaitsFor(CollapsedShape shape)
        => _rowWaits && !_compactRendering && _compactRendered is { } built && built.Style == shape.Style && built.Style != CompactStyle.Line && !ColumnFor(shape.Style)
            && built.Scale == shape.Scale && built.Surface.Height == shape.Surface.Height
            && System.Diagnostics.Stopwatch.GetElapsedTime(_rowBuiltAt).TotalMilliseconds < _rowWait;

    // The drag came to rest (or the pointer held still) on a size the row was not built for.
    private void CatchUpRow()
    {
        if (_expanded || Equals(Collapsed, _compactRendered)) return;
        ApplyCollapsedLayout();
    }

    // Runs several times for one change; every value is computed from the shape alone, so repeating it changes nothing.
    partial void ApplyCompactGeometry(CollapsedShape shape)
    {
        // A row waiting for its next build during a drag keeps the box of the shape it was built for (RowWaitsFor).
        bool waits = RowWaitsFor(shape);
        if (waits) shape = _compactRendered!;
        double scale = CompactMusicLayout.SafeScale(shape.Scale), dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (ColumnFor(shape.Style))
        {
            // A notch on a side edge: the column across it and its length down the edge (MainWindow.CompactColumn.cs). The content is
            // upright (IslandContent), so its width is the notch's depth.
            Compact.Width = SnapDown(ColumnWidth(shape), dpi);
            Compact.Height = SnapDown(CompactContentWidth(shape), dpi);
        }
        else
        {
            Compact.Width = SnapDown(CompactContentWidth(shape), dpi);
            // The content box: the 24 DIP row with a DIP above and below, as at the default height.
            Compact.Height = Math.Max(1, CompactMusicLayout.Whole(26 * scale));
        }
        if (shape.Style == CompactStyle.Line)
        {
            // The progress bar is as thick as the indicator, at least one device pixel, and rounded at its ends. On a side edge it
            // runs down the screen (MainWindow.Edge.cs).
            double thickness = double.IsFinite(shape.Surface.Height) && shape.Surface.Height > 0 ? shape.Surface.Height : 4;
            thickness = Math.Max(1, Math.Round(thickness * dpi, MidpointRounding.AwayFromZero)) / dpi;
            if (_frame.Across) MusicIndicator.Width = thickness; else MusicIndicator.Height = thickness;
            MusicIndicator.CornerRadius = new CornerRadius(thickness / 2);
        }
        // RenderCompact runs this hook again; by then the shape matches, so this does not repeat.
        if (!waits && !Equals(shape, _compactRendered) && !_compactRendering)
        {
            _compactRendered = shape; _compactRendering = true;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { RenderCompact(); } finally { _compactRendering = false; }
            _rowBuiltAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _rowWait = Math.Clamp(4 * System.Diagnostics.Stopwatch.GetElapsedTime(started, _rowBuiltAt).TotalMilliseconds, RowWaitLeast, RowWaitMost);
        }
    }

    private enum RegionAnchor { Left, Center, Right }
    // Rounded down to whole device pixels, so regions never add up to more than the row.
    private static double SnapDown(double value, double dpi) => DevicePixels.Down(value, dpi);
    private static double Snap(double value, double dpi) => double.IsFinite(value) && dpi > 0 ? Math.Round(value * dpi, MidpointRounding.AwayFromZero) / dpi : 0;

    // A region of the given width holding one element, centred vertically in the row. The element keeps its size and is
    // anchored to one side (after a leading gap, if any); a region narrower than that cuts the other side off.
    // The element's midline (CompactLine.Middle of its height) is put on the row's, which every part of the row shares. top: where
    // the element starts instead, for a text placed by its baseline (BaselineTop).
    private static FrameworkElement CompactRegion(FrameworkElement child, double width, double childWidth, double childHeight, double row, RegionAnchor anchor, double dpi, double leading = 0, double? top = null)
    {
        double w = SnapDown(width, dpi), cw = Math.Max(0, double.IsFinite(childWidth) ? childWidth : 0), ch = Math.Max(0, double.IsFinite(childHeight) ? childHeight : 0);
        double left = anchor switch { RegionAnchor.Right => w - cw, RegionAnchor.Center => (w - cw) / 2, _ => Math.Min(leading, w) };
        var region = new Canvas { Width = w, Height = row, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        child.Width = cw; child.HorizontalAlignment = HorizontalAlignment.Left; child.VerticalAlignment = VerticalAlignment.Top;
        // A text placed by its baseline is kept off the layout's rounding, which would move it and the baseline with it.
        if (top is not null) child.UseLayoutRounding = false;
        Canvas.SetLeft(child, Snap(left, dpi)); Canvas.SetTop(child, top ?? CompactLine.Top(row, ch, dpi));
        region.ClipToBounds = left < 0 || left + cw > w + .001;
        region.Children.Add(child);
        return region;
    }
}
