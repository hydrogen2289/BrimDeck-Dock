using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BrimDeck.Core;

namespace BrimDeck;

// A picture of the note shown over the note (NoteEditor.Opened): whole, as large as the note's area allows; one so tall that it would
// be less than half as wide as the area is shown as wide as the area, and scrolled. It grows from the middle as it opens. A click
// on it, Esc or the button in its corner puts it away; the words cannot be typed in meanwhile.
internal sealed partial class PlannerPage
{
    private const double FullInset = 8;
    private Grid? _noteFull;

    private void OpenPicture(NotePictureView view)
    {
        if (_noteHost is null || view.Bytes is not { } bytes) return;
        ClosePicture();
        double areaWidth = _noteHost.ActualWidth - 2 * FullInset, areaHeight = _noteHost.ActualHeight - 2 * FullInset;
        if (areaWidth <= 0 || areaHeight <= 0) return;
        double height = areaHeight, width = height * view.Aspect;
        if (width > areaWidth) { width = areaWidth; height = width / view.Aspect; }
        // Too narrow to see at the area's height: as wide as the area, scrolled.
        if (width < areaWidth / 2) { width = areaWidth; height = width / view.Aspect; }
        // The device pixels per DIP, the panel's scale included: by the display's alone the picture was stretched at 150 %.
        double scale = Math.Max(UI.PixelsPerDip(_noteHost), 0.5);
        var shown = AgendaPictures.Show(bytes, (int)Math.Ceiling(Math.Max(width, height) * scale));
        var face = new Border
        {
            Width = Math.Round(width), Height = Math.Round(height), CornerRadius = new CornerRadius(Look.Corner(8)), BorderBrush = UI.Brush(Look.Hex("hover")),
            BorderThickness = new Thickness(1), Background = shown is null ? UI.Brush(Look.Fill) : new ImageBrush(shown) { Stretch = Stretch.Fill },
            Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(FullInset)
        };
        face.MouseLeftButtonUp += (_, e) => { e.Handled = true; ClosePicture(); };
        var scroll = new ScrollViewer
        {
            Content = face, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        // On the panel's own fill, seen over the panel and over a picture alike.
        var glyph = AgendaDraw.CentredIcon("M4 14h6v6M20 10h-6V4M10 14l-7 7M14 10l7-7", 12, Look.Primary);
        var round = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = UI.Brush(Look.Hex("hover")), Child = glyph };
        var close = AgendaDraw.Bare(round, Loc.T("收起图片", "Close picture"), ClosePicture, (over, down) => round.Background = UI.Brush(down ? Look.Hex("pressed") : over ? Look.FillSelected : Look.Hex("hover")));
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(0, 6, height > areaHeight ? 14 : 6, 0);
        var full = new Grid { Background = UI.Brush(Look.Hex("surface")), Children = { scroll, close }, Focusable = true, FocusVisualStyle = null };
        full.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; ClosePicture(); } };
        _noteHost.Children.Add(full);
        _noteFull = full;
        full.Focus();
        if (!Motion.Enabled) return;
        var grow = new ScaleTransform(0.55, 0.55);
        face.RenderTransformOrigin = new Point(0.5, 0.5);
        face.RenderTransform = grow;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromSeconds(0.18);
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.55, 1, time) { EasingFunction = ease });
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1, time) { EasingFunction = ease });
        full.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
    }

    private void ClosePicture()
    {
        if (_noteFull is null) return;
        bool focused = _noteFull.IsKeyboardFocusWithin;
        _noteHost?.Children.Remove(_noteFull);
        _noteFull = null;
        if (focused) _noteEditor?.Box.Focus();
    }
}
