using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace BrimDeck;

// A text box whose one line of letters sits in the middle of its height as drawn, the way the panel's button labels do
// (InkCentredText): a TextBox centres its line box, in which the panel font's Chinese sits about 1 DIP low (2 to 4 device pixels
// at 150% and more). Sample: the letters it centres ("中" for Chinese words, anything else for figures); null leaves the box as
// it is, and so does more than one line (a wrapping field grown to a second line lays its lines out from its top). Its hint takes
// the same Sample (InkCentredText.Sample), so the hint is where the typed words go.
//
// A text box lays its line out unlike a TextBlock (at 100% its letters came 0.7 pixel lower than a TextBlock's in the same font),
// so the letters are measured in a box like this one: Sample drawn once in it for each font, size, line height and display scale,
// against the top of its line (WPF's TextBoxView). The line height counts: in a line of 18 the to-do bar's 12 sits lower than in
// its font's own line, and measured without it the typed words stayed 2 to 3 pixels low at 125 % and more. After each layout, as
// InkCentredLabel does for the settings buttons, this box's line is found where it was laid out and moved by whole device pixels
// to put the letters' middle at the box's.
//
// The selection's band is as high as the line, and the letters sit low in it: moved with the line, the band sat 2.5 pixels high
// in the to-do bar at 150 %. While the line is moved, the box's own band is hidden and one as high is drawn in the middle of the
// box instead, in the template's "Bands" layer under the words (AgendaFields.Box).
internal sealed class LetterBox : TextBox
{
    private static readonly Dictionary<(string, string, double, int, TextFormattingMode, double, double, double, LineStackingStrategy, VerticalAlignment, Thickness, Thickness), (double Top, double Bottom)> Spans = [];
    private string? _sample;
    private FrameworkElement? _host, _line;
    private readonly TranslateTransform _shift = new();
    private Canvas? _bands;
    private readonly Rectangle _band = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private bool _ownBand;
    private double _opacity;

    public LetterBox()
    {
        Loaded += (_, _) => { LayoutUpdated -= Recentre; LayoutUpdated += Recentre; };
        Unloaded += (_, _) => LayoutUpdated -= Recentre;
        SizeChanged += Recentre;
        SelectionChanged += (_, _) => Band();
        IsKeyboardFocusWithinChanged += (_, _) => Band();
    }

    public string? Sample { get => _sample; set { _sample = value; Recentre(null, EventArgs.Empty); } }

