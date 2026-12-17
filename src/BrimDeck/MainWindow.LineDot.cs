using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using BrimDeck.Core;

namespace BrimDeck;

// The indicator's unread dot: whenever the notices are on (the notices page shown), the dot is (DeckSettings.NoticeLineDot) and a notice is unread, a dot in the theme's accent past the
// indicator's end, LineDotGap from it and centred on its midline, as wide as the indicator is thick and LineDotGrow more (at most
// LineDotMost), in a ring of the surface's color, so that a dot whose accent is close to the wallpaper still shows. It counts
// as part of the indicator for the pointer (HoverZoneOnStage).
// The dot lies in HoverZone, which a notice covering the island hides (SetIslandCovered): the notice's motion plays as it always
// has, and the dot shows again once the notice is over. It appears with the collapsed content when the panel closes into the
// indicator and goes as the panel opens (SetExpanded).
public partial class MainWindow
{
    private const double LineDotGap = 4, LineDotGrow = 3, LineDotMost = 10;
    private Ellipse? _lineDot;

    // The dot's top and width, in DIPs, for the indicator drawn from top to top + thickness, on whole device pixels: the indicator's
    // edges as the layout rounds them, and a dot as many more pixels tall as an even number, so that its middle falls exactly on
    // the indicator's.
    private (double Top, double Size) LineDotBox(double top, double thickness, double dpi)
    {
        double s = CompactMusicLayout.SafeScale(_scale);
        int first = (int)Math.Round(top * dpi, MidpointRounding.AwayFromZero), last = (int)Math.Round((top + thickness) * dpi, MidpointRounding.AwayFromZero);
        int line = Math.Max(1, last - first), dot = (int)Math.Max(1, Math.Ceiling(Math.Min(thickness + LineDotGrow * s, LineDotMost * s) * dpi - .001));
        if ((dot - line) % 2 != 0) dot++;
        return ((first - (dot - line) / 2) / dpi, dot / dpi);
    }

    // How far the dot reaches past the indicator's end while it shows; 0 while it does not.
    private double LineDotReach => _lineDot is { Visibility: Visibility.Visible } dot && Collapsed.Style == CompactStyle.Line
        ? System.Windows.Controls.Canvas.GetLeft(dot) - Island.ActualWidth + dot.Width : 0;

    // Whether a notice is unread for the dot: the indicator at rest, the dot switched on and the profile showing notices (either
    // switch, DeckSettings.NoticesOn).
    private bool LineDotWanted => !_expanded && Collapsed.Style == CompactStyle.Line && Settings.NoticeLineDot
        && Settings.NoticesOn && _app.Notices is { } center && UnreadCount(center.Hub) > 0;

    // Places the dot for the surface SetExpanded moves to (width, height, top: the indicator's at rest) and fades it in with the
    // collapsed content (track), or out as the panel opens.
    private void PlaceLineDot(bool indicator, double width, double height, double top, int duration, Track track, IEasingFunction easing)
    {
        if (_lineDot is null)
        {
            if (!indicator) return;
            _lineDot = new Ellipse { IsHitTestVisible = false, Opacity = 0, Visibility = Visibility.Collapsed };
            // On a canvas of no size: HoverZone's grid is as large as what it holds, and a dot laid out in it was cut off where it
            // passed the grid's edge.
            var holder = new System.Windows.Controls.Canvas { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
            holder.Children.Add(_lineDot);
            HoverZone.Children.Add(holder);
        }
        if (indicator)
        {
            double dpi = _pixelsPerDip > 0 ? _pixelsPerDip : VisualTreeHelper.GetDpi(this).DpiScaleX, s = CompactMusicLayout.SafeScale(_scale);
            var (y, size) = LineDotBox(top, height, dpi);
            _lineDot.Width = _lineDot.Height = size;
            _lineDot.StrokeThickness = Math.Max(1 / dpi, DevicePixels.Up(s, dpi));
            System.Windows.Controls.Canvas.SetLeft(_lineDot, DevicePixels.Up(width + LineDotGap * s, dpi));
            System.Windows.Controls.Canvas.SetTop(_lineDot, y);
        }
        PaintLineDot();
        UpdateLineDot();
        Animate(_lineDot, OpacityProperty, indicator ? 1 : 0, duration, track, easing);
    }

    // The dot's colors, from the theme: the accent inside the surface's ring.
    private void PaintLineDot()
    {
        if (_lineDot is null) return;
        _lineDot.Fill = UI.Brush(Look.Hex("accent"));
        _lineDot.Stroke = UI.Brush(Look.Hex("surface"));
    }

    // Shows or hides the dot as notices are read and arrive, the setting changes or the indicator comes and goes.
    private void UpdateLineDot()
    {
        if (_lineDot is null) return;
        _lineDot.Visibility = LineDotWanted ? Visibility.Visible : Visibility.Collapsed;
    }
}
