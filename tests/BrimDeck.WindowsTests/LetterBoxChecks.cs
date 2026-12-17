using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck;

// The planner's one-line text fields, rendered offscreen at 100 to 200 %: where the ink lands against the field's middle, in device
// pixels, measured as LetterBox measures (InkCentredText.Ink). The fields are built as the pages build them: the to-do bar's (12, a
// line of 18 in a field 25 high) and the event form's title (14 semibold, a line of 20, padded 4.5 in a ring of 1.5). LetterBox
// moves the line by whole pixels to centre its sample "中", so "中" itself is within half a pixel; other words differ from it in
// their ink and are held to a pixel. Before the sample was measured in the field's own line height, the to-do bar's typed words
// were 2 to 3 pixels low at 125 % and more. The hint's offset is shown: it sits where the typed words go, not centred on its own.
internal static class LetterBoxChecks
{
    private const string Words = "阿萨德你好啊";

    public static void Run(Action<string, bool> check)
    {
        foreach (double ppd in new[] { 1, 1.25, 1.5, 1.75, 2 })
            foreach (var (name, make) in new (string, Func<(TextBox, TextBox)>)[] { ("the to-do bar", TodoBar), ("the event title", Title) })
            {
                double sample = Offset(make, "中", ppd, hint: false), typed = Offset(make, Words, ppd, hint: false), hint = Offset(make, "", ppd, hint: true);
                Console.WriteLine($"  {name} at {ppd * 100:0} %: 中 {sample:+0.00;-0.00}, {Words} {typed:+0.00;-0.00}, hint {hint:+0.00;-0.00} device pixels from the middle");
                check($"{name}'s 中 sits in its middle at {ppd * 100:0} %", Math.Abs(sample) <= .501);
                check($"{name}'s typed words sit within a pixel of its middle at {ppd * 100:0} %", Math.Abs(typed) <= 1);
            }
        // The selection's band, offscreen at 100 % and in a window at this screen's scale (offscreen, other scales lay the band
        // out on whole DIP, the process's own scale).
        foreach (bool shown in new[] { false, true })
            foreach (var (name, make, line) in new (string, Func<(TextBox, TextBox)>, double)[] { ("the to-do bar", TodoBar, 18), ("the event title", Title, 20) })
            {
                var (middle, high, ppd) = Band(make, shown);
                Console.WriteLine($"  {name} at {ppd * 100:0} %: the selection's band {high:0.##} pixels high, {middle + 0.0:+0.00;-0.00;0.00} from the middle");
                check($"{name}'s selection band is one band as high as its line at {ppd * 100:0} %", Math.Abs(high - Math.Round(line * ppd)) <= .01);
                check($"{name}'s selection band sits in its middle at {ppd * 100:0} %", Math.Abs(middle) <= .501);
            }
        foreach (double scale in new[] { 1, .9, 1.1, 1.25 })
        {
            Steady(check, "the to-do bar", TodoBar, scale);
            Steady(check, "the event title", Title, scale);
        }
        foreach (double ppd in new[] { 1, 1.25, 1.5, 1.75, 2 })
            check($"a title of two lines keeps them from its top at {ppd * 100:0} %", TwoLinesUnshifted(ppd));
    }

    // As PlannerPage.TodoBar builds it, one line.
    private static (TextBox Box, TextBox Hint) TodoBar()
    {
        var input = Box(12, ring: false);
        ((LetterBox)input).Sample = "中";
        input.Height = 25;
        input.TextWrapping = TextWrapping.Wrap;
        TextBlock.SetLineHeight(input, 18); TextBlock.SetLineStackingStrategy(input, LineStackingStrategy.BlockLineHeight);
        var hint = Hint(input, "添加待办", "#808080");
        hint.Height = 25; hint.TextWrapping = TextWrapping.NoWrap;
        return (input, hint);
    }

    // As AgendaEditor.Field builds the title.
    private static (TextBox Box, TextBox Hint) Title()
    {
        var box = Box(14, ring: true);
        ((LetterBox)box).Sample = "中";
        box.FontWeight = FontWeights.SemiBold;
        box.TextWrapping = TextWrapping.Wrap;
        box.VerticalContentAlignment = VerticalAlignment.Top;
        box.Padding = new Thickness(7.5, 4.5, 7.5, 4.5);
        TextBlock.SetLineHeight(box, 20); TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
        var shown = Hint(box, "标题", "#808080");
        shown.TextWrapping = TextWrapping.NoWrap;
        box.MaxLines = 2;
        return (box, shown);
    }

