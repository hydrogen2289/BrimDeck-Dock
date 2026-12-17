using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// The scrolling part of the clipboard page's "表情" and "符号" (MainWindow.ShelfPicker.cs): the recent row, then each group under its
// heading; or the results of a search, without groups. Emoji and symbols are drawn here, only those in view, each a picture made
// once (PickerGlyphs) laid in the middle of its cell by its ink. A kaomoji stands on a light chip as wide as its text, a label of
// its own. The cells are found by where the pointer is: hover, click and right-click are reported to the page.
internal sealed class PickerSheet : Panel
{
    // Cell: a cell's side; Emoji, Symbol: their sizes; Head: a heading's height, 0 where the page has no headings (the compact page,
    // which draws a line under the recent row instead); Text: the kaomoji's size.
    public sealed record Sizes(double Cell, double Emoji, double Symbol, double Head, double Text);
    public sealed record Section(string Id, string Name, IReadOnlyList<PickerItem> Items);
    public sealed record Palette(Color Primary, Color Tertiary, Color Hairline, Color Fill, Color Hover, Color Press, double Corner, FontFamily Font);
    public sealed class Cell
    {
        public required PickerItem Item { get; init; }
        public bool Recent { get; init; }
        public Rect Box { get; set; } = Rect.Empty;
        public bool Kaomoji => Item.Kind == PickerKind.Kaomoji;
        public BrowserLabel? Label { get; set; }
    }

    public const string RecentId = "recent";
    private readonly Sizes _sizes;
    private readonly Palette _palette;
    private readonly IReadOnlyList<Section> _sections;
    private readonly IReadOnlyList<PickerItem>? _results;
    private readonly Func<double> _pixels;
    private readonly List<Cell> _cells = [];
    private readonly List<Cell> _kaomoji = [];
    private readonly List<(string Id, BrowserLabel? Label)> _headings = [];
    private readonly Dictionary<string, double> _headingAt = [];
    private double _laidWidth = -1, _height, _rule = -1;
    private ScrollViewer? _viewer;

    // Where each part starts, in order: the recent row's id, then each group's.
    public List<(string Id, double Y)> Anchors { get; } = [];
    public event Action? LaidOut;
    public event Action<Cell>? Picked;
    public event Action<Cell>? Menu;
    public event Action<Cell?>? Hovered;
    public IReadOnlyList<Cell> Cells => _cells;

    public PickerSheet(Sizes sizes, Palette palette, IReadOnlyList<Section> sections, IReadOnlyList<PickerItem> recent, IReadOnlyList<PickerItem>? results, Func<double> pixels)
    {
        _sizes = sizes; _palette = palette; _sections = sections; _results = results; _pixels = pixels;
        Background = Brushes.Transparent;
        Build(recent);
        bool hooked = false;
        Loaded += (_, _) =>
        {
            _viewer ??= FindViewer();
            if (hooked || _viewer is null) return;
            hooked = true;
            _viewer.ScrollChanged += (_, _) => { ShowKaomoji(); InvalidateVisual(); Hover(null); };
        };
    }

    // The recent row changed (a use, or one taken out of it): the sheet is laid out again with it.
    public void SetRecent(IReadOnlyList<PickerItem> recent)
    {
        if (_results is not null) return;
        Build(recent);
        _laidWidth = -1;
        InvalidateMeasure(); InvalidateVisual();
    }

