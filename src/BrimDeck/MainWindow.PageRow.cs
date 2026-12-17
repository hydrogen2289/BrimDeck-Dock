using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// The clock in the middle of the header, and the page switch fitted to the room left of it. While every page fits, they all show;
// otherwise the switch is a window of whole slots onto the row of pages: the chosen page stands in the middle slot, the row
// against an end when the middle would leave a slot empty there, and a side with pages beyond the window fades out. The capsule
// under the chosen button is placed in MainWindow.PageSwitch.cs.
public partial class MainWindow
{
    // The clock always stands in the middle of the panel. The page switch keeps to the room left of it (FitPageSwitch).
    private void PlaceClock()
    {
        ClockLabel.HorizontalAlignment = HorizontalAlignment.Center;
        ClockLabel.Margin = new Thickness(0);
        FitPageSwitch();
    }

    // Each page button is 28 DIP wide with 1 DIP between buttons (both in whole device pixels), inside the switch's 2 DIP padding.
    // Where all the pages would fit with buttons a little narrower, down to 24 DIP (as wide as they are high), the buttons narrow
    // and every page still shows.
    private const double SwitchButtonWidth = 28, SwitchNarrowWidth = 24, ClockGap = 8, PagerGap = 11;
    private (string Text, FontFamily Font, System.Globalization.CultureInfo Culture, double Dpi)? _measuredClock;
    private double _measuredClockWidth;

