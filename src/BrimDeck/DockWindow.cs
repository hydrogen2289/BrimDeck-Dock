using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The dock window: a transparent, topmost, non-activating strip centred on the bottom of the primary display,
// drawn with the panel theme exactly as the notch is (an IslandBorder dressed by PanelTheme, DynamicResource
// brushes), so it follows the chosen theme, its corners and its surface transparency. The notch shape is the
// island flipped to the bottom edge: IslandBorder's shoulders flare at its top, so the surface alone is rotated
// half a turn and its rounded bottom corners become the dock's top corners, the shoulders meeting the screen edge.
// The island shape is the same surface unrotated, floating DockMetrics.IslandGap above the edge.
//
// It coexists with the Windows taskbar: nothing is hidden, reserved or hosted, and where the taskbar is at the
// bottom the dock simply lies over it. Clicks land without taking focus (WindowsHost.ConfigureOverlay), so
// activating another window from a click works as it does from the panel.
internal sealed class DockWindow : Window
{
    // Room above the surface inside the window for its shadow, which the window's edge would otherwise clip. It is
    // fully transparent, so clicks pass through it to whatever is beneath.
    private const double ShadowRoom = 18;
    private const int RefreshEveryTicks = 15; // The timer ticks every 50 ms; running windows are read every 750 ms.

    private readonly App _app;
    private DeckSettings _settings = new();
    private readonly Grid _root = new();
    private readonly IslandBorder _surface = new() { MaterialOpacity = 1 };
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TranslateTransform _slide = new();
    private readonly DropShadowEffect _shadow = new() { Direction = 90 }; // Cast upward, away from the edge.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly List<Cell> _cells = [];
    private IReadOnlyList<DockItem> _items = [];
    private string _structureKey = "";
    private int _themeGeneration = -1;
    private int _tick;
    private bool _forceRefresh, _foregroundMaximized, _tucked, _menuOpen, _disposed;
    private double _pushMilliseconds;
    private DateTime? _leftAt;
    private Rect _boundsPx;
    private double _scale = 1, _widthDip = 240, _heightDip = DockMetrics.ThicknessDefault + ShadowRoom;
    private Cell? _pressCell, _dragCell;
    private Point _dragStart;
    private bool _dragging;
    private int _dragFrom, _dragTo;
    private string _clockMinute = "";

    // One cell of the row: an application, Start, Search, the clock, or a separator (Kind "rule", no host content
    // beyond its line). Back is the hover/foreground fill, IconScale the magnification, Shift the drag reorder.
    private sealed class Cell
    {
        public required string Kind;
        public required Border Host;
        public Border Back = new();
        public Border Indicator = new();
        public ScaleTransform IconScale = new();
        public TranslateTransform Shift = new();
        public DockItem? Item;
        public double Width;
        public bool Hover;
        public TextBlock? ClockTime, ClockDate;
    }