    // A box that only shows words (a hint, AgendaFields.Hint): not offered to screen readers, which read the hint as the real box's name.
    public bool Silent { get; init; }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => Silent ? null! : base.OnCreateAutomationPeer();

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _host = GetTemplateChild("PART_ContentHost") as FrameworkElement;
        _line = null;
        if (_host is not null) _host.RenderTransform = _shift;
        (_band.Parent as Panel)?.Children.Remove(_band);
        _bands = GetTemplateChild("Bands") as Canvas;
        if (_bands is not null)
        {
            _bands.Visibility = Visibility.Hidden;
            _bands.Children.Add(_band);
        }
    }

    private void Recentre(object? sender, EventArgs e)
    {
        if (_host is null || ActualHeight <= 0) return;
        if (_sample is null || LineCount > 1) { _shift.Y = 0; OwnBand(false); return; }
        double pixels = UI.PixelsPerDip(this);
        if (pixels <= 0 || (_line ??= Line(_host)) is not { } line || Template is null) return;
        OwnBand(true);
        var (top, bottom) = Span(pixels);
        // Where the line's top is in the box without the shift, and the whole pixels that bring the letters' middle to the box's.
        // Where none does (an odd number of pixels left above and below them), they go half a pixel up rather than down: rounded to
        // even, the time fields' figures sat half a pixel low at some scales and high at others.
        double at = line.TransformToAncestor(this).Transform(new Point()).Y - _shift.Y;
        // Rounded first: on a tie the shift taken back out of at leaves a different last bit each time, and unrounded the line went
        // a pixel up and down again after every layout (a moving pointer, the caret's blink).
        double shift = Math.Ceiling(Math.Round((ActualHeight / 2 - (at + (top + bottom) / 2)) * pixels, 3) - .5) / pixels;
        if (Math.Abs(shift - _shift.Y) > 1e-6) _shift.Y = shift;
        Band();
    }

    // Whether the band is drawn here (own) or by the box: the box's is hidden by its opacity, given back when the line is not moved.
    private void OwnBand(bool own)
    {
        if (_bands is null) own = false;
        if (own == _ownBand) return;
        _ownBand = own;
        if (own) { _opacity = SelectionOpacity; SetCurrentValue(SelectionOpacityProperty, 0d); }
        else SetCurrentValue(SelectionOpacityProperty, _opacity);
        Band();
    }

    // The drawn band: across the selected letters, as high as the line, its middle at the box's middle, on whole device pixels.
    // Shown as the box shows its own: while the box has the keyboard, or always where IsInactiveSelectionHighlightEnabled.
    private void Band()
    {
        if (_bands is null) return;
        bool shown = _ownBand && SelectionLength > 0 && (IsKeyboardFocusWithin || IsInactiveSelectionHighlightEnabled);
        Rect from = shown ? GetRectFromCharacterIndex(SelectionStart) : Rect.Empty, to = shown ? GetRectFromCharacterIndex(SelectionStart + SelectionLength) : Rect.Empty;
        double pixels = UI.PixelsPerDip(this);
        if (from.IsEmpty || to.IsEmpty || from.Height <= 0 || pixels <= 0)
        {
            _band.Visibility = Visibility.Collapsed;
            _bands.Visibility = Visibility.Hidden;
            return;
        }
        // As high as the box's own band: the line's height where it is set (a character's rect is only as high as the font's line).
        double line = TextBlock.GetLineHeight(this);
        double left = Math.Min(from.Left, to.Left), height = Math.Round((double.IsFinite(line) && line > 0 ? line : from.Height) * pixels) / pixels;
        double top = Math.Round((ActualHeight - height) / 2 * pixels) / pixels;
        var at = TranslatePoint(new Point(left, top), _bands);
        Canvas.SetLeft(_band, at.X); Canvas.SetTop(_band, at.Y);
        _band.Width = Math.Abs(to.Left - from.Left); _band.Height = height;
        _band.Fill = IsKeyboardFocusWithin ? SelectionBrush : SystemColors.InactiveSelectionHighlightBrush;
        _band.Opacity = _opacity;
        _band.Visibility = Visibility.Visible;
        _bands.Visibility = Visibility.Visible;
    }

    // Where Sample's letters start and end below the top of the line, in DIP, drawn in a box with this one's template and font, as
    // tall as this one and its line placed as this one's is (the same frame, padding and alignment). Where the line is centred on
    // half a pixel (a 17 high line in a 28 high field at 100%), layout rounding moves the line a whole pixel but its letters are
    // drawn from where it would have been, a pixel lower in it than in a box only as tall as its line: measured so, the time
    // fields' figures stayed 1.5 pixels low.
    private (double Top, double Bottom) Span(double pixels)
    {
        var mode = TextOptions.GetTextFormattingMode(this);
        // The boxes' templates differ only in their corners (AgendaFields.Box), which do not move the line.
        double lineHeight = TextBlock.GetLineHeight(this);
        var stacking = TextBlock.GetLineStackingStrategy(this);
        var key = (_sample!, FontFamily.Source, FontSize, FontWeight.ToOpenTypeWeight(), mode, pixels, ActualHeight, lineHeight, stacking, VerticalContentAlignment, BorderThickness, Padding);
        if (Spans.TryGetValue(key, out var span)) return span;
        var probe = new TextBox { Template = Template, Text = _sample, FontFamily = FontFamily, FontSize = FontSize, FontWeight = FontWeight, FontStyle = FontStyle,
            Foreground = Brushes.White, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, BorderThickness = BorderThickness, Padding = Padding,
            Height = ActualHeight, VerticalContentAlignment = VerticalContentAlignment, UseLayoutRounding = true };
        TextOptions.SetTextFormattingMode(probe, mode);
        TextBlock.SetLineHeight(probe, lineHeight); TextBlock.SetLineStackingStrategy(probe, stacking);
        VisualTreeHelper.SetRootDpi(probe, new DpiScale(pixels, pixels));
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        probe.Arrange(new Rect(probe.DesiredSize));
        var (top, bottom) = InkCentredText.Ink(probe, pixels);
        double lineTop = Line(probe) is { } line ? line.TransformToAncestor(probe).Transform(new Point()).Y : 0;
        span = (top - lineTop, bottom - lineTop);
        if (Spans.Count > 32) Spans.Clear();
        Spans[key] = span;
        return span;
    }

    // The element the box draws its lines in (WPF's TextBoxView), whose top is the first line's.
    private static FrameworkElement? Line(DependencyObject node)
    {
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(node); i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is FrameworkElement element && child.GetType().Name == "TextBoxView") return element;
            if (Line(child) is { } found) return found;
        }
        return null;
    }
}