    private double ClockTextWidth()
    {
        var key = (ClockLabel.Text, UI.PanelFont, System.Globalization.CultureInfo.CurrentUICulture, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (_measuredClock != key)
        {
            _measuredClockWidth = ClockLabel.Text.Length > 0 ? TextWidth(ClockLabel.Text, 12, FontWeights.Normal) : 34;
            _measuredClock = key;
        }
        return _measuredClockWidth;
    }

    // Fits the switch between its left inset and the clock (less the usage page's application pager, which stands right after the
    // switch): the buttons' width, how many slots the window shows, and which pages stand in them.
    private void FitPageSwitch()
    {
        HookPageRow();
        var shown = DeckPages.Visible(Settings).ToList();
        int count = shown.Count, slots = count, start = 0;
        // The buttons and the gaps between them take whole device pixels, as layout rounding lays them out, so that the window's
        // width and the row's slide match the row as drawn.
        double pixel = VisualTreeHelper.GetDpi(this).DpiScaleX, gap = PageSwitchFit.Snap(1, pixel);
        double width = ContentCanvas.Width, each = PageSwitchFit.Snap(SwitchButtonWidth, pixel), padding = 2 * PanelHeader.SwitchPadding;
        int chosen = Math.Max(0, shown.IndexOf(CurrentPage));
        int focused = shown.FindIndex(page => PageButton(page).IsKeyboardFocused);
        // The row follows the chosen page again once another page is chosen or the panel closes; a scroll of the row stays put
        // while the panel lays it out again for anything else (the clock, the notices, a resize).
        bool led = (CurrentPage, focused) != _rowLed;
        if (CurrentPage != _rowLed.Page || !_expanded) _rowScroll = null;
        if (double.IsFinite(width) && count > 0)
        {
            double pager = PagerWidth();
            double room = (width - ClockTextWidth()) / 2 - ClockGap - _header.Side - (pager > 0 ? pager + PagerGap : 0);
            each = PageSwitchFit.Snap(PageSwitchFit.ButtonWidth(count, room, each, SwitchNarrowWidth, padding, gap), pixel, down: true);
            slots = PageSwitchFit.Slots(count, room, each, padding, gap);
            start = PageSwitchFit.Start(count, slots, chosen);
            if (focused >= 0 && led)
            {
                if (_rowScroll is { } scrolled) _rowScroll = PageSwitchFit.Reveal((int)Math.Round(scrolled), slots, focused);
                else start = PageSwitchFit.Reveal(start, slots, focused);
            }
        }
        if (_rowScroll is { } kept) _rowScroll = slots < count ? Math.Clamp(kept, 0, count - slots) : null;
        foreach (var page in DeckPages.Order)
        {
            var button = PageButton(page);
            bool visible = shown.Contains(page);
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            button.Width = each;
            // The first page in the row as the settings order it, which need not be the first in the default order.
            if (visible) button.Margin = new Thickness(page == shown[0] ? 0 : gap, 0, 0, 0);
        }
        MarkChosenButton();

        _rowLed = (CurrentPage, focused);
        _rowFit = (shown, slots, start, each, gap);
        PageWindow.Width = PageSwitchFit.Width(slots, each, 0, gap);
        PageWindow.Height = _header.ButtonHeight;
        // The row takes the width of all its buttons here, in the same step as the buttons. A Canvas arranges its child at the size
        // the child last measured, and a child WPF measures again only while its parent arranges it does not tell the parent its
        // new size: a row measured with narrower buttons (another page's width) could then keep that width and cut off its last
        // button while the window around it had room for it (#538). Set here, the row's size no longer depends on its buttons'.
        PageRow.Width = PageSwitchFit.Width(count, each, 0, gap);
        // The row moves with the chosen page (or the keyboard) as the capsule glides to it; a resize sets it in place.
        PlacePageRow(led && _expanded && !_preview && PageSwitch.IsVisible && Animates ? Soft.Choose : 0);

        ApplicationPages.Margin = new Thickness(_header.Side + PageSwitchFit.Width(slots, each, padding, gap) + (count <= 1 ? 4 : PagerGap), 0, 0, 0);
        // The capsule moves when the chosen page's button changes, and also when the same button moves within the row or changes
        // its width: a page shown or hidden in the settings, or the buttons narrowing and widening with the room.
        var fit = (count, each);
        bool moved = fit != _switchFit;
        _switchFit = fit;
        if (_capsuleOn is { } on && (moved || !ReferenceEquals(on, PageButton(CurrentPage)))) PlacePageCapsule();
    }
    // The number of page buttons and their width, as FitPageSwitch last set them.
    private (int Count, double Each) _switchFit;
    // The chosen page and the page button the keyboard was on (-1 for none) when FitPageSwitch last placed the row.
    private (DeckPage Page, int Focused) _rowLed = ((DeckPage)(-1), -1);
    // The shown pages, the slots, the first page in the window as the chosen page puts it, the buttons' width and the gap
    // between them, as FitPageSwitch last set them.
    private (List<DeckPage> Shown, int Slots, int Start, double Each, double Gap) _rowFit = ([], 0, 0, SwitchButtonWidth, 1);
    // Where the wheel or a touchpad over the switch has scrolled the row, in slots from its first page (fractions while a touchpad
    // drags it); null while the row follows the chosen page.
    private double? _rowScroll;

    // Puts the row at its place (the scrolled one, else the chosen page's), with the fades and the dots that place calls for, over
    // milliseconds, or at once for 0. A glide under way is left to finish when the place is the same: FitPageSwitch runs more
    // than once for one switch.
    private void PlacePageRow(int milliseconds)
    {
        var (shown, slots, start, each, gap) = _rowFit;
        int count = shown.Count;
        double at = _rowScroll ?? start;
        double shift = -at * (each + gap);
        if ((double)PageRowShift.GetAnimationBaseValue(TranslateTransform.XProperty) != shift)
            Soft.Glide(PageRowShift, TranslateTransform.XProperty, shift, milliseconds > 0, Math.Max(1, milliseconds));
        bool fadeLeft = at > .01, fadeRight = at < count - slots - .01;
        FadePageEdges(fadeLeft, fadeRight, PageSwitchFit.Width(slots, each, 0, gap), each, milliseconds > 0);

        // Unseen notices on a page beyond the window, or in the faded slot at its edge.
        int firstShown = (int)Math.Round(at), notices = shown.IndexOf(DeckPage.Notices);
        bool unseen = notices >= 0 && CurrentPage != DeckPage.Notices && NoticesBadge.Visibility == Visibility.Visible;
        PageEdgeDotLeft.Visibility = unseen && fadeLeft && notices <= firstShown ? Visibility.Visible : Visibility.Collapsed;
        PageEdgeDotRight.Visibility = unseen && fadeRight && notices >= firstShown + slots - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The wheel or a touchpad over the switch scrolls the row while some pages are beyond the window, without choosing a page:
    // a notch (120) moves it one slot, and a touchpad's parts of a notch drag it along. Toward later pages is positive (the wheel
    // turned down, or the horizontal wheel to the right, as Windows reports a touchpad's sideways swipe under its scrolling
    // direction). A pause settles the row on whole slots. True when the switch took it.
    private bool ScrollPageRow(int delta)
    {
        var (shown, slots, start, _, _) = _rowFit;
        if (!_expanded || _preview || !PageSwitch.IsVisible || slots <= 0 || slots >= shown.Count || delta == 0) return false;
        _rowScroll = Math.Clamp((_rowScroll ?? start) + delta / 120.0, 0, shown.Count - slots);
        PlacePageRow(Animates ? RowScrollMs : 0);
        _rowSettle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(RowSettleMs), DispatcherPriority.Input, (_, _) => SettlePageRow(), Dispatcher) { IsEnabled = false };
        _rowSettle.Stop(); _rowSettle.Start();
        return true;
    }
    private void SettlePageRow()
    {
        _rowSettle?.Stop();
        if (_rowScroll is not { } at) return;
        _rowScroll = Math.Round(at);
        PlacePageRow(Animates ? Soft.Choose : 0);
    }
    // Each wheel part glides the row to its new place in this time, so that notches and a touchpad's parts both move it smoothly;
    // a pause this long after the last part settles it on whole slots.
    private const int RowScrollMs = 160, RowSettleMs = 180;
    private DispatcherTimer? _rowSettle;
    // The horizontal wheel over the switch (HorizontalWheel in MainWindow.xaml.cs).
    private bool PageRowSideWheel(int delta) => PageSwitch.IsMouseOver && ScrollPageRow(delta);

    // The usage page's application pager (‹ 1/2 ›) while the usage page shows it; 0 otherwise.
    private double PagerWidth()
    {
        if (!IsUsagePage || _details || ApplicationPages.Children.Count == 0) return 0;
        double width = 0;
        foreach (UIElement child in ApplicationPages.Children) { child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); width += child.DesiredSize.Width; }
        return width;
    }

