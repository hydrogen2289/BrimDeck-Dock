using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;

namespace BrimDeck;

// An adorner on the scroll content stays inside the input's viewport, below the native
// caret. Only the glyph ink is replaced. WPF still edits, scrolls, selects and handles IME.
internal sealed class InputInk : Adorner
{
    private static readonly ConditionalWeakTable<Control, InputInk> Active = new();
    private readonly Control _box;
    private readonly AdornerLayer _layer;
    private Brush _foreground;
    private bool _pending, _retried, _hasSelection;
    private bool _wrapsDirty = true;
    private bool Wraps => _box is TextBox { AcceptsReturn: true } or TextBox { TextWrapping: not TextWrapping.NoWrap };
    private (double X, double Y)? _fromCorner;
    private (Typeface Face, double Size, double Dpi, double Baseline)? _metrics;
    private (DirectTextRenderer.RasterKey Key, ImageSource Image)? _singleLine;
    private DrawingGroup? _shown;
    private readonly DrawingGroup _multiline = new();

    static InputInk()
    {
        foreach (var type in new[] { typeof(TextBox), typeof(PasswordBox) })
        {
            Control.ForegroundProperty.OverrideMetadata(type, new FrameworkPropertyMetadata(Control.ForegroundProperty.GetMetadata(type).DefaultValue, null, CoerceInk));
        }
    }

    private static readonly System.ComponentModel.DependencyPropertyDescriptor[] Appearance =
        new[] { Control.FontFamilyProperty, Control.FontSizeProperty, Control.FontWeightProperty, Control.FontStyleProperty,
            Control.FontStretchProperty, Control.BackgroundProperty, FrameworkElement.FlowDirectionProperty }
        .Select(property => System.ComponentModel.DependencyPropertyDescriptor.FromProperty(property, typeof(Control))).ToArray();

    private void AppearanceChanged(object? sender, EventArgs args) => ChangeInk();