    public DockWindow(App app)
    {
        _app = app;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        Title = Loc.T("程序坞", "Dock");
        SetResourceReference(FontFamilyProperty, "FontPanel");
        SetResourceReference(ForegroundProperty, "PanelPrimary");
        _surface.SetResourceReference(Border.BackgroundProperty, "PanelSurface");
        _surface.Effect = _shadow;
        // The row itself takes the clicks between cells (the empty-area menu); the room above it does not.
        _row.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        _root.Children.Add(_surface);
        _root.Children.Add(_row);
        _root.RenderTransform = _slide;
        Content = _root;
        _row.MouseMove += (_, e) => { if (!_dragging) MagnifyAt(e.GetPosition(_row).X); };
        _row.MouseLeave += (_, _) => ResetMagnify();
        _root.MouseRightButtonUp += (_, e) => { if (!e.Handled) { EmptyMenu(); e.Handled = true; } };
        SourceInitialized += (_, _) => WindowsHost.ConfigureOverlay(this, capturable: false);
        DpiChanged += (_, _) => Place();
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) => _timer.Stop();
    }

    // Applies the settings: theme, shape and size, what the row shows, and where the window sits. Idempotent, and
    // cheap when nothing changed, so App can call it on every settings change.
    public void Apply(DeckSettings settings)
    {
        _settings = settings;
        bool themeChanged = PanelTheme.Generation != _themeGeneration;
        Dress();
        Refresh(force: themeChanged);
        Place();
        if (_settings.DockAutoHide == DockAutoHide.Off) Reveal();
        else if (_tucked) _slide.Y = TuckedY;
    }

    public void ShowDock()
    {
        if (_disposed) return;
        if (!IsVisible) Show();
        Place();
        Refresh(force: true);
        _timer.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        Close();
    }

    private double Thickness => DockMetrics.FitThickness(_settings.DockThickness);
    private double Gap => _settings.DockShape == DockShape.Island ? DockMetrics.IslandGap : 0;
    private double TuckedY => Thickness + Gap - DockMetrics.TuckedStrip;
    private bool Animate => Soft.For(_settings);

    // The surface in the panel theme: gradient, motifs, rim and shadow from PanelTheme.Dress, the base color and
    // the see-through surface as the panel has them, corners square in a pixel theme (PanelTheme.Corner).
    private void Dress()
    {
        double radius = PanelTheme.Corner(DockMetrics.CornerRadius);
        bool notch = _settings.DockShape == DockShape.Notch;
        _surface.ShoulderRadius = notch ? DockMetrics.ShoulderRadius : 0;
        // Rotated half a turn, the border's bottom corners are the dock's top corners and its shoulders meet the
        // bottom edge; the island keeps all four corners and is not rotated.
        _surface.CornerRadius = notch ? new CornerRadius(0, 0, radius, radius) : new CornerRadius(radius);
        _surface.RenderTransformOrigin = new Point(0.5, 0.5);
        _surface.RenderTransform = notch ? new RotateTransform(180) : null;
        _surface.Margin = new Thickness(0, ShadowRoom, 0, Gap);
        _surface.SurfaceOpacity = 1 - Math.Clamp(_settings.SurfaceTransparency, 0, DeckSettings.MaxSurfaceTransparency) / 100.0;
        PanelTheme.Dress(_surface, dpiScale: _scale);
        PanelTheme.Dress(_shadow);
        _row.Margin = new Thickness(0, ShadowRoom, 0, Gap);
        _themeGeneration = PanelTheme.Generation;
    }

    // Reads the running windows and shows them. The row is rebuilt only when its structure changed (which cells,
    // in which order, at which size); a foreground change or a window opening in an application already shown
    // updates the cells in place, so the dock does not flicker under the pointer.
    private void Refresh(bool force = false)
    {
        if (_disposed) return;
        var (bounds, _, scale) = WindowsHost.PrimaryScreen();
        bool moved = bounds != _boundsPx || scale != _scale;
        _boundsPx = bounds; _scale = scale > 0 ? scale : 1;
        var snapshot = DockWindows.Read();
        _foregroundMaximized = snapshot.ForegroundMaximized;
        var pinned = _settings.DockPinnedApps.Select(DockWindows.DescribePinned).ToList();
        _items = DockModel.Build(pinned, snapshot.Windows, _items.Select(item => item.Key).ToList());
        string key = StructureKey();
        if (force || key != _structureKey) { _structureKey = key; BuildCells(); }
        else UpdateStates();
        UpdateClock();
        if (moved) { Dress(); Place(); }
    }

    private string StructureKey() => string.Join("|",
        _settings.DockShape, Thickness, _settings.DockShowStart, _settings.DockShowSearch, _settings.DockShowClock,
        _settings.Clock24Hour, PanelTheme.Generation, Loc.Language, _boundsPx.Width, _scale,
        string.Join(",", _items.Select(item => item.Key)));

    private void BuildCells()
    {
        _cells.Clear();
        _row.Children.Clear();
        double cell = DockMetrics.Cell(Thickness);
        double clockWidth = Math.Max(58, cell * 1.7);
        int appCells = _items.Count + (_settings.DockShowStart ? 1 : 0) + (_settings.DockShowSearch ? 1 : 0);
        bool leading = _settings.DockShowStart || _settings.DockShowSearch;
        int rules = (leading && (_items.Count > 0 || _settings.DockShowClock) ? 1 : 0)
            + (_settings.DockShowClock && (leading || _items.Count > 0) ? 1 : 0);
        double natural = DockModel.Width(Enumerable.Repeat(cell, appCells)
            .Concat(Enumerable.Repeat(9d, rules))
            .Concat(_settings.DockShowClock ? new[] { clockWidth } : Array.Empty<double>()));
        // More applications than the display is wide: the cells narrow (to a floor) rather than the dock running
        // off both edges. Past the floor the dock is wider than the display and centred, its ends out of reach.
        double room = _boundsPx.Width > 0 ? _boundsPx.Width / _scale - 16 : natural;
        if (natural > room && appCells > 0)
            cell = Math.Max(22, cell - (natural - room) / appCells);
        double icon = DockMetrics.Icon(cell);

        if (_settings.DockShowStart) AddCell(StartCell(cell, icon));
        if (_settings.DockShowSearch) AddCell(GlyphCell("search", cell, icon, Loc.T("搜索", "Search")));
        if (leading && (_items.Count > 0 || _settings.DockShowClock)) AddCell(RuleCell());
        foreach (var item in _items) AddCell(AppCell(item, cell, icon));
        if (_settings.DockShowClock && (leading || _items.Count > 0)) AddCell(RuleCell());
        if (_settings.DockShowClock) AddCell(ClockCell(clockWidth));

        _widthDip = DockModel.Width(_cells.Select(c => c.Width));
        _heightDip = Thickness + Gap + ShadowRoom;
        Width = _widthDip;
        Height = _heightDip;
        UpdateStates();
    }

    private void AddCell(Cell cell)
    {
        _cells.Add(cell);
        _row.Children.Add(cell.Host);
    }

    // The cell's frame: the hover/foreground fill, the content (scaled by magnification), and the running
    // indicator at the bottom. The host is the full thickness tall so the whole strip answers the pointer.
    private Cell Frame(string kind, double width, UIElement content, string name)
    {
        // A nearly transparent background, so the whole cell answers the pointer and not only the icon in it.
        var cell = new Cell
        {
            Kind = kind, Width = width,
            Host = new Border { Width = width, Height = Thickness, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) }
        };
        cell.Back = new Border
        {
            Height = Math.Min(width, Thickness - 8), Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(PanelTheme.Corner(10)), VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, IsHitTestVisible = false
        };
        var holder = new Grid
        {
            Width = width, Height = Thickness, RenderTransform = cell.IconScale,
            RenderTransformOrigin = new Point(0.5, 0.5), IsHitTestVisible = false
        };
        holder.Children.Add(content);
        cell.Indicator = new Border
        {
            Width = DockMetrics.IndicatorWidth, Height = DockMetrics.IndicatorHeight,
            CornerRadius = new CornerRadius(DockMetrics.IndicatorHeight / 2),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 2), Visibility = Visibility.Hidden, IsHitTestVisible = false
        };
        var grid = new Grid();
        grid.Children.Add(cell.Back);
        grid.Children.Add(holder);
        grid.Children.Add(cell.Indicator);
        cell.Host.Child = grid;
        cell.Host.RenderTransform = cell.Shift;
        cell.Host.ToolTip = name;
        AutomationProperties.SetName(cell.Host, name);
        cell.Host.MouseEnter += (_, _) => { cell.Hover = true; PaintBack(cell); };
        cell.Host.MouseLeave += (_, _) => { cell.Hover = false; PaintBack(cell); };
        cell.Host.PreviewMouseLeftButtonDown += (_, e) => Press(cell, e);
        cell.Host.MouseMove += (_, e) => Drag(cell, e);
        cell.Host.MouseLeftButtonUp += (_, e) => Release(cell, e);
        cell.Host.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) MiddleClick(cell); };
        cell.Host.MouseRightButtonUp += (_, e) => { CellMenu(cell); e.Handled = true; };
        return cell;
    }

    private Cell AppCell(DockItem item, double cell, double icon)
    {
        string name = DockWindows.NameFor(item);
        UIElement content;
        int pixels = (int)Math.Round(icon * Math.Max(1, _scale) * 2);
        if (DockWindows.IconFor(item, pixels) is { } image)
            content = new Image
            {
                Source = image, Width = icon, Height = icon, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        else
        {
            // No icon from the shell: the application's initial, as the collapsed rings letter an application.
            var letter = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?",
                FontSize = icon * 0.72, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            letter.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
            content = letter;
        }
        RenderOptions.SetBitmapScalingMode(content, BitmapScalingMode.HighQuality);
        var made = Frame("app", cell, content, name);
        made.Item = item;
        return made;
    }

    // The Start button: the four panes, drawn rather than taken from an icon font so it follows the theme's ink.
    private Cell StartCell(double cell, double icon)
    {
        double pane = Math.Round(icon * 0.36);
        var panes = new UniformGrid
        {
            Columns = 2, Rows = 2, Width = pane * 2 + 4, Height = pane * 2 + 4,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < 4; i++)
        {
            var square = new Rectangle { Width = pane, Height = pane, Margin = new Thickness(1) };
            square.SetResourceReference(Shape.FillProperty, "PanelPrimary");
            panes.Children.Add(square);
        }
        return Frame("start", cell, panes, Loc.T("开始", "Start"));
    }

    private Cell GlyphCell(string kind, double cell, double icon, string name)
    {
        var glyph = new Path
        {
            Data = Geometry.Parse("M10,3.5 A6.5,6.5 0 1 1 9.99,3.5 M15,15 L20.5,20.5"),
            Width = icon, Height = icon, Stretch = Stretch.Uniform, StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        glyph.SetResourceReference(Shape.StrokeProperty, "PanelPrimary");
        return Frame(kind, cell, glyph, name);
    }

    private Cell ClockCell(double width)
    {
        var time = new TextBlock
        {
            FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
        var date = new TextBlock { FontSize = 9.5, HorizontalAlignment = HorizontalAlignment.Center };
        date.SetResourceReference(TextBlock.ForegroundProperty, "PanelSecondary");
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
        stack.Children.Add(time);
        stack.Children.Add(date);
        var made = Frame("clock", width, stack, Loc.T("日历", "Calendar"));
        made.ClockTime = time;
        made.ClockDate = date;
        _clockMinute = "";
        return made;
    }

    private Cell RuleCell()
    {
        var line = new Border { Width = 1, Margin = new Thickness(4, 10, 4, 10) };
        line.SetResourceReference(Border.BackgroundProperty, "PanelTrack");
        var cell = new Cell { Kind = "rule", Width = 9, Host = new Border { Width = 9, Height = Thickness, Child = line } };
        cell.Host.IsHitTestVisible = false;
        return cell;
    }

    // The cells as the items now are: which application each holds, its indicator and fill, and its tooltip.
    private void UpdateStates()
    {
        var byKey = _items.ToDictionary(item => item.Key);
        foreach (var cell in _cells)
        {
            if (cell.Kind != "app" || cell.Item is null) continue;
            if (byKey.TryGetValue(cell.Item.Key, out var item)) cell.Item = item;
            bool running = cell.Item.IsRunning, foreground = cell.Item.IsForeground;
            cell.Indicator.Visibility = running ? Visibility.Visible : Visibility.Hidden;
            if (running)
            {
                cell.Indicator.SetResourceReference(Border.BackgroundProperty, foreground ? "PanelAccent" : "PanelTertiary");
                Soft.Glide(cell.Indicator, WidthProperty,
                    foreground ? DockMetrics.IndicatorForegroundWidth : DockMetrics.IndicatorWidth, Animate, Soft.Quick);
            }
            string name = DockWindows.NameFor(cell.Item);
            cell.Host.ToolTip = cell.Item.Windows.Count > 1
                ? Loc.T($"{name} · {cell.Item.Windows.Count} 个窗口", $"{name} · {cell.Item.Windows.Count} windows")
                : name;
            AutomationProperties.SetName(cell.Host, name);
            PaintBack(cell);
        }
    }

    private void PaintBack(Cell cell)
    {
        if (cell.Item?.IsForeground == true) cell.Back.SetResourceReference(Border.BackgroundProperty, "PanelFillSelected");
        else if (cell.Hover) cell.Back.SetResourceReference(Border.BackgroundProperty, "PanelHover");
        else { cell.Back.ClearValue(Border.BackgroundProperty); cell.Back.Background = Brushes.Transparent; }
    }

    private void UpdateClock()
    {
        var clock = _cells.FirstOrDefault(cell => cell.Kind == "clock");
        if (clock?.ClockTime is null || clock.ClockDate is null) return;
        var now = DateTime.Now;
        string minute = now.ToString("yyyy-MM-dd HH:mm");
        if (minute == _clockMinute) return;
        _clockMinute = minute;
        clock.ClockTime.Text = now.ToString(_settings.Clock24Hour ? "HH:mm" : "h:mm", Loc.Culture);
        clock.ClockDate.Text = now.ToString(Loc.T("M月d日 ddd", "ddd, MMM d"), Loc.Culture);
        clock.Host.ToolTip = now.ToString(Loc.T("yyyy年M月d日 dddd", "dddd, MMMM d, yyyy"), Loc.Culture);
    }

    // Centred on the bottom of the primary display, in device pixels first when the window's DPI is not the
    // display's yet, as MainWindow.Place does: WPF turns Left and Top into pixels with the DPI the window has now.
    private void Place()
    {
        if (_boundsPx.Width <= 0) (_boundsPx, _, _scale) = WindowsHost.PrimaryScreen();
        Width = _widthDip;
        Height = _heightDip;
        double leftPx = _boundsPx.Left + (_boundsPx.Width - _widthDip * _scale) / 2;
        double topPx = _boundsPx.Bottom - _heightDip * _scale;
        if (PresentationSource.FromVisual(this) is not null
            && VisualTreeHelper.GetDpi(this).DpiScaleX is var dpi && dpi != _scale)
            WindowsHost.MoveTo(this, (int)Math.Round(leftPx), (int)Math.Round(topPx));
        double current = PresentationSource.FromVisual(this) is null ? _scale : VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (!(current > 0)) current = _scale;
        Left = leftPx / current;
        Top = topPx / current;
    }

    // ---- Pointer ----

    private void MagnifyAt(double x)
    {
        double centre = 0;
        foreach (var cell in _cells)
        {
            double middle = centre + cell.Width / 2;
            centre += cell.Width;
            if (cell.Kind is "rule" or "clock") continue;
            double scale = _settings.DockMagnify
                ? DockModel.Magnify((x - middle) / Math.Max(1, cell.Width)) : 1;
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleXProperty, scale, Animate, 90, 0.005);
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleYProperty, scale, Animate, 90, 0.005);
        }
    }

    private void ResetMagnify()
    {
        foreach (var cell in _cells)
        {
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleXProperty, 1, Animate, Soft.Quick);
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleYProperty, 1, Animate, Soft.Quick);
        }
    }

    private void Press(Cell cell, MouseButtonEventArgs e)
    {
        _pressCell = cell;
        _dragging = false;
        if (cell.Kind == "app" && cell.Item?.IsPinned == true)
        {
            _dragCell = cell;
            _dragStart = e.GetPosition(_row);
            _dragFrom = _dragTo = PinnedCells().IndexOf(cell);
            cell.Host.CaptureMouse();
        }
    }

    // Dragging a pinned cell sideways reorders the pins: the dragged cell follows the pointer and the ones it
    // passes step aside, so the place it will land in is the place it is shown in. The order is saved on release.
    private void Drag(Cell cell, MouseEventArgs e)
    {
        if (_dragCell != cell || e.LeftButton != MouseButtonState.Pressed) return;
        double dx = e.GetPosition(_row).X - _dragStart.X;
        if (!_dragging && Math.Abs(dx) < 6) return;
        _dragging = true;
        var pinned = PinnedCells();
        double step = Math.Max(1, cell.Width);
        _dragTo = Math.Clamp(_dragFrom + (int)Math.Round(dx / step), 0, pinned.Count - 1);
        cell.Shift.X = Math.Clamp(dx, -_dragFrom * step, (pinned.Count - 1 - _dragFrom) * step);
        Panel.SetZIndex(cell.Host, 10);
        for (int i = 0; i < pinned.Count; i++)
        {
            if (pinned[i] == cell) continue;
            double shift = _dragFrom < _dragTo && i > _dragFrom && i <= _dragTo ? -step
                : _dragFrom > _dragTo && i < _dragFrom && i >= _dragTo ? step : 0;
            Soft.Glide(pinned[i].Shift, TranslateTransform.XProperty, shift, Animate, Soft.Quick);
        }
    }

    private void Release(Cell cell, MouseButtonEventArgs e)
    {
        bool wasDragging = _dragging;
        if (_dragCell == cell)
        {
            cell.Host.ReleaseMouseCapture();
            _dragCell = null;
            _dragging = false;
            foreach (var pinned in PinnedCells())
            {
                pinned.Shift.BeginAnimation(TranslateTransform.XProperty, null);
                pinned.Shift.X = 0;
                Panel.SetZIndex(pinned.Host, 0);
            }
            if (wasDragging && _dragFrom != _dragTo)
            {
                int from = _dragFrom, to = _dragTo;
                ChangeSettings(s => s.DockPinnedApps = DockModel.Reorder(s.DockPinnedApps, from, to));
                e.Handled = true;
                return;
            }
        }
        if (_pressCell == cell && !wasDragging) Activate(cell);
        _pressCell = null;
    }

    private List<Cell> PinnedCells() =>
        _cells.Where(cell => cell.Kind == "app" && cell.Item?.IsPinned == true).ToList();

    private void Activate(Cell cell)
    {
        switch (cell.Kind)
        {
            case "start": DockWindows.OpenStart(); return;
            case "search": DockWindows.OpenSearch(); return;
            case "clock": DockWindows.OpenCalendar(); return;
            case "app" when cell.Item is { } item: ActivateItem(cell, item); return;
        }
    }

    // A click on an application: launch it when it is not running, bring its window forward, minimize it when it
    // is already in front, and offer its windows to choose from when there are several.
    private void ActivateItem(Cell cell, DockItem item)
    {
        if (!item.IsRunning) { Launch(item); return; }
        if (item.Windows.Count == 1)
        {
            var window = item.Windows[0];
            if (window.IsForeground) DockWindows.Minimize(window.Handle);
            else DockWindows.Activate(window.Handle);
            _forceRefresh = true;
            return;
        }
        var menu = Menu(cell);
        var heading = new MenuItem { Header = DockWindows.NameFor(item), IsEnabled = false };
        menu.Items.Add(heading);
        menu.Items.Add(new Separator());
        foreach (var window in item.Windows)
        {
            var entry = new MenuItem
            {
                Header = window.IsForeground
                    ? Loc.T($"{window.Title}（当前）", $"{window.Title} (current)")
                    : window.Title
            };
            var target = window;
            entry.Click += (_, _) =>
            {
                if (target.IsForeground) DockWindows.Minimize(target.Handle);
                else DockWindows.Activate(target.Handle);
                _forceRefresh = true;
            };
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void MiddleClick(Cell cell)
    {
        if (cell.Kind == "app" && cell.Item is { } item) Launch(item);
    }

    private void Launch(DockItem item)
    {
        string target = item.Target.Length > 0 ? item.Target : DockModel.PinTargetFor(item);
        if (DockWindows.Launch(target)) _forceRefresh = true;
    }

    // ---- Menus ----

    private ContextMenu Menu(Cell? cell)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = cell?.Host ?? (UIElement)_row,
            Placement = PlacementMode.Top,
            HorizontalOffset = cell is null ? 0 : cell.Width / 2 - 70
        };
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => _menuOpen = false;
        return menu;
    }

    private static MenuItem Entry(string header, Action action, bool enabled = true)
    {
        var entry = new MenuItem { Header = header, IsEnabled = enabled };
        entry.Click += (_, _) => action();
        return entry;
    }

    private void CellMenu(Cell cell)
    {
        if (cell.Kind != "app" || cell.Item is not { } item) { EmptyMenu(); return; }
        var menu = Menu(cell);
        menu.Items.Add(Entry(item.IsRunning
            ? Loc.T("新建窗口", "New window") : Loc.T("打开", "Open"), () => Launch(item)));
        if (item.IsPinned)
            menu.Items.Add(Entry(Loc.T("取消固定", "Unpin from dock"),
                () => ChangeSettings(s => s.DockPinnedApps.RemoveAll(
                    target => string.Equals(target, item.Target, StringComparison.OrdinalIgnoreCase)))));
        else
        {
            string target = DockModel.PinTargetFor(item);
            menu.Items.Add(Entry(Loc.T("固定到程序坞", "Pin to dock"),
                () => ChangeSettings(s => { if (!s.DockPinnedApps.Contains(target, StringComparer.OrdinalIgnoreCase)) s.DockPinnedApps.Add(target); }),
                enabled: target.Length > 0));
        }
        if (item.IsRunning)
        {
            menu.Items.Add(new Separator());
            var first = item.Windows[0];
            menu.Items.Add(Entry(Loc.T("关闭窗口", "Close window"),
                () => { DockWindows.Close(first.Handle); _forceRefresh = true; }));
            if (item.Windows.Count > 1)
                menu.Items.Add(Entry(Loc.T("关闭全部窗口", "Close all windows"), () =>
                {
                    foreach (var window in item.Windows) DockWindows.Close(window.Handle);
                    _forceRefresh = true;
                }));
        }
        menu.IsOpen = true;
    }

    // The menu of the dock's empty places: its settings, its auto-hide, and putting it away.
    private void EmptyMenu()
    {
        var menu = Menu(null);
        menu.Placement = PlacementMode.MousePoint;
        menu.Items.Add(Entry(Loc.T("程序坞设置", "Dock settings"),
            () => _app.OpenSettingsPage(SettingsWindow.DockSettingsPage)));
        var hide = new MenuItem { Header = Loc.T("自动隐藏", "Auto-hide") };
        foreach (var (mode, label) in new[]
        {
            (DockAutoHide.Off, Loc.T("关闭", "Off")),
            (DockAutoHide.Maximized, Loc.T("窗口最大化时", "When a window is maximized")),
            (DockAutoHide.Always, Loc.T("始终", "Always"))
        })
        {
            var entry = new MenuItem { Header = label, IsCheckable = true, IsChecked = _settings.DockAutoHide == mode };
            var chosen = mode;
            entry.Click += (_, _) => ChangeSettings(s => s.DockAutoHide = chosen);
            hide.Items.Add(entry);
        }
        menu.Items.Add(hide);
        menu.Items.Add(new Separator());
        // With auto-hide on, hiding is tucking it away now; with it off, hiding turns the dock off, which the
        // settings page (and only it) turns back on.
        menu.Items.Add(Entry(Loc.T("隐藏程序坞", "Hide dock"), () =>
        {
            if (_settings.DockAutoHide != DockAutoHide.Off) Tuck();
            else ChangeSettings(s => s.DockEnabled = false);
        }));
        menu.IsOpen = true;
    }

    private void ChangeSettings(Action<DeckSettings> edit)
    {
        var settings = _app.Settings.Copy();
        edit(settings);
        _app.UpdateSettings(settings);
    }

    // ---- Auto-hide and the clock ----

    private void Tick()
    {
        if (_disposed || !IsVisible) return;
        if (_forceRefresh || ++_tick % RefreshEveryTicks == 0) { _forceRefresh = false; Refresh(); }
        UpdateClock();
        AutoHide();
    }

    // Tucked, the dock leaves a DockMetrics.TuckedStrip strip at the edge; pushing the pointer into that strip
    // for DockMetrics.RevealPushMilliseconds brings it back. Shown, it tucks again once the pointer has left it
    // (with a short grace, and never while a menu or a drag is under way). The cursor is polled in device pixels,
    // as the panel polls it, because a tucked dock is mostly not there to receive mouse events.
    private void AutoHide()
    {
        bool wanted = _settings.DockAutoHide == DockAutoHide.Always
            || _settings.DockAutoHide == DockAutoHide.Maximized && _foregroundMaximized;
        if (!wanted) { _pushMilliseconds = 0; _leftAt = null; Reveal(); return; }
        var cursor = WindowsHost.Cursor();
        double left = _boundsPx.Left + (_boundsPx.Width - _widthDip * _scale) / 2;
        double right = left + _widthDip * _scale;
        if (_tucked)
        {
            bool pushing = cursor.Y >= _boundsPx.Bottom - 3 && cursor.X >= left && cursor.X <= right;
            _pushMilliseconds = pushing ? _pushMilliseconds + _timer.Interval.TotalMilliseconds : 0;
            if (_pushMilliseconds >= DockMetrics.RevealPushMilliseconds) { _pushMilliseconds = 0; Reveal(); }
            return;
        }
        double top = _boundsPx.Bottom - (Thickness + Gap) * _scale;
        bool inside = cursor.X >= left - 8 && cursor.X <= right + 8
            && cursor.Y >= top - 8 && cursor.Y <= _boundsPx.Bottom;
        if (inside || _menuOpen || _dragging) { _leftAt = null; return; }
        _leftAt ??= DateTime.Now;
        if (DateTime.Now - _leftAt.Value > TimeSpan.FromMilliseconds(300)) { _leftAt = null; Tuck(); }
    }

    private void Tuck()
    {
        if (_tucked) return;
        _tucked = true;
        ResetMagnify();
        Soft.Glide(_slide, TranslateTransform.YProperty, TuckedY, Animate, Soft.Short);
    }

    private void Reveal()
    {
        if (!_tucked) return;
        _tucked = false;
        Soft.Glide(_slide, TranslateTransform.YProperty, 0, Animate, Soft.Short);
    }
}