    // The chosen page's button shows no hover or press fill of its own: the one fill under it is the capsule, which glides over
    // from the page left, so a click lights nothing at the new page before the capsule arrives.
    private void MarkChosenButton()
    {
        foreach (var page in DeckPages.Order)
        {
            var button = PageButton(page);
            if (button.Template is null && !button.ApplyTemplate()) continue;
            var show = page == CurrentPage ? Visibility.Hidden : Visibility.Visible;
            foreach (var part in new[] { "HoverLayer", "PressLayer" })
                if (button.Template?.FindName(part, button) is UIElement layer) layer.Visibility = show;
        }
    }

    // A button the keyboard moves to is brought into the window; the wheel over the switch scrolls the row (ScrollPageRow).
    private bool _rowHooked;
    private void HookPageRow()
    {
        if (_rowHooked) return;
        _rowHooked = true;
        foreach (var page in DeckPages.Order)
        {
            var button = PageButton(page);
            button.GotKeyboardFocus += (_, _) => FitPageSwitch();
            button.LostKeyboardFocus += (_, _) => FitPageSwitch();
        }
        // The buttons' and gaps' whole device pixels change with the monitor's scale.
        DpiChanged += (_, _) => FitPageSwitch();
        // Handled before the panel's own wheel (PanelWheel), which would otherwise walk the pages.
        PageSwitch.MouseWheel += (_, e) => { if (ScrollPageRow(-e.Delta)) e.Handled = true; };
    }

    // The fade at each side of the window that has pages beyond it: over the outermost slot, the icons go from whole to clear at
    // the window's edge. The switch's own fill and corners stay as they are, since the mask lies on the window inside them.
    private LinearGradientBrush? _pageFade;
    private void FadePageEdges(bool left, bool right, double window, double each, bool animate)
    {
        if (!left && !right && _pageFade is null) return;
        if (_pageFade is null)
        {
            _pageFade = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0) };
            for (int i = 0; i < 4; i++) _pageFade.GradientStops.Add(new GradientStop(Colors.Black, i / 3.0));
            PageWindow.OpacityMask = _pageFade;
        }
        _pageFade.EndPoint = new Point(Math.Max(1, window), 0);
        double inner = window > 2 * each ? each / window : .5;
        var stops = _pageFade.GradientStops;
        stops[1].Offset = inner; stops[2].Offset = 1 - inner;
        FadeStop(stops[0], left, animate);
        FadeStop(stops[3], right, animate);
    }
    private static void FadeStop(GradientStop stop, bool faded, bool animate)
    {
        var to = faded ? Color.FromArgb(0, 0, 0, 0) : Colors.Black;
        if ((Color)stop.GetAnimationBaseValue(GradientStop.ColorProperty) == to) return;
        var from = stop.Color;
        stop.BeginAnimation(GradientStop.ColorProperty, null);
        stop.Color = to;
        if (animate && from != to)
            stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(from, to, TimeSpan.FromMilliseconds(Soft.Choose)) { EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop });
    }
}