    private static bool _registered;
    internal static void Register()
    {
        if (_registered) return;
        _registered = true;
        foreach (var type in new[] { typeof(TextBox), typeof(PasswordBox) })
            EventManager.RegisterClassHandler(type, FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Attach((Control)s)));
    }

    // The offscreen comparison subscribes only while measuring. The running app retains no timing samples.
    internal Action<int, int, double, DirectLayout>? MeasuredLine { get; set; }
    internal Action<double, Color?>? MeasuredFrame { get; set; }
    internal int RetriedFrames { get; private set; }

    private static object CoerceInk(DependencyObject d, object value)
    {
        if (d is Control box && Active.TryGetValue(box, out var ink) && value is Brush brush)
        {
            ink._foreground = brush;
            ink.ChangeInk();
            return Brushes.Transparent;
        }
        return value;
    }

    internal static InputInk? Attach(Control box)
    {
        if (Active.TryGetValue(box, out var existing)) return existing;
        if (box.Foreground == null) return null;
        if (box.Template?.FindName("PART_ContentHost", box) is not ScrollViewer { Content: UIElement view }) return null;
        if (AdornerLayer.GetAdornerLayer(view) is not { } layer) return null;
        // The ink keeps DirectWrite's unrounded advances; WPF places the caret and the selection by its own layout. In a window
        // laid out for Display, each advance is rounded to a whole pixel, so the caret drifted right of the text, by about two
        // spaces at the end of a long path. Ideal layout keeps them in step.
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        var ink = new InputInk(box, view, layer);
        Active.Add(box, ink);
        layer.Add(ink);
        box.CoerceValue(Control.ForegroundProperty);
        return ink;
    }

    private InputInk(Control box, UIElement view, AdornerLayer layer) : base(view)
    {
        _box = box; _layer = layer; _foreground = box.Foreground;
        IsHitTestVisible = false; Focusable = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        if (box is TextBox text)
        {
            _hasSelection = text.SelectionLength > 0;
            text.TextChanged += Edited;
            text.SelectionChanged += Selection;
        }
        if (box is PasswordBox password) password.PasswordChanged += Changed;
        box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Scrolled));
        box.Unloaded += Detached;
        box.SizeChanged += Resized;
        box.IsVisibleChanged += VisibilityChanged;
        foreach (var property in Appearance) property.AddValueChanged(box, AppearanceChanged);
    }

    private void Detached(object sender, RoutedEventArgs e)
    {
        if (_box is TextBox text) { text.TextChanged -= Edited; text.SelectionChanged -= Selection; }
        if (_box is PasswordBox password) password.PasswordChanged -= Changed;
        _box.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Scrolled));
        _box.Unloaded -= Detached;
        _box.SizeChanged -= Resized;
        _box.IsVisibleChanged -= VisibilityChanged;
        foreach (var property in Appearance) property.RemoveValueChanged(_box, AppearanceChanged);
        CompositionTarget.Rendering -= BeforeFrame;
        LayoutUpdated -= PaintAfterLayout;
        _layer.Remove(this);
        Active.Remove(_box);
        _box.CoerceValue(Control.ForegroundProperty);
        ClearDrawing();
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_box.IsVisible)
        {
            if (Wraps)
            {
                _wrapsDirty = true;
                if (AdornedElement.IsArrangeValid) PaintWrapped();
                else Schedule();
            }
            else InvalidateVisual();
        }
        else ClearDrawing();
    }

    private void ClearDrawing()
    {
        _singleLine = null;
        _shown?.Children.Clear();
        _shown = null;
        _multiline.Children.Clear();
        _wrapsDirty = true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ChangeInk();
    }

    private void Resized(object sender, SizeChangedEventArgs e) => ChangeInk();
    private void Scrolled(object sender, ScrollChangedEventArgs e) => ChangeInk();
    private void Selection(object sender, RoutedEventArgs e)
    {
        bool selected = _box is TextBox { SelectionLength: > 0 };
        if (selected == _hasSelection) return;
        _hasSelection = selected;
        ChangeInk();
    }
    private void Changed(object sender, RoutedEventArgs e) => Schedule();
    private void Edited(object sender, TextChangedEventArgs e)
    {
        _retried = false;
        ChangeInk();
    }

    private void ChangeInk()
    {
        if (Wraps) { _wrapsDirty = true; Schedule(); }
        else InvalidateVisual();
    }

    private void Schedule()
    {
        if (_pending) return;
        _pending = true;
        if (Wraps) LayoutUpdated += PaintAfterLayout;
        CompositionTarget.Rendering += BeforeFrame;
    }

    private void BeforeFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= BeforeFrame;
        _pending = false;
        // Rendering runs after WPF has arranged the text view and its visible line visuals.
        if (Wraps) PaintAfterLayout(sender, e);
        else InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Wraps)
        {
            // Populate the retained drawing immediately when arrange has already settled
            // so visibility toggles and first frames never show a blank frame.
            if (_wrapsDirty)
            {
                if (AdornedElement.IsArrangeValid) PaintWrapped();
                else Schedule();
            }
            dc.DrawDrawing(_multiline);
            return;
        }
        Paint(dc);
    }

    private void PaintAfterLayout(object? sender, EventArgs e)
    {
        LayoutUpdated -= PaintAfterLayout;
        if (!AdornedElement.IsArrangeValid) { if (_box.IsVisible) Schedule(); return; }
        CompositionTarget.Rendering -= BeforeFrame;
        _pending = false;
        if (_wrapsDirty) PaintWrapped();
    }

    private void PaintWrapped()
    {
        if (_box is not TextBox box || !ReferenceEquals(box.Foreground, Brushes.Transparent)) return;
        if (box.Text.Length == 0)
        {
            _wrapsDirty = false;
            if (_multiline.Children.Count > 0) _multiline.Children.Clear();
            return;
        }
        if (!HasAnyGlyphs(AdornedElement))
        {
            // Do not replace retained glyphs with a blank frame while WPF has not yet
            // built its line visuals; retry once the frame settles.
            if (!string.IsNullOrWhiteSpace(box.Text) && !_retried && _box.IsVisible)
            {
                _retried = true;
                Schedule();
                return;
            }
            _wrapsDirty = false;
            if (_multiline.Children.Count > 0) _multiline.Children.Clear();
            return;
        }
        _wrapsDirty = false;
        long started = MeasuredFrame == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        var grid = PixelGrid.Of(this, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var ground = box.SelectionLength == 0 ? TextSurface.Behind(AdornedElement) : null;
        // TextBox's line-index helpers estimate positions with the font's default line
        // height. The planner sets an explicit line height. WPF's retained line visuals
        // already contain the actual wrap boundaries, scroll offsets and shaped glyphs.
        using (var dc = _multiline.Open())
            PaintNativeRuns(dc, AdornedElement, grid, _foreground, ground);
        MeasuredFrame?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, ground);
    }

    private static bool HasAnyGlyphs(Visual visual)
    {
        if (VisualTreeHelper.GetDrawing(visual) is { } drawing && HasGlyphRun(drawing)) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (HasAnyGlyphs((Visual)VisualTreeHelper.GetChild(visual, i))) return true;
        return false;
    }

    private static bool HasGlyphRun(Drawing drawing) => drawing is GlyphRunDrawing ||
        drawing is DrawingGroup group && group.Children.Any(HasGlyphRun);

    private void Paint(DrawingContext dc)
    {
        if (!ReferenceEquals(_box.Foreground, Brushes.Transparent)) return;
        var grid = PixelGrid.Of(this, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (_foreground is not SolidColorBrush brush || _box.FontStretch != FontStretches.Normal || _box is PasswordBox || _box is TextBox field && (field.FlowDirection == FlowDirection.RightToLeft ||
            field.Text.Length > 2048 || field.Text.Contains('\t') || field.Text.Any(c => c is >= '\u0590' and <= '\u08ff')))
        {
            // WPF already shapes password masks, tab stops, bidirectional runs and long scrolled lines.
            // Reuse the visible glyphs and their native positions. Never read the password.
            var background = _box is TextBox { SelectionLength: 0 } || _box is PasswordBox { IsKeyboardFocusWithin: false }
                ? TextSurface.Behind(AdornedElement) : null;
            PaintNativeRuns(dc, AdornedElement, grid, _foreground, background);
            return;
        }
        long started = MeasuredFrame == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        var box = (TextBox)_box;
        if (box.Template.FindName("PART_ContentHost", box) is not FrameworkElement host || box.Text.Length == 0)
        { _shown = null; _singleLine = null; return; }
        double dpi = VisualTreeHelper.GetDpi(box).PixelsPerDip;
        var face = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight, box.FontStretch);
        if (_metrics is not { } m || m.Face != face || m.Size != box.FontSize || m.Dpi != dpi)
            _metrics = (face, box.FontSize, dpi, new FormattedText("国A", System.Globalization.CultureInfo.CurrentUICulture,
                box.FlowDirection, face, box.FontSize, brush, dpi).Baseline);
        var drawing = new DrawingGroup();
        var ground = box.SelectionLength == 0 ? TextSurface.Behind(AdornedElement) : null;
        using (var lines = drawing.Open())
        {
            lines.PushClip(new RectangleGeometry(new Rect(host.TranslatePoint(new Point(), this), host.RenderSize)));
            var rect = box.GetRectFromCharacterIndex(0);
            var corner = host.TranslatePoint(new Point(-box.HorizontalOffset, -box.VerticalOffset), this);
            Point at;
            if (!rect.IsEmpty && double.IsFinite(rect.X))
            {
                at = box.TranslatePoint(rect.TopLeft, this);
                _fromCorner = (at.X - corner.X, at.Y - corner.Y);
            }
            else if (_fromCorner is { } offset) at = new Point(corner.X + offset.X, corner.Y + offset.Y);
            else { Retry(dc); return; }
            string value = box.Text;
            var request = new LayoutRequest(value, new TextStyle(box.FontFamily.Source, (float)box.FontSize, box.FontWeight.ToOpenTypeWeight(), box.FontStyle != FontStyles.Normal));
            var renderer = DirectTextRenderer.Current;
            var layout = renderer.Layout(request);
            var image = TextImage.At(layout, request, grid, at.X, at.Y + _metrics.Value.Baseline - layout.Baseline, brush.Color, false);
            var key = image.Key with { Background = ground };
            var bitmap = _singleLine is { } previous && previous.Key == key ? previous.Image :
                BrowserRaster.Render(key, layout, brush.Color, ground, preserveAdvances: true);
            MeasuredLine?.Invoke(0, value.Length, at.X, layout);
            _singleLine = (key, bitmap);
            lines.DrawImage(bitmap, image.Destination);
            lines.Pop();
        }
        _shown = drawing;
        dc.PushOpacity(brush.Opacity);
        dc.DrawDrawing(drawing);
        dc.Pop();
        MeasuredFrame?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, ground);
    }

    private void Retry(DrawingContext dc)
    {
        if (_shown != null)
        {
            RetriedFrames++;
            dc.DrawDrawing(_shown);
        }
        if (!_retried && _box.IsVisible) { _retried = true; Schedule(); }
    }

    private void PaintNativeRuns(DrawingContext dc, Visual visual, PixelGrid grid, Brush brush, Color? ground)
    {
        if (VisualTreeHelper.GetDrawing(visual) is { } drawing)
            GlyphPaint.Copy(dc, drawing, grid, visual.TransformToAncestor(AdornedElement).Transform(new Point()), ground, true, brush);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            PaintNativeRuns(dc, (Visual)VisualTreeHelper.GetChild(visual, i), grid, brush, ground);
    }
}
