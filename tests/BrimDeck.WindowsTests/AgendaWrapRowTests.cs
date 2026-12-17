using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BrimDeck;

// The forms' row of "重复" and "提醒" (AgendaWrapRow) under layout rounding at 125 %: the 6 between the two fields puts their total
// half way between two device pixels, and for some lengths of their words the row's width is rounded down by 0.4. Given back that
// width it must keep the lines it measured instead of putting "提醒" on a second line it made no room for (issue 326).
internal static class AgendaWrapRowTests
{
    public static void Run(Action<string, bool> check)
    {
        // 91.2 + 6 + 120.8 = 218, which is 272.5 device pixels: rounded to 272, the row asks for 217.6.
        var (row, repeat, remind) = Row();
        row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = row.DesiredSize;
        row.Arrange(new Rect(0, 0, desired.Width, desired.Height));
        var slot = LayoutInformation.GetLayoutSlot(remind);
        Console.WriteLine($"  (row asks for {desired.Width:0.##} x {desired.Height:0.##}; second field at {slot.Left:0.##}, {slot.Top:0.##})");
        check("at 125 % a row whose width rounds down keeps both fields on its one line",
            desired.Width < 218 && slot.Top == 0 && slot.Left > LayoutInformation.GetLayoutSlot(repeat).Right);

        (row, repeat, remind) = Row();
        row.Measure(new Size(150, double.PositiveInfinity));
        desired = row.DesiredSize;
        row.Arrange(new Rect(0, 0, 150, desired.Height));
        slot = LayoutInformation.GetLayoutSlot(remind);
        check("a row too narrow for both still puts the second under the first, within the height it asked for",
            slot.Left == 0 && slot.Top > 0 && slot.Bottom <= desired.Height + 0.01);
    }

    private static (AgendaWrapRow Row, FrameworkElement Repeat, FrameworkElement Remind) Row()
    {
        var repeat = new Border { Width = 91.2, Height = 28 };
        var remind = new Border { Width = 120.8, Height = 28 };
        var row = new AgendaWrapRow { UseLayoutRounding = true, Children = { repeat, remind } };
        VisualTreeHelper.SetRootDpi(row, new DpiScale(1.25, 1.25));
        return (row, repeat, remind);
    }
}