    // As AgendaFields.Box makes it (its corners aside, which do not move the line).
    private static TextBox Box(double size, bool ring)
    {
        var frame = new FrameworkElementFactory(typeof(Border), "Frame");
        frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        frame.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        frame.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        host.SetValue(ScrollViewer.FocusableProperty, false);
        var bands = new FrameworkElementFactory(typeof(Canvas), "Bands");
        bands.SetValue(UIElement.IsHitTestVisibleProperty, false);
        bands.SetValue(UIElement.ClipToBoundsProperty, true);
        var layers = new FrameworkElementFactory(typeof(Grid));
        layers.AppendChild(bands);
        layers.AppendChild(host);
        frame.AppendChild(layers);
        return new LetterBox
        {
            Template = new ControlTemplate(typeof(TextBox)) { VisualTree = frame }, FontFamily = UI.PanelFont, FontSize = size, Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(ring ? 1.5 : 0), Padding = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center
        };
    }

    // As AgendaFields.Hint makes it.
    private static TextBox Hint(TextBox box, string text, string color)
    {
        var hint = new LetterBox
        {
        Silent = true, Template = box.Template, Text = text, FontFamily = box.FontFamily, FontSize = box.FontSize, FontWeight = box.FontWeight,
        Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, BorderThickness = box.BorderThickness, Padding = box.Padding, Margin = box.Margin,
        VerticalContentAlignment = box.VerticalContentAlignment, TextAlignment = box.TextAlignment, IsReadOnly = true, Focusable = false, IsTabStop = false,
        IsHitTestVisible = false, IsUndoEnabled = false, Sample = (box as LetterBox)?.Sample
        };
        TextBlock.SetLineHeight(hint, TextBlock.GetLineHeight(box)); TextBlock.SetLineStackingStrategy(hint, TextBlock.GetLineStackingStrategy(box));
        return hint;
    }

