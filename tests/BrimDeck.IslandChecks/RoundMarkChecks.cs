using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BrimDeck;
using BrimDeck.Core;
using BrimDeck.Core.Agents;

// The round marks of the collapsed row and of the notices (CompactStacks): an application's icon, a glyph on a plate, a call, and a
// coding agent's icon in its state's ring for every state. Each is laid out in a host that rounds its layout, as a window does, at
// several scales; every circle and face inside a mark must share the mark's middle, and inside the state's badge the badge's middle.
// Laid out with rounding, a face 1.5 DIP inside its ring was put 2 DIP in on the left and the top, once per circle, so the icon stood
// about a DIP right of and below its ring.
//   dotnet run -c Release --project tests/BrimDeck.IslandChecks -- rings [folder]
// With a folder given, the marks at scale 1 are also saved there drawn at 400 %, with the mark's middle lines drawn in.
internal static class RoundMarkChecks
{
    private const double Allowed = .01;

    public static int Run(string? folder)
    {
        int failures = 0, checks = 0;
        var look = PanelTheme.Main;
        foreach (double scale in new[] { .875, 1, 1.125, 1.25, 1.5 })
        {
            double s = CompactMusicLayout.SafeScale(scale), diameter = CompactStacks.Diameter(s);
            var marks = new List<(string Name, FrameworkElement Mark)>
            {
                ("letter", CompactStacks.Icon(null, diameter, s, look, "Q", Colors.Orange)),
                ("plate", CompactStacks.Plate(diameter, s, look, new Ellipse { Width = Math.Round(diameter * .5), Height = Math.Round(diameter * .5), Fill = Brushes.Red })),
                ("call ringing", CompactStacks.Call(diameter, s, look, true, false)),
                ("call stopped", CompactStacks.Call(diameter, s, look, false, false)),
                ("bell", CompactStacks.Bell(diameter, s, look)),
                ("mail", CompactStacks.Icon(null, diameter, s, look, "M", Colors.Orange, "glyph:mail")),
                ("event", CompactStacks.Icon(null, diameter, s, look, "E", Colors.Orange, "glyph:calendar")),
                ("warning", CompactStacks.Icon(null, diameter, s, look, "W", Colors.Orange, "glyph:warning:orange")),
                ("rain", CompactStacks.Icon(null, diameter, s, look, "R", Colors.Orange, "glyph:cloud")),
            };
            foreach (var state in Enum.GetValues<AgentState>())
                marks.Add(($"agent {state}", CompactStacks.State(CompactStacks.Icon(null, diameter, s, look, "C", Colors.DodgerBlue), state, s, look, false)));
            foreach (var (name, mark) in marks)
            {
                var host = new Canvas { Width = 80, Height = 80, UseLayoutRounding = true };
                Canvas.SetLeft(mark, 10); Canvas.SetTop(mark, 10);
                host.Children.Add(mark);
                host.Measure(new Size(80, 80)); host.Arrange(new Rect(0, 0, 80, 80)); host.UpdateLayout();
                if (folder is not null && scale == 1) Save(folder, name, host, mark);
                foreach (var (element, centre, of) in Centred(mark))
                {
                    var box = element.TransformToAncestor(mark).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    var middle = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
                    double off = Math.Max(Math.Abs(middle.X - centre.X), Math.Abs(middle.Y - centre.Y));
                    checks++;
                    if (off > Allowed)
                    {
                        failures++;
                        Console.WriteLine($"FAIL x{scale}: {name}: a {element.GetType().Name} {box.Width:0.##} wide stands at {middle.X:0.###},{middle.Y:0.###}, the {of}'s middle is {centre.X:0.###},{centre.Y:0.###}");
                    }
                }
            }
        }
        Console.WriteLine(failures == 0 ? $"PASS: every circle and face of the round marks stands at its mark's middle ({checks} checked)" : $"{failures} of {checks} off their middle");
        return failures == 0 ? 0 : 1;
    }

    private static void Save(string folder, string name, Canvas host, FrameworkElement mark)
    {
        const double dpi = 4;
        System.IO.Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)(80 * dpi), (int)(80 * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        var back = new DrawingVisual();
        using (var drawing = back.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 80, 80));
        }
        bitmap.Render(back);
        bitmap.Render(host);
        var lines = new DrawingVisual();
        using (var drawing = lines.RenderOpen())
        {
            double x = 10 + mark.ActualWidth / 2, y = 10 + mark.ActualHeight / 2;
            var pen = new Pen(Brushes.Magenta, .25);
            drawing.DrawLine(pen, new Point(x, 0), new Point(x, 80));
            drawing.DrawLine(pen, new Point(0, y), new Point(80, y));
        }
        bitmap.Render(lines);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(System.IO.Path.Combine(folder, "ring-" + name.Replace(' ', '-') + ".png"));
        encoder.Save(file);
    }

    // The circles and faces of a mark, each with the middle it must share: the mark's, or the badge's for what stands in the badge
    // (the grid at the upper right). The badge's mark (a Path drawn on a scaled square) and the call's spreading wave are left out.
    private static IEnumerable<(FrameworkElement Element, Point Centre, string Of)> Centred(FrameworkElement mark)
    {
        var whole = new Point(mark.ActualWidth / 2, mark.ActualHeight / 2);
        var found = new List<(FrameworkElement, Point, string)>();
        void Walk(DependencyObject node, FrameworkElement? badge)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                if (VisualTreeHelper.GetChild(node, i) is not FrameworkElement child) continue;
                var inBadge = badge;
                if (badge is null && child is Grid { HorizontalAlignment: HorizontalAlignment.Right, VerticalAlignment: VerticalAlignment.Top }) inBadge = child;
                else if (child is not Path)
                {
                    if (inBadge is null) found.Add((child, whole, "mark"));
                    else
                    {
                        var box = inBadge.TransformToAncestor(mark).TransformBounds(new Rect(0, 0, inBadge.ActualWidth, inBadge.ActualHeight));
                        found.Add((child, new Point(box.X + box.Width / 2, box.Y + box.Height / 2), "badge"));
                    }
                }
                Walk(child, inBadge);
            }
        }
        Walk(mark, null);
        return found;
    }
}