    private void Build(IReadOnlyList<PickerItem> recent)
    {
        Children.Clear(); _cells.Clear(); _kaomoji.Clear(); _headings.Clear();
        _hover = null; _flash = null;
        if (_results is not null) { foreach (var item in _results) _cells.Add(NewCell(item, false)); return; }
        if (recent.Count > 0)
        {
            AddHeading(RecentId, Loc.T("最近使用", "Recently used"));
            foreach (var item in recent) _cells.Add(NewCell(item, true));
        }
        foreach (var section in _sections)
        {
            AddHeading(section.Id, section.Name);
            foreach (var item in section.Items) _cells.Add(NewCell(item, false));
        }
    }
    private void AddHeading(string id, string name)
    {
        BrowserLabel? label = null;
        if (_sizes.Head > 0)
        {
            label = new BrowserLabel { Text = name, FontFamily = _palette.Font, FontSize = Math.Max(10.5, _sizes.Text - 1.5), Foreground = new SolidColorBrush(_palette.Tertiary),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis };
            Children.Add(label);
        }
        _headings.Add((id, label));
    }
    private Cell NewCell(PickerItem item, bool recent)
    {
        var cell = new Cell { Item = item, Recent = recent };
        if (cell.Kaomoji) _kaomoji.Add(cell);
        return cell;
    }

    // Flow needs the widths of all the kaomoji, but the visual tree only needs labels near the
    // viewport. Keep measured widths across switches, never the controls or their parent sheet.
    private static readonly Dictionary<(FontFamily Font, double Size, double Dpi, string Text), double> KaoWidths = [];
    internal static double KaomojiWidth(FontFamily font, double size, DpiScale dpi, string text)
    {
        var key = (font, size, dpi.PixelsPerDip, text);
        if (KaoWidths.TryGetValue(key, out double width)) return width;
        var measure = new TextBlock { Text = text, FontFamily = font, FontSize = size };
        VisualTreeHelper.SetRootDpi(measure, dpi);
        measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (KaoWidths.Count >= 1024) KaoWidths.Clear();
        return KaoWidths[key] = Math.Ceiling(measure.DesiredSize.Width) + 16;
    }
    private void ShowKaomoji()
    {
        double at = _viewer?.VerticalOffset ?? 0;
        double view = _viewer is { ViewportHeight: > 0 } ? _viewer.ViewportHeight : 400;
        foreach (var c in _kaomoji)
        {
            if (c.Label is not null || c.Box.IsEmpty || c.Box.Bottom < at - view || c.Box.Top > at + 2 * view) continue;
            c.Label = new BrowserLabel { Text = c.Item.Text, FontFamily = _palette.Font, FontSize = _sizes.Text, Foreground = new SolidColorBrush(_palette.Primary),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false,
                TextTrimming = TextTrimming.CharacterEllipsis, ClipToBounds = true };
            Children.Add(c.Label);
        }
    }