    // The selection's band with all the words selected, drawn alone (the words clear): its middle against the field's and its
    // height, device pixels, and the scale. A selection is shown without the keyboard where IsInactiveSelectionHighlightEnabled.
    private static (double Middle, double High, double Ppd) Band(Func<(TextBox Box, TextBox Hint)> make, bool shown)
    {
        var (box, hint) = make();
        box.Text = Words;
        box.IsInactiveSelectionHighlightEnabled = true;
        box.SelectAll();
        box.Background = Brushes.Transparent; box.BorderBrush = Brushes.Transparent; box.Foreground = Brushes.Transparent; box.SelectionTextBrush = Brushes.Transparent;
        hint.Visibility = Visibility.Collapsed;
        var field = new Grid { Width = 300, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 7, 0, 0), Children = { box, hint } };
        var panel = new Border { UseLayoutRounding = true, Background = Brushes.Transparent, Child = field };
        Window? window = null;
        double ppd = 1;
        if (shown)
        {
            window = new Window { Width = 400, Height = 160, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                Background = Brushes.Transparent, AllowsTransparency = true, Content = panel };
            window.Show();
            Pump(TimeSpan.FromMilliseconds(300), null);
            ppd = VisualTreeHelper.GetDpi(panel).PixelsPerDip;
        }
        else
        {
            VisualTreeHelper.SetRootDpi(panel, new DpiScale(1, 1));
            panel.Measure(new Size(400, 160)); panel.Arrange(new Rect(0, 0, 400, 160)); panel.UpdateLayout();
            ((LetterBox)box).Sample = ((LetterBox)box).Sample;
            panel.UpdateLayout();
        }
        try
        {
            var (top, bottom) = InkCentredText.Ink(panel, ppd);
            double boxTop = box.TranslatePoint(new Point(), panel).Y;
            return (((top + bottom) / 2 - (boxTop + box.ActualHeight / 2)) * ppd, (bottom - top) * ppd, ppd);
        }
        finally { window?.Close(); }
    }

    // The fields in a shown window, laid out again and again as the panel is under a moving pointer: once settled, the line stays
    // where it was moved to, empty (the hint) and with words typed.
    private static void Steady(Action<string, bool> check, string name, Func<(TextBox Box, TextBox Hint)> make, double scale)
    {
        var (box, hint) = make();
        var field = new Grid { Width = 300, VerticalAlignment = VerticalAlignment.Top, Children = { box, hint } };
        var panel = new Border { UseLayoutRounding = true, Child = field };
        UI.Scale(panel, scale);
        name = $"{name} at panel scale {scale}";
        var window = new Window { Width = 400, Height = 160, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Content = panel };
        window.Show();
        try
        {
            foreach (var (what, text) in new[] { ("empty", ""), ("typed", Words) })
            {
                box.Text = text;
                hint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Pump(TimeSpan.FromMilliseconds(400), null);
                var shifts = new List<(double Box, double Hint)>();
                int layouts = 0;
                void Count(object? sender, EventArgs e) => layouts++;
                field.LayoutUpdated += Count;
                Pump(TimeSpan.FromMilliseconds(1500), () => { field.InvalidateMeasure(); shifts.Add((Shift(box), Shift(hint))); });
                field.LayoutUpdated -= Count;
                int boxChanges = shifts.Zip(shifts.Skip(1)).Count(pair => pair.First.Box != pair.Second.Box);
                int hintChanges = shifts.Zip(shifts.Skip(1)).Count(pair => pair.First.Hint != pair.Second.Hint);
                Console.WriteLine($"  {name} shown, {what}: {layouts} layouts in 1.5 s for {shifts.Count} nudges; the box's line moved {boxChanges} times, the hint's {hintChanges} ({string.Join(", ", shifts.Select(s => s.Box).Distinct().Select(v => v.ToString("0.###")))} / {string.Join(", ", shifts.Select(s => s.Hint).Distinct().Select(v => v.ToString("0.###")))})");
                check($"{name}'s line stays still when {what}", boxChanges == 0 && hintChanges == 0);
                check($"{name} lays out only when asked when {what}", layouts <= shifts.Count * 2 + 4);
            }
        }
        finally { window.Close(); }
    }

    private static double Shift(TextBox box) => box.Template.FindName("PART_ContentHost", box) is UIElement { RenderTransform: TranslateTransform shift } ? shift.Y : double.NaN;

    // Runs the dispatcher for a while, calling tick every 30 ms.
    private static void Pump(TimeSpan time, Action? tick)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Normal, (_, _) => tick?.Invoke(), Dispatcher.CurrentDispatcher);
        var end = new DispatcherTimer(time, DispatcherPriority.Normal, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop(); end.Stop();
    }

    // A title long enough for two lines: its lines are not moved (LetterBox leaves more than one line where it is laid out).
    private static bool TwoLinesUnshifted(double ppd)
    {
        var (box, hint) = Title();
        box.Text = string.Concat(Enumerable.Repeat(Words, 6));
        Offset(box, hint, box, ppd);
        return box.LineCount == 2 && box.Template.FindName("PART_ContentHost", box) is UIElement { RenderTransform: TranslateTransform { Y: 0 } };
    }

    // The ink's middle against the field's, device pixels (down is positive): of text typed in a new field, or of its hint.
    private static double Offset(Func<(TextBox Box, TextBox Hint)> make, string text, double ppd, bool hint)
    {
        var (box, shown) = make();
        box.Text = text;
        return Offset(box, shown, hint ? shown : box, ppd);
    }

    private static double Offset(TextBox box, TextBox hint, TextBox measured, double ppd)
    {
        box.Background = Brushes.Transparent; box.BorderBrush = Brushes.Transparent; box.Foreground = Brushes.White; hint.Foreground = Brushes.White;
        var host = new Grid { Width = 300, UseLayoutRounding = true, VerticalAlignment = VerticalAlignment.Top, Children = { box, hint } };
        VisualTreeHelper.SetRootDpi(host, new DpiScale(ppd, ppd));
        if (measured == box) hint.Visibility = Visibility.Collapsed; else box.Visibility = Visibility.Hidden;
        host.Measure(new Size(300, double.PositiveInfinity)); host.Arrange(new Rect(host.DesiredSize)); host.UpdateLayout();
        // Again, as the shown field does after each layout.
        ((LetterBox)box).Sample = ((LetterBox)box).Sample; ((LetterBox)hint).Sample = ((LetterBox)hint).Sample;
        host.UpdateLayout();
        // Measured as LetterBox measures its sample: each row of ink weighed by how full it is (InkCentredText.Ink).
        var (top, bottom) = InkCentredText.Ink(host, ppd);
        return ((top + bottom) / 2 - measured.ActualHeight / 2) * ppd;
    }
}
