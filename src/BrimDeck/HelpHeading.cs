using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BrimDeck;

// A label followed by its info icon. The label is centered in the height the panel is given, and the icon's center goes on
// the middle of the label's glyphs. The glyphs sit at a different height in the label's box at each display scale (more so
// in Display mode, which snaps the baseline to device pixels), and a fixed offset cannot follow them: at 150% a 1 DIP nudge
// measured at another scale left the icon 1.5 pixels low. The baseline is measured in the label's own formatting mode.
internal sealed class HelpHeading : Panel
{
    private readonly TextBlock _label;
    private readonly FrameworkElement _icon;
    private readonly TranslateTransform _shift = new();

    // The heading only as tall as its label, the icon's box reaching past it: for a title whose line lines up with something
    // beside it at the top (a round choice's circle), which a taller heading would push down.
    public bool LabelHeight { get; init; }

    // The label centred in the heading's height by its letters as drawn (StepLine.Middle), not by its line box: for a
    // heading stretched to a row whose other words are centred that way, such as the settings buttons' text.
    public bool InkCentred { get; init; }

    public HelpHeading(TextBlock label, FrameworkElement icon)
    {
        _label = label; _icon = icon;
        label.VerticalAlignment = VerticalAlignment.Top; icon.VerticalAlignment = VerticalAlignment.Top; icon.RenderTransform = _shift;
        Children.Add(label); Children.Add(icon);
    }

    protected override Size MeasureOverride(Size available)
    {
        var free = new Size(double.PositiveInfinity, available.Height);
        _label.Measure(free); _icon.Measure(free);
        return new Size(_label.DesiredSize.Width + _icon.DesiredSize.Width, LabelHeight ? _label.DesiredSize.Height : Math.Max(_label.DesiredSize.Height, _icon.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // Rounded as layout rounding would round it, so the baseline below is measured from where the label really is.
        double ink = _label.Margin.Top + StepLine.Middle(_label, scale);
        double top = Math.Round((final.Height / 2 - (InkCentred ? ink : _label.DesiredSize.Height / 2)) * scale) / scale;
        _label.Arrange(new Rect(0, top, _label.DesiredSize.Width, _label.DesiredSize.Height));
        double middle = top + ink;
        _icon.Arrange(new Rect(_label.DesiredSize.Width, middle - _icon.DesiredSize.Height / 2, _icon.DesiredSize.Width, _icon.DesiredSize.Height));
        // Layout rounding moves the icon's box, and again the mark inside it, to whole device pixels; at 150% the two
        // together left the mark half a pixel low. The shift takes the remainder back.
        var mark = (_icon as Decorator)?.Child as FrameworkElement ?? _icon;
        double center = VisualTreeHelper.GetOffset(_icon).Y + mark.TranslatePoint(new Point(0, mark.RenderSize.Height / 2), _icon).Y;
        _shift.Y = middle - center;
        return final;
    }

    // The baseline moves with the display scale even when the label's size in DIPs stays the same.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) => InvalidateArrange();
}
