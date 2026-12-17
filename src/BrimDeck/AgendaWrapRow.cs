using System.Windows;
using System.Windows.Controls;

namespace BrimDeck;

// Lays its children out left to right, Gap apart, starting a new line LineGap below where the next does not fit: the forms' "重复"
// and "提醒", which go one under the other on a narrow column.
//
// The lines are broken in Arrange as Measure broke them. With layout rounding the width the row is given back can be a fraction of a
// pixel narrower than the one it measured (at 125 % the 6 between the two fields lands half way between two device pixels, and the
// row's width is rounded down for some lengths of their words); breaking again at that width put "提醒" on a second line the row had
// not made room for, so it was cut off (issue 326).
internal sealed class AgendaWrapRow : Panel
{
    public double Gap { get; set; } = 6;
    public double LineGap { get; set; } = 6;
    // The widest line as Measure laid them out.
    private double _widest;

    protected override Size MeasureOverride(Size available)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + Gap + size.Width > available.Width) { y += line + LineGap; x = 0; line = 0; }
            x += (x > 0 ? Gap : 0) + size.Width;
            line = Math.Max(line, size.Height);
            widest = Math.Max(widest, x);
        }
        _widest = widest;
        return new Size(widest, y + line);
    }

    protected override Size ArrangeOverride(Size final)
    {
        // No line Measure kept is wider than _widest, and every break it made was past its available width, which is at least that.
        double room = Math.Max(final.Width, _widest);
        double x = 0, y = 0, line = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + Gap + size.Width > room) { y += line + LineGap; x = 0; line = 0; }
            if (x > 0) x += Gap;
            child.Arrange(new Rect(x, y, size.Width, size.Height));
            x += size.Width;
            line = Math.Max(line, size.Height);
        }
        return final;
    }
}