    // ---- Layout ----
    // The cells take whole columns of Cell across the width, the scroll bar's room (8) kept at the right; kaomoji run on in a line
    // as wide as each one's text and 16 more, 4 apart, a cell's height less 6. Groups are 6 apart.
    private double GridWidth(double width) => Math.Max(_sizes.Cell, width);
    private void Lay(double width)
    {
        double gw = GridWidth(width), cell = _sizes.Cell;
        var dpi = VisualTreeHelper.GetDpi(this);
        double KaoWidth(Cell c) => Math.Min(KaomojiWidth(_palette.Font, _sizes.Text, dpi, c.Item.Text), gw);
        int cols = Math.Max(1, (int)Math.Floor(gw / cell));
        double y = 0;
        Anchors.Clear(); _headingAt.Clear(); _rule = -1;
        foreach (var c in _cells) c.Box = Rect.Empty;
        void Head(string id) { Anchors.Add((id, y)); _headingAt[id] = y; y += _sizes.Head; }
        void Grid(IEnumerable<Cell> cells)
        {
            int i = 0;
            foreach (var c in cells) { c.Box = new Rect(i % cols * cell, y + i / cols * cell, cell, cell); i++; }
            y += Math.Ceiling(i / (double)cols) * cell;
        }
        void Flow(IEnumerable<Cell> cells)
        {
            double x = 0, row = y; bool any = false;
            foreach (var c in cells)
            {
                double w = KaoWidth(c);
                if (x > 0 && x + w > gw) { x = 0; row += cell; }
                c.Box = new Rect(x, row + 3, w, cell - 6);
                x += w + 4; any = true;
            }
            if (any) y = row + cell;
        }
        if (_results is not null)
        {
            var plain = _cells.Where(c => !c.Kaomoji).ToList();
            Grid(plain);
            if (plain.Count > 0 && _kaomoji.Count > 0) y += 4;
            Flow(_kaomoji);
        }
        else
        {
            var recent = _cells.Where(c => c.Recent).ToList();
            if (recent.Count > 0)
            {
                // One row: as many as the width holds; a kaomoji keeps 4 from what is beside it.
                Head(RecentId);
                double x = 0;
                Cell? before = null;
                foreach (var c in recent)
                {
                    bool kaomoji = c.Kaomoji;
                    double w = kaomoji ? KaoWidth(c) : cell;
                    double gap = kaomoji || before?.Kaomoji == true ? 4 : 0;
                    if (x + gap + w > gw) break;
                    x += gap;
                    c.Box = kaomoji ? new Rect(x, y + 3, w, cell - 6) : new Rect(x, y, cell, cell);
                    x += w; before = c;
                }
                y += cell + 6;
                if (_sizes.Head <= 0) { _rule = y - 4; y += 2; }
            }
            int at = 0;
            var rest = _cells.Where(c => !c.Recent).ToList();
            for (int s = 0; s < _sections.Count; s++)
            {
                var section = _sections[s];
                var cells = rest.Skip(at).Take(section.Items.Count).ToList();
                at += section.Items.Count;
                Head(section.Id);
                if (section.Items.FirstOrDefault()?.Kind == PickerKind.Kaomoji) Flow(cells); else Grid(cells);
                if (s < _sections.Count - 1) y += 6;
            }
        }
        _height = y;
        _laidWidth = width;
    }
    private double Room(double width) => _viewer is { ComputedVerticalScrollBarVisibility: Visibility.Visible } ? width : width - 8;
    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsFinite(available.Width) ? available.Width : _sizes.Cell * 10;
        if (width != _laidWidth) { Lay(Room(width)); _laidWidth = width; ShowKaomoji(); Dispatcher.BeginInvoke(() => LaidOut?.Invoke()); }
        foreach (var (_, label) in _headings) label?.Measure(new Size(Math.Max(0, width - 2), _sizes.Head));
        foreach (var c in _kaomoji) c.Label?.Measure(new Size(Math.Max(0, c.Box.IsEmpty ? 0 : c.Box.Width - 8), Math.Max(0, c.Box.IsEmpty ? 0 : c.Box.Height)));
        return new Size(width, _height);
    }
    protected override Size ArrangeOverride(Size final)
    {
        foreach (var (id, label) in _headings)
            if (label is not null && _headingAt.TryGetValue(id, out double y)) label.Arrange(new Rect(2, y, Math.Max(0, final.Width - 2), _sizes.Head));
        foreach (var c in _kaomoji)
            if (c.Label is { } label) label.Arrange(c.Box.IsEmpty ? new Rect(0, 0, 0, 0) : new Rect(c.Box.X + 4, c.Box.Y, Math.Max(0, c.Box.Width - 8), c.Box.Height));
        return final;
    }

    // ---- Drawing ----
    private Cell? _hover, _flash, _held;
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        // Only the cells in view are drawn; before the list is in its viewer, those at its top.
        _viewer ??= FindViewer();
        double view = _viewer is { ViewportHeight: > 0 } ? _viewer.ViewportHeight : 400, at = _viewer?.VerticalOffset ?? 0;
        double top = at - 60, bottom = at + view + 60;
        double pixels = _pixels();
        var wanted = new List<PickerGlyphs.Key>();
        if (_rule >= 0) dc.DrawRectangle(new SolidColorBrush(_palette.Hairline), null, new Rect(2, _rule, Math.Max(0, GridWidth(Room(ActualWidth)) - 2), 1 / pixels));
        var fill = new SolidColorBrush(_palette.Fill); var hover = new SolidColorBrush(_palette.Hover); var press = new SolidColorBrush(_palette.Press);
        foreach (var c in _cells)
        {
            var box = c.Box;
            if (box.IsEmpty || box.Bottom < top || box.Top > bottom) continue;
            bool lit = c == _hover || c == _held;
            if (c.Kaomoji) dc.DrawRoundedRectangle(fill, null, box, _palette.Corner, _palette.Corner);
            if (lit || c == _flash) dc.DrawRoundedRectangle(hover, null, box, _palette.Corner, _palette.Corner);
            if (c == _flash) dc.DrawRoundedRectangle(press, null, box, _palette.Corner, _palette.Corner);
            if (c.Kaomoji) continue;
            var key = KeyOf(c, pixels);
            if (!PickerGlyphs.TryGet(key, out var made)) { wanted.Add(key); continue; }
            if (made is not { } glyph) continue;
            // In the middle of the cell by the ink, on whole device pixels so the picture is not drawn soft.
            double x = Math.Round((box.X + (box.Width - glyph.Width) / 2) * pixels) / pixels;
            double y = Math.Round((box.Y + (box.Height - glyph.Height) / 2) * pixels) / pixels;
            dc.DrawImage(glyph.Image, new Rect(x, y, glyph.Width, glyph.Height));
        }
        // Then, made ahead, the screen above and the screen below, for the wheel to find them made.
        foreach (var c in _cells)
            if (!c.Kaomoji && !c.Box.IsEmpty && c.Box.Bottom >= at - view && c.Box.Top <= at + 2 * view && (c.Box.Bottom < top || c.Box.Top > bottom))
                wanted.Add(KeyOf(c, pixels));
        PickerGlyphs.Want(wanted, _made ??= Made);
    }
    private PickerGlyphs.Key KeyOf(Cell c, double pixels)
    {
        bool emoji = c.Item.Kind == PickerKind.Emoji;
        return PickerGlyphs.KeyOf(c.Item.Text, emoji, emoji ? _sizes.Emoji : _sizes.Symbol, pixels, _palette.Primary);
    }
    // A picture arrived: the sheet is drawn again once for all that arrived together.
    private Action? _made;
    private bool _redraw;
    private void Made()
    {
        if (_redraw) return;
        _redraw = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _redraw = false; if (IsLoaded) InvalidateVisual(); });
    }

    // ---- The pointer ----
    public Cell? At(Point point) => _cells.FirstOrDefault(c => !c.Box.IsEmpty && c.Box.Contains(point));
    private void Hover(Cell? cell)
    {
        if (cell == _hover) return;
        _hover = cell;
        Cursor = cell is null ? null : Cursors.Hand;
        InvalidateVisual();
        Hovered?.Invoke(cell);
    }
    // A cell is lit while its menu is open.
    public void Hold(Cell? cell) { _held = cell; InvalidateVisual(); }
    // The cell clicked is lit brighter for a moment.
    private System.Windows.Threading.DispatcherTimer? _flashTimer;
    public void Flash(Cell cell)
    {
        _flash = cell; InvalidateVisual();
        _flashTimer ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(220) };
        _flashTimer.Tick -= EndFlash; _flashTimer.Tick += EndFlash;
        _flashTimer.Stop(); _flashTimer.Start();
    }
    private void EndFlash(object? sender, EventArgs e) { _flashTimer?.Stop(); _flash = null; InvalidateVisual(); }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); Hover(At(e.GetPosition(this))); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); Hover(null); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (At(e.GetPosition(this)) is not { } cell) return;
        e.Handled = true;
        Flash(cell);
        Picked?.Invoke(cell);
    }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        e.Handled = true;
        if (At(e.GetPosition(this)) is not { } cell) return;
        Hover(null);
        Menu?.Invoke(cell);
    }

    private ScrollViewer? FindViewer()
    {
        DependencyObject? at = this;
        while ((at = VisualTreeHelper.GetParent(at)) is not null) if (at is ScrollViewer viewer) return viewer;
        return null;
    }
}
