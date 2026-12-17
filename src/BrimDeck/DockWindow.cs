using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Shell;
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
    // The strip Windows keeps free of windows along the bottom of the primary display while the dock is up and
    // not hiding (PixelPerch's appbar + workarea): maximised windows stop at its top edge instead of under it.
    private readonly DockAppBar _appBar = new();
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
    // The window previews: opened when the pointer rests on an app cell, closed when it leaves the dock.
    private readonly DockPeek _peek = new();
    private Cell? _peekCell;
    private int _peekTicks;
    // The tray icons the dock hosts, read out of Explorer's overflow toolbar every few seconds.
    private List<TrayIcons.Icon> _trayIcons = [];
    private int _trayTick;
    private string _trayKey = "";
    private bool _trayChanged;
    // The status buttons' readings (DockStatus), taken afresh on every refresh: the battery, the speaker, the
    // keyboard language and the network. The speed readout, when switched on, is sampled once a second on ticks.
    private DockStatus.BatteryState _battery = DockStatus.BatteryState.None;
    private DockStatus.SoundState _sound;
    private string _langTop = "", _langBottom = "";
    private int _langCount;
    private DockStatus.NetState _net = DockStatus.NetState.Offline;
    private bool _netSpeed;
    private (long Received, long Sent) _netOctets;
    private DateTime _netAt;
    private double _netDownRate, _netUpRate;
    // Search was in front when the search button went down: the click closes it again rather than reopening it.
    private bool _searchWasOpen;

    // One cell of the row: an application, Start, Search, the clock, a status button, or a separator (Kind "rule", no
    // host content beyond its line). Back is the hover/foreground fill, IconScale the magnification, Shift the drag
    // reorder. Glyph is the stroke drawing of the status buttons that change with their reading (sound, network).
    private sealed class Cell
    {
        public required string Kind;
        public required Border Host;
        public Border Back = new();
        public Border Indicator = new();
        public Border Badge = new();
        public Border? Flash;
        public ScaleTransform IconScale = new(), BackScale = new();
        public TranslateTransform Shift = new(), BadgeShift = new();
        public DockItem? Item;
        public TrayIcons.Icon? Tray;
        public double Width;
        public bool Hover;
        public TextBlock? ClockTime, ClockDate, BadgeText;
        // The status buttons' glyphs: Segoe Fluent Icons characters, as PixelPerch draws its dock's (its painter.icon).
        public TextBlock? Glyph;
        public string GlyphKey = "";
        public TextBlock? StatusText, SpeedDown, SpeedUp, LangTop, LangBottom;
    }

    // Segoe Fluent Icons, the family PixelPerch draws its glyphs with on Windows 11 (GLYPH_SEARCH, GLYPH_SOUND,
    // GLYPH_WIFI, GLYPH_WIRED, GLYPH_QUICK, the battery's steps...). The characters are the same code points.
    private static readonly FontFamily FluentIcons = new("Segoe Fluent Icons");
    private static readonly SolidColorBrush ChargingBrush = Frozen(0x34, 0xC7, 0x59);
    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly bool _iconOnly;

    public DockWindow(App app, bool iconOnly = false)
    {
        _app = app;
        _iconOnly = iconOnly;
        WindowStyle = WindowStyle.None;
        // A Windows 11 system backdrop (acrylic) needs an ordinary window, not a layered one; the frame is stretched
        // over the whole client and the window cut to the glass (DockAcrylic, real blur behind the glass). Where that
        // is not available the layered, translucent window stays. Icons-only has no glass to blur, so it always
        // stays a layered window: its empty space is then fully transparent and clicks pass through it.
        bool acrylic = DockAcrylic.Supported && !iconOnly;
        if (acrylic)
        {
            AllowsTransparency = false;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(-1),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
            });
        }
        else AllowsTransparency = true;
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
        // A program or shortcut dropped beside the applications is pinned (drop.rs).
        _row.AllowDrop = true;
        _row.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Source is not null) e.Effects = DragDropEffects.Copy;
            else e.Effects = DragDropEffects.None;
            e.Handled = true;
        };
        _row.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                foreach (var file in files)
                    if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        ChangeSettings(s => { if (!s.DockPinnedApps.Contains(file, StringComparer.OrdinalIgnoreCase)) s.DockPinnedApps.Add(file); });
            e.Handled = true;
        };
        _root.Children.Add(_surface);
        _root.Children.Add(_row);
        _root.RenderTransform = _slide;
        Content = _root;
        _row.MouseMove += (_, e) => { if (!_dragging) MagnifyAt(e.GetPosition(_row).X); };
        _row.MouseLeave += (_, _) => ResetMagnify();
        // The dock stays centred while its width springs from one set of cells to the next.
        SizeChanged += (_, _) => { Recenter(); UpdateGlassRegion(); };
        // With DockWheelVolume on, the wheel anywhere over the dock turns the volume, as PixelPerch's wheel_volume does.
        _row.PreviewMouseWheel += (_, e) => { if (_settings.DockWheelVolume) { WheelVolume(e.Delta); e.Handled = true; } };
        _root.MouseRightButtonUp += (_, e) => { if (!e.Handled) { EmptyMenu(); e.Handled = true; } };
        SourceInitialized += (_, _) =>
        {
            WindowsHost.ConfigureOverlay(this, capturable: false);
            if (acrylic && DockAcrylic.TryEnable(this))
            {
                _acrylic = true;
                _surface.Effect = null; // The window is the glass itself; DWM blurs behind it and rounds its corners.
                Dress();
                UpdateGlassRegion();
            }
        };
        _surface.SizeChanged += (_, _) => UpdateGlassRegion();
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
        else if (_tucked) { if (_acrylic) Top = _topBase + TuckedY; else _slide.Y = TuckedY; }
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
        _appBar.Dispose();
        _peek.Dispose();
        Close();
    }

    private bool _widthReady, _swellOn, _acrylic;
    private double _topBase;
    // True when the window was created for "icons only" (set from the settings before the window exists).
    public bool IconOnly => _iconOnly;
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
        // Acrylic mode: the window is exactly the glass and DWM rounds it and blurs behind it, so the surface fills
        // the window squarely and the compositor's corner does the rounding.
        // Icons only: no glass at all - the surface (panel, rim and shadow with it) is collapsed and the layered window's
        // transparent area passes clicks through, leaving just the row of icons and text over the desktop.
        _surface.Visibility = _iconOnly ? Visibility.Collapsed : Visibility.Visible;
        _surface.ShoulderRadius = notch && !_acrylic ? DockMetrics.ShoulderRadius : 0;
        // Rotated half a turn, the border's bottom corners are the dock's top corners and its shoulders meet the
        // bottom edge; the island keeps all four corners and is not rotated.
        _surface.CornerRadius = _acrylic ? new CornerRadius(0) : notch ? new CornerRadius(0, 0, radius, radius) : new CornerRadius(radius);
        _surface.RenderTransformOrigin = new Point(0.5, 0.5);
        _surface.RenderTransform = notch && !_acrylic ? new RotateTransform(180) : null;
        _surface.Margin = _acrylic ? new Thickness(0) : new Thickness(0, ShadowRoom, 0, Gap);
        _swellOn = false;
        // The dock's own transparency, independent of the panel's: PixelPerch's glass is its tint at 50% by default
        // and never below 20% solid (DockMetrics.GlassOpacity), so the dark glass panel stays visible at any setting.
        _surface.SurfaceOpacity = DockMetrics.GlassOpacity(_settings.DockTransparency);
        PanelTheme.Dress(_surface, dpiScale: _scale);
        PanelTheme.Dress(_shadow);
        _row.Margin = _acrylic ? new Thickness(0) : new Thickness(0, ShadowRoom, 0, Gap);
        _themeGeneration = PanelTheme.Generation;
        UpdateGlassRegion();
    }

    // The window's region follows the glass itself: its bounds inside the window as they are now (the surface swells
    // up into the shadow's room while an icon is grown, and the window springs wider with its cells).
    private void UpdateGlassRegion() { }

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
        if (_app.Notices is { } notices) DockBadges.Update(notices.Hub.Notices);
        if (_settings.DockShowTray) _trayChanged |= ConsumeTrayRead();
        ReadStatus();
        string key = StructureKey();
        if (force || key != _structureKey || _trayChanged) { _trayChanged = false; _structureKey = key; BuildCells(); }
        else UpdateStates();
        UpdateClock();
        if (moved) { Dress(); Place(); }
    }

    private bool BatteryCellShown => _settings.DockShowBattery && _battery.Present;
    private bool SoundCellShown => _settings.DockShowSound && _sound.Present;
    private bool LangCellShown => _settings.DockShowLang && _langCount > 1;
    private bool NetCellShown => _settings.DockShowNet;
    private bool DesktopCellShown => _settings.DockShowDesktop;

    private string StructureKey() => string.Join("|",
        _settings.DockShape, Thickness, _settings.DockShowStart, _settings.DockShowSearch, _settings.DockShowClock, _settings.DockShowQuick,
        _settings.DockShowTray, _trayKey,
        _settings.DockShowDesktop, _settings.DockShowBattery, _settings.DockShowSound, _settings.DockShowLang, _settings.DockShowNet,
        _battery.Present, _sound.Present, _langCount > 1, _netSpeed,
        _settings.Clock24Hour, PanelTheme.Generation, Loc.Language, _boundsPx.Width, _scale,
        string.Join(",", _items.Select(item => item.Key)));

    // The status buttons' readings, each read afresh on every refresh (every 750 ms), as PixelPerch reads its dock's.
    private void ReadStatus()
    {
        _battery = DockStatus.ReadBattery();
        _sound = DockStatus.ReadSound();
        _langCount = DockStatus.Layouts().Count;
        // The label is Windows' own for the layout of the window in front (the dock never takes the foreground).
        if (DockStatus.LayoutLabel(DockStatus.CurrentLayout()) is { } label) { _langTop = label.Language; _langBottom = label.Region; }
        else { _langTop = ""; _langBottom = ""; }
        _net = DockStatus.ReadNet();
        if (_netSpeed) SampleNet(force: false);
    }

    // A reading of the octets moved so far; the rate since the previous reading over the seconds between them.
    private void SampleNet(bool force)
    {
        var now = DateTime.UtcNow;
        var octets = DockStatus.NetOctets();
        if (_netAt == default) { _netOctets = octets; _netAt = now; return; }
        double seconds = (now - _netAt).TotalSeconds;
        if (!force && seconds < 0.8) return;
        _netDownRate = DockStatusModel.PerSecond(_netOctets.Received, octets.Received, seconds);
        _netUpRate = DockStatusModel.PerSecond(_netOctets.Sent, octets.Sent, seconds);
        _netOctets = octets;
        _netAt = now;
    }

    private void BuildCells()
    {
        _cells.Clear();
        _row.Children.Clear();
        // PixelPerch's dock layout (layout.rs): fixed-width buttons - Start, Search and each app are 36 DIP - then the
        // divider, then the tail: tray icons, language, network, speaker, quick settings, battery, clock and the
        // show-desktop strip. The buttons keep their width at every thickness; the thickness only makes the row taller.
        double cell = DockMetrics.ButtonWidth;
        double quickWidth = DockMetrics.TailWidth;
        bool showClock = _settings.DockShowClock, showQuick = _settings.DockShowQuick, showBattery = BatteryCellShown,
            showSound = SoundCellShown, showLang = LangCellShown, showNet = NetCellShown, showDesktop = DesktopCellShown;
        bool showTray = _settings.DockShowTray && _trayIcons.Count > 0;
        int statusCells = (showLang ? 1 : 0) + (showNet ? 1 : 0) + (showSound ? 1 : 0) + (showQuick ? 1 : 0)
            + (showBattery ? 1 : 0) + (showClock ? 1 : 0) + (showDesktop ? 1 : 0);
        bool tail = showTray || statusCells > 0;
        double netWidth = _netSpeed ? DockMetrics.TailWidth + DockMetrics.SpeedWidth : DockMetrics.TailWidth;
        int shrinkable = _items.Count + (_settings.DockShowStart ? 1 : 0) + (_settings.DockShowSearch ? 1 : 0);
        var widths = new List<double>();
        for (int i = 0; i < shrinkable; i++) widths.Add(cell);
        if (tail) widths.Add(DockMetrics.DividerWidth);
        widths.AddRange(Enumerable.Repeat(quickWidth, showTray ? _trayIcons.Count : 0));
        if (showLang) widths.Add(DockMetrics.LangWidth);
        if (showNet) widths.Add(netWidth);
        if (showSound) widths.Add(DockMetrics.TailWidth);
        if (showQuick) widths.Add(quickWidth);
        if (showBattery) widths.Add(DockMetrics.BatteryWidth);
        if (showClock) widths.Add(DockMetrics.ClockWidth);
        if (showDesktop) widths.Add(DockMetrics.DesktopWidth);
        double natural = DockModel.Width(widths);
        // More applications than the display is wide: the buttons narrow (to a floor) rather than the dock running off
        // both edges; the icons stay their size, as on PixelPerch's narrow cells.
        double room = _boundsPx.Width > 0 ? _boundsPx.Width / _scale - 16 : natural;
        if (natural > room && shrinkable > 0)
            cell = Math.Max(24, cell - (natural - room) / shrinkable);

        if (_settings.DockShowStart) AddCell(StartCell(cell));
        if (_settings.DockShowSearch) AddCell(GlyphCell("search", cell, '\uE721', DockMetrics.SearchIconSize, Loc.T("搜索", "Search")));
        foreach (var item in _items) AddCell(AppCell(item, cell));
        // The divider is between the applications and the tail, as in PixelPerch (after the apps, before the tray).
        if (tail) AddCell(RuleCell());
        if (showTray) foreach (var tray in _trayIcons) AddCell(TrayCell(tray, quickWidth));
        if (showLang) AddCell(LangCell(DockMetrics.LangWidth));
        if (showNet) AddCell(NetCell(netWidth));
        if (showSound) AddCell(SoundCell(DockMetrics.TailWidth));
        if (showQuick) AddCell(GlyphCell("quick", quickWidth, '\uE9E9', DockMetrics.StatusIconSize, Loc.T("快速设置", "Quick settings")));
        if (showBattery) AddCell(BatteryCell(DockMetrics.BatteryWidth));
        if (showClock) AddCell(ClockCell(DockMetrics.ClockWidth));
        if (showDesktop) AddCell(DesktopCell(DockMetrics.DesktopWidth));

        double previousWidth = _widthDip;
        _widthDip = DockModel.Width(_cells.Select(c => c.Width));
        _heightDip = Thickness + Gap + ShadowRoom;
        // The dock is only as long as its cells: when that changes it springs to the new length, staying centred
        // (PixelPerch bar.rs: spring_to). The first layout and a DPI move land at once.
        bool spring = _widthReady && Animate && IsVisible && Math.Abs(previousWidth - _widthDip) > 0.5;
        _widthReady = true;
        Height = _heightDip;
        Width = _widthDip;
        if (spring)
            BeginAnimation(WidthProperty, new DoubleAnimation(previousWidth, _widthDip, TimeSpan.FromMilliseconds(Soft.Short))
            {
                EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop
            });
        UpdateGlassRegion();
        UpdateStates();
    }

    private void AddCell(Cell cell)
    {
        _cells.Add(cell);
        _row.Children.Add(cell.Host);
    }

    // The cell's frame: the hover/foreground highlight, the content (scaled by magnification), and the running
    // indicator inside the bottom gap. The host is the full thickness tall so the whole strip answers the pointer.
    private Cell Frame(string kind, double width, UIElement content, string name)
    {
        // A nearly transparent background, so the whole cell answers the pointer and not only the icon in it.
        var cell = new Cell
        {
            Kind = kind, Width = width,
            Host = new Border { Width = width, Height = Thickness, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) }
        };
        // PixelPerch's highlight (highlight_rect / wide_highlight): a 28 DIP square with 7 DIP corners around an
        // app's icon (narrower on a narrow cell), nearly the cell's length for a status button, and 34 DIP high
        // for the clock and the language so both of their lines sit inside it.
        bool square = kind is "app" or "start" or "search";
        double backHeight = kind is "clock" or "lang" ? DockMetrics.TwoLineHighlight : DockMetrics.HighlightSize;
        backHeight = Math.Min(backHeight, Math.Max(0, Thickness - 2 * 3));
        double backWidth = square ? Math.Min(backHeight, Math.Max(0, width - 4)) : Math.Max(0, width - 6);
        cell.Back = new Border
        {
            Width = backWidth, Height = backHeight,
            CornerRadius = new CornerRadius(PanelTheme.Corner(DockMetrics.HighlightRadius)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, IsHitTestVisible = false,
            RenderTransform = cell.BackScale, RenderTransformOrigin = new Point(0.5, 0.5)
        };
        // The accent flash behind an application as it comes up (PixelPerch's FLASH_ALPHA), faded out after a click.
        cell.Flash = new Border
        {
            Width = backWidth, Height = backHeight,
            CornerRadius = new CornerRadius(PanelTheme.Corner(DockMetrics.HighlightRadius)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0, IsHitTestVisible = false
        };
        cell.Flash.SetResourceReference(Border.BackgroundProperty, "PanelAccent");
        var holder = new Grid
        {
            Width = width, Height = Thickness, RenderTransform = cell.IconScale,
            RenderTransformOrigin = new Point(0.5, 0.5), IsHitTestVisible = false
        };
        holder.Children.Add(content);
        // The running pill: 3 DIP thick, 6 DIP long (16 for the app in front), sitting midway between the highlight
        // and the cell's bottom edge as PixelPerch's pill_rect puts it.
        cell.Indicator = new Border
        {
            Width = DockMetrics.IndicatorWidth, Height = DockMetrics.IndicatorHeight,
            CornerRadius = new CornerRadius(DockMetrics.IndicatorHeight / 2),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, Math.Max(0, DockMetrics.PillInset(Thickness, width))),
            Visibility = Visibility.Hidden, IsHitTestVisible = false
        };
        // The notice badge: a red #E5394B pill, 13 DIP high with 9 DIP bold white count, its right edge 5 DIP past
        // the icon's right and its top 5 DIP above the icon's top (PixelPerch's badge_rect).
        cell.BadgeText = new TextBlock
        {
            FontSize = DockMetrics.BadgeTextSize, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        double badgeTop = Math.Max(0, (Thickness - DockMetrics.IconSize) / 2 - 5);
        double badgeRight = Math.Max(0, width - ((width - DockMetrics.IconSize) / 2 + DockMetrics.IconSize + 5));
        cell.Badge = new Border
        {
            MinWidth = DockMetrics.BadgeHeight, Height = DockMetrics.BadgeHeight, Padding = new Thickness(3, 0, 3, 0),
            CornerRadius = new CornerRadius(DockMetrics.BadgeHeight / 2), Background = Frozen(0xE5, 0x39, 0x4B),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, badgeTop, badgeRight, 0), Visibility = Visibility.Hidden, IsHitTestVisible = false,
            RenderTransform = cell.BadgeShift, Child = cell.BadgeText
        };
        var grid = new Grid();
        grid.Children.Add(cell.Back);
        grid.Children.Add(cell.Flash);
        grid.Children.Add(holder);
        grid.Children.Add(cell.Indicator);
        grid.Children.Add(cell.Badge);
        cell.Host.Child = grid;
        cell.Host.RenderTransform = cell.Shift;
        cell.Host.ToolTip = name;
        AutomationProperties.SetName(cell.Host, name);
        cell.Host.MouseEnter += (_, _) => { cell.Hover = true; PaintBack(cell); PeekOn(cell); };
        cell.Host.MouseLeave += (_, _) => { cell.Hover = false; PaintBack(cell); if (_peekCell == cell) { _peekCell = null; _peekTicks = 0; _peek.Hide(); } };
        cell.Host.PreviewMouseLeftButtonDown += (_, e) => Press(cell, e);
        cell.Host.MouseMove += (_, e) => Drag(cell, e);
        cell.Host.MouseLeftButtonUp += (_, e) => Release(cell, e);
        cell.Host.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) MiddleClick(cell); };
        cell.Host.MouseRightButtonUp += (_, e) => { CellMenu(cell); e.Handled = true; };
        return cell;
    }

    private Cell AppCell(DockItem item, double cell)
    {
        string name = DockWindows.NameFor(item);
        UIElement content;
        double icon = DockMetrics.IconSize;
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
        // Files dropped on the cell open with the application (drop.rs); dropping on the empty strip pins a program.
        made.Host.AllowDrop = true;
        made.Host.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        made.Host.Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) OpenWith(made, files); e.Handled = true; };
        return made;
    }

    // Reads the tray at most every ~4 s; true when the icons changed.
    private bool ConsumeTrayRead()
    {
        if (!_settings.DockShowTray)
        {
            if (_trayIcons.Count == 0) return false;
            _trayIcons = []; _trayKey = ""; return true;
        }
        if (++_trayTick % 5 != 0 && _trayIcons.Count > 0) return false;
        var icons = TrayIcons.Read();
        string keys = string.Join("|", icons.Select(icon => $"{icon.Source}:{icon.Uid}"));
        if (keys == _trayKey) return false;
        _trayIcons = icons;
        _trayKey = keys;
        return true;
    }

    private Cell TrayCell(TrayIcons.Icon tray, double width)
    {
        UIElement content;
        if (tray.Image is { } image)
            content = new Image
            {
                Source = image, Width = DockMetrics.TrayIconSize, Height = DockMetrics.TrayIconSize,
                Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        else
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "PanelTertiary");
            content = dot;
        }
        RenderOptions.SetBitmapScalingMode(content, BitmapScalingMode.HighQuality);
        var made = Frame("tray", width, content, tray.Tip.Length > 0 ? tray.Tip : Loc.T("托盘图标", "Tray icon"));
        made.Tray = tray;
        made.Host.ToolTip = tray.Tip.Length > 0 ? tray.Tip : null;
        return made;
    }

    // The dock's applications in dock order (pinned first, then running), for Win+1…9.
    public IReadOnlyList<NumKeys.DockLaunchable> OrderedApps() =>
        [.. _items.Select(item => new NumKeys.DockLaunchable(
            item.Target.Length > 0 ? item.Target : DockModel.PinTargetFor(item),
            item.IsRunning, item.IsForeground, [.. item.Windows.Select(window => window.Handle)]))];

    // Windows' shell panel (Start, Search, the quick settings), lifted just above the dock once it comes to the
    // front, the way PixelPerch's keep_search_clear moves Search clear. Nothing to do while the taskbar shows:
    // Windows then places its panels beside the taskbar as usual.
    private void LiftShellPanel(string className, string? exeName)
    {
        if (!SystemTaskbar.IsHidden) return;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        int tries = 0;
        timer.Tick += (_, _) =>
        {
            if (++tries > 25) { timer.Stop(); return; }
            var front = DockWindows.ForegroundWindow();
            if (front == IntPtr.Zero || !DockWindows.PanelInFront(className, exeName)) return;
            timer.Stop();
            try
            {
                if (PresentationSource.FromVisual(this) is not { } source || source.CompositionTarget is not { } target) return;
                double scale = target.TransformToDevice.M11 > 0 ? target.TransformToDevice.M11 : 1;
                if (!DockWindows.PanelRect(front, out var panel)) return;
                double panelWidth = (panel.Right - panel.Left) / scale, panelHeight = (panel.Bottom - panel.Top) / scale;
                var origin = PointToScreen(new Point(0, 0));
                double dockTopPx = origin.Y + ShadowRoom * scale;
                double dockCenterPx = origin.X + ActualWidth * scale / 2;
                int x = (int)Math.Max(4, dockCenterPx - panelWidth * scale / 2);
                int y = (int)Math.Max(4, dockTopPx - panelHeight * scale - 8 * scale);
                DockWindows.MoveWindow(front, x, y);
            }
            // A panel that cannot be measured or moved stays where Windows put it.
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
        };
        timer.Start();
    }

    // The taskbar Windows flashes back when a shell panel opens over it goes away again shortly after; the Keeper
    // hook hides it, this hides it sooner.
    private void RehideSoon()
    {
        if (!SystemTaskbar.IsHidden) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => { timer.Stop(); if (SystemTaskbar.IsHidden) SystemTaskbar.Rehide(); };
        timer.Start();
    }

    // The pointer rests on an app cell: after a short pause, its windows are previewed beside the cell (peek.rs).
    private void PeekOn(Cell cell)
    {
        if (cell.Kind != "app" || cell.Item?.IsRunning != true) { _peekCell = null; return; }
        _peekCell = cell;
        _peekTicks = 0;
    }

    // Runs on the dock's own 50 ms tick: shows the previews once the pointer has rested long enough.
    private void PeekTick()
    {
        if (_peekCell is not { } cell || cell.Item is null) return;
        if (++_peekTicks < 16) return; // ~800 ms of rest.
        _peekCell = null;
        _peekTicks = 0;
        // The cell's bounds on screen, in device pixels: the window's own position plus the cell's offset.
        try
        {
            if (PresentationSource.FromVisual(this) is not { } source || source.CompositionTarget is not { } target) return;
            var point = cell.Host.PointToScreen(new Point(0, 0));
            double scale = target.TransformToDevice.M11 > 0 ? target.TransformToDevice.M11 : 1;
            _peek.Show(cell.Item, new Rect(point.X, point.Y, cell.Host.ActualWidth * scale, cell.Host.ActualHeight * scale));
        }
        // A preview that cannot be laid out is skipped rather than breaking the dock's timer.
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
    }

    // Files dropped on an application's cell open with it (an executable's own command line); a program or shortcut
    // dropped beside the applications is pinned. A running application whose cell was hovered first comes forward.
    private void OpenWith(Cell cell, string[] files)
    {
        if (cell.Item is not { } item) return;
        string target = item.Target.Length > 0 ? item.Target : DockModel.PinTargetFor(item);
        if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var start = new ProcessStartInfo(target)
                {
                    UseShellExecute = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(target) is { Length: > 0 } folder ? folder : ""
                };
                foreach (var file in files) start.ArgumentList.Add(file);
                Process.Start(start);
                _forceRefresh = true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        else DockWindows.Launch(target);
    }

    // The Start button: PixelPerch's four coloured panes (windows_logo) - a 16 DIP square of four 7.25 DIP panes
    // with a 1.5 DIP gap and 1.5 DIP corners, in the theme's accent (StartLogo::Accent). Drawn rather than taken
    // from an icon font, so it follows the theme.
    private Cell StartCell(double cell)
    {
        double pane = (DockMetrics.LogoSize - DockMetrics.LogoGap) / 2;
        var logo = new Grid
        {
            Width = DockMetrics.LogoSize, Height = DockMetrics.LogoSize,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < 4; i++)
        {
            var square = new Border
            {
                Width = pane, Height = pane, CornerRadius = new CornerRadius(DockMetrics.LogoRadius),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(i % 2 * (pane + DockMetrics.LogoGap), i / 2 * (pane + DockMetrics.LogoGap), 0, 0)
            };
            square.SetResourceReference(Border.BackgroundProperty, "PanelAccent");
            logo.Children.Add(square);
        }
        return Frame("start", cell, logo, Loc.T("开始", "Start"));
    }

    // A Segoe Fluent Icons glyph (search, quick settings, the status buttons): the same characters PixelPerch
    // draws at the same sizes (GLYPH_SEARCH, GLYPH_QUICK, GLYPH_SOUND, GLYPH_WIFI, GLYPH_WIRED, ...).
    private static TextBlock FluentGlyph(char glyph, double size, string brushKey = "PanelPrimary")
    {
        var text = new TextBlock
        {
            Text = glyph.ToString(), FontFamily = FluentIcons, FontSize = size,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return text;
    }

    private Cell GlyphCell(string kind, double cell, char glyph, double size, string name) =>
        Frame(kind, cell, FluentGlyph(glyph, size), name);

    // ---- The status buttons (PixelPerch's bar: language, network, sound, quick settings, battery, clock, desktop) ----

    // The keyboard language: the language's three letters over its region's two ("ENG" over "US"), both lines 12 DIP
    // on a 16 DIP line like PixelPerch's (the secondary colour for the region); just the one line when there is no
    // region. Clicking lists the installed layouts and switches to the chosen one.
    private Cell LangCell(double width)
    {
        var top = new TextBlock
        {
            FontSize = DockMetrics.ClockTextSize, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
        };
        top.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
        var bottom = new TextBlock
        {
            FontSize = DockMetrics.ClockTextSize, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
        };
        bottom.SetResourceReference(TextBlock.ForegroundProperty, "PanelSecondary");
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(top);
        stack.Children.Add(bottom);
        var made = Frame("lang", width, stack, Loc.T("键盘语言", "Keyboard language"));
        made.LangTop = top;
        made.LangBottom = bottom;
        return made;
    }

    // The network: the Wi-Fi dome (E701), a wired screen (E839) or the dome in the secondary colour when offline,
    // and when the speed readout is on the two rates beside it, 11 DIP, the uplink in the secondary colour.
    // Clicking toggles the readout.
    private Cell NetCell(double width)
    {
        var glyph = FluentGlyph('\uE701', DockMetrics.StatusIconSize);
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(glyph);
        var made = Frame("net", width, stack, Loc.T("网络", "Network"));
        made.Glyph = glyph;
        if (_netSpeed)
        {
            var down = new TextBlock { FontSize = DockMetrics.SpeedTextSize, HorizontalAlignment = HorizontalAlignment.Left };
            var up = new TextBlock { FontSize = DockMetrics.SpeedTextSize, HorizontalAlignment = HorizontalAlignment.Left };
            down.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
            up.SetResourceReference(TextBlock.ForegroundProperty, "PanelSecondary");
            var lines = new StackPanel { Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(down);
            lines.Children.Add(up);
            stack.Children.Add(lines);
            made.SpeedDown = down;
            made.SpeedUp = up;
        }
        return made;
    }

    // The speaker: Segoe Fluent Icons' four wave steps (E992..E995) or the muted glyph (E74F), 15 DIP like
    // PixelPerch's. A click opens Windows' quick settings (where the volume slider is); a wheel notch over it
    // turns the volume.
    private Cell SoundCell(double width)
    {
        var glyph = FluentGlyph('\uE992', DockMetrics.StatusIconSize);
        var made = Frame("sound", width, glyph, Loc.T("音量", "Volume"));
        made.Glyph = glyph;
        made.Host.MouseWheel += (_, e) => { WheelVolume(e.Delta); e.Handled = true; };
        return made;
    }

    // The battery: Segoe Fluent Icons' battery steps, 16 DIP, green while charging, with its percentage (12 DIP)
    // 3 DIP to the right. Shown only on a machine that has a battery.
    private Cell BatteryCell(double width)
    {
        var glyph = FluentGlyph('\uE83F', DockMetrics.BatteryIconSize);
        var percent = new TextBlock
        {
            FontSize = DockMetrics.ClockTextSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0)
        };
        percent.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
        var stack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(glyph);
        stack.Children.Add(percent);
        var made = Frame("battery", width, stack, Loc.T("电池", "Battery"));
        made.Glyph = glyph;
        made.StatusText = percent;
        return made;
    }

    // The thin strip at the very end of the dock: a 2 DIP wide line, 30% of the dock's height, faint as
    // PixelPerch's desktop_mark. Clicking it shows the desktop (Win+D).
    private Cell DesktopCell(double width)
    {
        var line = new Border
        {
            Width = 2, Height = Math.Max(2, Math.Round(Thickness * 0.3)), CornerRadius = new CornerRadius(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        line.SetResourceReference(Border.BackgroundProperty, "PanelTrack");
        return Frame("desktop", width, line, Loc.T("显示桌面", "Show desktop"));
    }

    // Repaints a status glyph when its reading changed: the key is "sound:waves:muted" or "net:online:wifi". The
    // characters are PixelPerch's: GLYPH_SOUND E992..E995 (or E74F muted), GLYPH_WIFI E701 with the secondary
    // colour while offline and GLYPH_WIRED E839 for a wired connection.
    private static void PaintGlyph(Cell cell, string key)
    {
        if (cell.Glyph is null || cell.GlyphKey == key) return;
        cell.GlyphKey = key;
        var parts = key.Split(':');
        switch (parts[0])
        {
            case "sound":
                int waves = int.Parse(parts[1]);
                bool muted = parts[2] == "True";
                cell.Glyph.Text = (muted ? '\uE74F' : (char)(0xE992 + Math.Clamp(waves, 0, 3))).ToString();
                cell.Glyph.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
                break;
            case "net":
                bool online = parts[1] == "True", wifi = parts[2] == "True";
                cell.Glyph.Text = (online && !wifi ? '\uE839' : '\uE701').ToString();
                cell.Glyph.SetResourceReference(TextBlock.ForegroundProperty, online ? "PanelPrimary" : "PanelSecondary");
                break;
        }
    }

    // The status cells as their readings now are: the battery's fill and percentage, the speaker's waves, the
    // language's letters, the network's glyph and rates, and their tooltips.
    private void UpdateStatusCells()
    {
        foreach (var cell in _cells)
        {
            switch (cell.Kind)
            {
                case "battery" when cell.StatusText is not null:
                    cell.StatusText.Text = _battery.Percent + "%";
                    if (cell.Glyph is not null)
                    {
                        cell.Glyph.Text = DockMetrics.BatteryGlyph(_battery.Percent, _battery.Charging).ToString();
                        if (_battery.Charging) cell.Glyph.Foreground = ChargingBrush;
                        else cell.Glyph.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
                    }
                    cell.Host.ToolTip = _battery.Charging
                        ? Loc.T($"电池 {_battery.Percent}%，正在充电", $"Battery {_battery.Percent}%, charging")
                        : Loc.T($"电池 {_battery.Percent}%", $"Battery {_battery.Percent}%");
                    break;
                case "sound":
                    PaintGlyph(cell, $"sound:{DockStatusModel.Waves(_sound.Level, _sound.Muted)}:{_sound.Muted}");
                    string level = _sound.Muted ? Loc.T("静音", "Muted") : Math.Round(_sound.Level * 100) + "%";
                    cell.Host.ToolTip = Loc.T($"音量 {level} · 滚轮调节", $"Volume {level} · wheel to adjust");
                    break;
                case "lang" when cell.LangTop is not null && cell.LangBottom is not null:
                    if (cell.LangTop.Text != _langTop) cell.LangTop.Text = _langTop;
                    if (cell.LangBottom.Text != _langBottom) cell.LangBottom.Text = _langBottom;
                    // No region (a layout that names none): just the one line, centred, as PixelPerch's language().
                    cell.LangBottom.Visibility = _langBottom.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    cell.Host.ToolTip = Loc.T("键盘语言 · 点击切换", "Keyboard language · click to switch");
                    break;
                case "net" when cell.Glyph is not null:
                    PaintGlyph(cell, $"net:{_net.Online}:{_net.Wifi}");
                    cell.Host.ToolTip = _netSpeed
                        ? NetName() + "  " + DockStatusModel.SpeedTip(_netDownRate, _netUpRate) + Loc.T(" · 点击收起网速", " · click to hide speed")
                        : NetName() + Loc.T(" · 点击显示网速", " · click to show speed");
                    break;
            }
        }
        UpdateNetSpeed();
    }

    private string NetName() => _net.Wifi ? Loc.T("Wi-Fi", "Wi-Fi") : _net.Online ? Loc.T("有线网络", "Wired network") : Loc.T("未连接网络", "Not connected");

    // The speed readout's two lines beside the network glyph; nothing when it is off.
    private void UpdateNetSpeed()
    {
        var net = _cells.FirstOrDefault(cell => cell.Kind == "net");
        if (net?.SpeedDown is null || net.SpeedUp is null) return;
        var (down, up) = DockStatusModel.SpeedLines(_netDownRate, _netUpRate);
        if (net.SpeedDown.Text != down) net.SpeedDown.Text = down;
        if (net.SpeedUp.Text != up) net.SpeedUp.Text = up;
        net.Host.ToolTip = NetName() + "  " + DockStatusModel.SpeedTip(_netDownRate, _netUpRate) + Loc.T(" · 点击收起网速", " · click to hide speed");
    }

    // One wheel notch over the speaker (or anywhere over the dock with DockWheelVolume): the volume turns.
    private void WheelVolume(int delta)
    {
        var sound = DockStatus.TurnVolume(delta);
        if (!sound.Present) return;
        _sound = sound;
        UpdateStatusCells();
    }

    // Time over date, both 12 DIP, the date in the secondary colour, centred in their 74 DIP cell. In Windows' own
    // short time and short date formats for the user's locale, as PixelPerch's clock_text asks Windows for.
    private Cell ClockCell(double width)
    {
        var time = new TextBlock
        {
            FontSize = DockMetrics.ClockTextSize, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
        var date = new TextBlock
        {
            FontSize = DockMetrics.ClockTextSize, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
        };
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

    // The thin line between the applications and the tail: a 1 DIP line, 40% of the dock's height, faint as
    // PixelPerch's divider (area 0x50 of the secondary colour on a 13 DIP slot).
    private Cell RuleCell()
    {
        var line = new Border { Width = 1, Height = Math.Max(2, Math.Round(Thickness * 0.4)), CornerRadius = new CornerRadius(0.5) };
        line.SetResourceReference(Border.BackgroundProperty, "PanelTrack");
        var cell = new Cell { Kind = "rule", Width = DockMetrics.DividerWidth, Host = new Border { Width = DockMetrics.DividerWidth, Height = Thickness, Child = line } };
        cell.Host.IsHitTestVisible = false;
        return cell;
    }

    // The cells as the items now are: which application each holds, its indicator and fill, its badge, and its
    // tooltip. An application that is in front has seen its notices.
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
            if (foreground) DockBadges.Saw(AppKeys(cell.Item));
            string? badge = DockBadges.Label(DockBadges.Count(cell.Item.AppId, cell.Item.ExePath));
            cell.BadgeText!.Text = badge ?? "";
            cell.Badge.Visibility = badge is null ? Visibility.Hidden : Visibility.Visible;
            string name = DockWindows.NameFor(cell.Item);
            cell.Host.ToolTip = cell.Item.Windows.Count > 1
                ? Loc.T($"{name} · {cell.Item.Windows.Count} 个窗口", $"{name} · {cell.Item.Windows.Count} windows")
                : name;
            AutomationProperties.SetName(cell.Host, name);
            PaintBack(cell);
        }
        UpdateStatusCells();
    }

    // The keys a notice counts an application by: its AppUserModelID and its executable, lower-cased.
    private static IEnumerable<string> AppKeys(DockItem item)
    {
        if (item.AppId.Length > 0) yield return item.AppId.ToLowerInvariant();
        if (item.ExePath.Length > 0) yield return item.ExePath.ToLowerInvariant();
    }

    private void PaintBack(Cell cell)
    {
        // Icons-only: the app in front keeps only its accent pill (no resting highlight panel behind the icon).
        if (cell.Item?.IsForeground == true && !_iconOnly) cell.Back.SetResourceReference(Border.BackgroundProperty, "PanelFillSelected");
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
        clock.ClockTime.Text = now.ToString("t", CultureInfo.CurrentCulture);
        clock.ClockDate.Text = now.ToString("d", CultureInfo.CurrentCulture);
        clock.Host.ToolTip = now.ToString("D", CultureInfo.CurrentCulture);
    }

    // Centred on the bottom of the primary display, in device pixels first when the window's DPI is not the
    // display's yet, as MainWindow.Place does: WPF turns Left and Top into pixels with the DPI the window has now.
    private void Place()
    {
        if (_boundsPx.Width <= 0) (_boundsPx, _, _scale) = WindowsHost.PrimaryScreen();
        double swell = _acrylic && _swellOn ? DockMetrics.LensSwell : 0;
        double heightDip = _acrylic ? Thickness + swell : _heightDip;
        Height = heightDip;
        double widthNow = ActualWidth > 0 ? ActualWidth : _widthDip;
        double leftPx = _boundsPx.Left + (_boundsPx.Width - widthNow * _scale) / 2;
        // In acrylic mode the window is the glass only (floating Gap above the bottom edge); otherwise it also holds
        // the shadow's room above the glass and the gap below it.
        double topPx = _acrylic
            ? _boundsPx.Bottom - (Gap + heightDip) * _scale
            : _boundsPx.Bottom - _heightDip * _scale;
        if (PresentationSource.FromVisual(this) is not null
            && VisualTreeHelper.GetDpi(this).DpiScaleX is var dpi && dpi != _scale)
            WindowsHost.MoveTo(this, (int)Math.Round(leftPx), (int)Math.Round(topPx));
        double current = PresentationSource.FromVisual(this) is null ? _scale : VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (!(current > 0)) current = _scale;
        _topBase = _acrylic
            ? (_boundsPx.Bottom - (Gap + Thickness) * _scale) / current
            : (_boundsPx.Bottom - _heightDip * _scale) / current;
        Left = leftPx / current;
        Top = _acrylic ? _topBase - swell + (_tucked ? TuckedY : 0) : _topBase;
        UpdateAppBar();
        UpdateGlassRegion();
    }

    // Keeps the dock centred under its cells while its width springs from one length to the next.
    private void Recenter()
    {
        if (_disposed || _boundsPx.Width <= 0 || PresentationSource.FromVisual(this) is null) return;
        double current = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (!(current > 0)) current = _scale;
        double widthNow = ActualWidth > 0 ? ActualWidth : _widthDip;
        Left = (_boundsPx.Left + (_boundsPx.Width - widthNow * _scale) / 2) / current;
    }

    // Holds the dock's strip in the work area only while the dock keeps its room (auto-hide off and not tucked), as
    // PixelPerch's keep_space does; otherwise the strip is given back.
    private void UpdateAppBar()
    {
        var hwnd = _disposed ? IntPtr.Zero : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible || _boundsPx.Width <= 0)
        {
            _appBar.Update(IntPtr.Zero, default, null);
            return;
        }
        var monitor = new PxRect((int)Math.Round(_boundsPx.Left), (int)Math.Round(_boundsPx.Top),
            (int)Math.Round(_boundsPx.Right), (int)Math.Round(_boundsPx.Bottom));
        bool holds = _settings.DockEnabled && _settings.DockAutoHide == DockAutoHide.Off && !_tucked;
        PxRect? strip = holds ? DockWorkArea.Strip(monitor, Thickness, Gap, _scale) : null;
        _appBar.Update(hwnd, monitor, strip);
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
            // The highlight and the badge follow the grown icon (PixelPerch bar.rs show_hover): the highlight scales
            // part of the way with it, and the badge rides the icon's top right corner outward.
            double back = 1 + (scale - 1) * 0.7;
            Soft.Glide(cell.BackScale, ScaleTransform.ScaleXProperty, back, Animate, 90, 0.005);
            Soft.Glide(cell.BackScale, ScaleTransform.ScaleYProperty, back, Animate, 90, 0.005);
            double ride = (scale - 1) * DockMetrics.IconSize / 2;
            Soft.Glide(cell.BadgeShift, TranslateTransform.XProperty, ride, Animate, 90, 0.005);
            Soft.Glide(cell.BadgeShift, TranslateTransform.YProperty, -ride, Animate, 90, 0.005);
        }
        SetSwell(_settings.DockMagnify && _cells.Any(cell => cell.Hover && cell.Kind is "app" or "start" or "search"));
    }

    private void ResetMagnify()
    {
        foreach (var cell in _cells)
        {
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleXProperty, 1, Animate, Soft.Quick);
            Soft.Glide(cell.IconScale, ScaleTransform.ScaleYProperty, 1, Animate, Soft.Quick);
            Soft.Glide(cell.BackScale, ScaleTransform.ScaleXProperty, 1, Animate, Soft.Quick);
            Soft.Glide(cell.BackScale, ScaleTransform.ScaleYProperty, 1, Animate, Soft.Quick);
            Soft.Glide(cell.BadgeShift, TranslateTransform.XProperty, 0, Animate, Soft.Quick);
            Soft.Glide(cell.BadgeShift, TranslateTransform.YProperty, 0, Animate, Soft.Quick);
        }
        SetSwell(false);
    }

    // The glass swells upward while an icon is grown, into the room kept for its shadow, so the window itself stays
    // put; the row rises half as much to stay centred in the thicker glass (PixelPerch lens.rs SWELL = 10 DIP).
    private void SetSwell(bool on)
    {
        if (_iconOnly || on == _swellOn) return;
        _swellOn = on;
        double swell = on ? Math.Min(DockMetrics.LensSwell, ShadowRoom) : 0;
        if (_acrylic)
        {
            // The compositor's acrylic fills the window, so the glass swells by growing the window upward: its
            // bottom edge (the dock's bottom gap above the screen edge) stays where it is.
            double toHeight = Thickness + swell, toTop = _topBase - swell + (_tucked ? TuckedY : 0);
            if (_disposed || PresentationSource.FromVisual(this) is null)
            {
                Height = toHeight; Top = toTop;
                return;
            }
            double fromHeight = ActualHeight > 0 ? ActualHeight : Height, fromTop = Top;
            BeginAnimation(HeightProperty, null); BeginAnimation(TopProperty, null);
            Height = toHeight; Top = toTop;
            if (!Animate) return;
            var duration = TimeSpan.FromMilliseconds(Soft.Hover);
            BeginAnimation(HeightProperty, new DoubleAnimation(fromHeight, toHeight, duration) { EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop });
            BeginAnimation(TopProperty, new DoubleAnimation(fromTop, toTop, duration) { EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop });
            return;
        }
        GlideMargin(_surface, new Thickness(0, ShadowRoom - swell, 0, Gap), Soft.Hover);
        GlideMargin(_row, new Thickness(0, ShadowRoom - swell / 2, 0, Gap + swell / 2), Soft.Hover);
    }

    private void GlideMargin(FrameworkElement element, Thickness to, int milliseconds)
    {
        var from = element.Margin;
        element.BeginAnimation(FrameworkElement.MarginProperty, null);
        element.Margin = to;
        if (!Animate || from == to) return;
        element.BeginAnimation(FrameworkElement.MarginProperty, new ThicknessAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop
        });
    }

    // A click on an application: its highlight flashes in the accent and fades (PixelPerch's flashing task).
    private void Flash(Cell cell)
    {
        if (!Animate || cell.Flash is null) return;
        cell.Flash.BeginAnimation(OpacityProperty, new DoubleAnimation(MaxFlash, 0, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = Soft.Out, FillBehavior = FillBehavior.Stop
        });
    }

    private const double MaxFlash = DockMetrics.FlashAlpha / 255.0;

    private void Press(Cell cell, MouseButtonEventArgs e)
    {
        _pressCell = cell;
        _dragging = false;
        // Search is a toggle: a press while its panel is in front closes it again when the button is released
        // (winwatch::search_is_open / close_search).
        _searchWasOpen = cell.Kind == "search" && DockWindows.PanelInFront("", "searchhost.exe");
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
            // Start, Search and the quick settings open Windows' own panels; while the taskbar is hidden those come
            // up where the taskbar was and can cover the dock, so each is lifted just above the dock once it shows,
            // and the taskbar Windows may flash back is tucked away again shortly after (RehideSoon).
            case "start": DockWindows.OpenStart(); LiftShellPanel("", "startmenuexperiencehost.exe"); RehideSoon(); return;
            case "search":
                if (_searchWasOpen && DockWindows.PanelInFront("", "searchhost.exe")) DockWindows.Escape();
                else { DockWindows.OpenSearch(); LiftShellPanel("", "searchhost.exe"); RehideSoon(); }
                return;
            case "clock": DockWindows.OpenCalendar(); RehideSoon(); return;
            case "quick": DockWindows.OpenQuickSettings(); LiftShellPanel("ControlCenterWindow", null); RehideSoon(); return;
            // The battery and the speaker have no panel of the dock's own: a click opens Windows' quick settings
            // where its battery and volume live (PixelPerch's quick::toggle does the same).
            case "battery":
            case "sound": DockWindows.OpenQuickSettings(); LiftShellPanel("ControlCenterWindow", null); RehideSoon(); return;
            // The network button toggles the speed readout; the cell is wider with it, so the row is rebuilt.
            case "net":
                _netSpeed = !_netSpeed;
                _netAt = default;
                _netDownRate = _netUpRate = 0;
                Refresh(force: true);
                return;
            case "lang": LangMenu(cell); return;
            case "desktop": DockWindows.ShowDesktop(); return;
            case "tray" when cell.Tray is { } tray: TrayIcons.LeftClick(tray); return;
            case "app" when cell.Item is { } item: ActivateItem(cell, item); return;
        }
    }

    // A click on an application: launch it when it is not running, bring its window forward, minimize it when it
    // is already in front, and offer its windows to choose from when there are several.
    private void ActivateItem(Cell cell, DockItem item)
    {
        if (!item.IsRunning) { Flash(cell); Launch(item); return; }
        if (item.Windows.Count == 1)
        {
            Flash(cell);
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
        if (cell.Kind == "tray")
        {
            if (cell.Tray is { } tray) TrayIcons.RightClick(tray);
            return;
        }
        // Right-clicking Start opens Windows' Quick Link menu (Win+X), as PixelPerch's dock does.
        if (cell.Kind == "start") { DockWindows.OpenQuickLinkMenu(); return; }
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
            // The "End task" Windows' own taskbar menu offers (PixelPerch's EndTask): the process is ended outright.
            menu.Items.Add(Entry(Loc.T("结束任务", "End task"), () =>
            {
                DockWindows.EndTask(first.Handle);
                _forceRefresh = true;
            }));
        }
        AddJumpList(menu, item);
        menu.IsOpen = true;
    }

    // The application's recent and frequent destinations, as Windows' own jump list shows them (DockJumpList):
    // each section behind a separator with a heading that cannot be clicked.
    private void AddJumpList(ContextMenu menu, DockItem item)
    {
        IReadOnlyList<DockJumpList.Section> sections;
        try { sections = DockJumpList.For(item); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException) { return; }
        int iconPixels = (int)Math.Round(16 * Math.Max(1, _scale) * 2);
        foreach (var section in sections)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = Loc.T(SectionTitle(section.Title, chinese: true), SectionTitle(section.Title, chinese: false)),
                IsEnabled = false, FontWeight = FontWeights.SemiBold
            });
            foreach (var destination in section.Entries)
            {
                // A single underscore is an access-key mark in a menu header; the name's own underscores are doubled.
                var entry = new MenuItem { Header = destination.Label.Replace("_", "__") };
                string iconPath = destination.IconLocation.Length > 0 ? destination.IconLocation : destination.FilePath;
                ImageSource? icon = !string.IsNullOrEmpty(iconPath) && System.IO.File.Exists(iconPath)
                    ? DockWindows.Icon(iconPath, iconPixels)
                    : null;
                icon ??= DockWindows.IconFor(item, iconPixels);
                if (icon is not null) entry.Icon = new Image { Source = icon, Width = 16, Height = 16 };
                var chosen = destination;
                entry.Click += (_, _) => DockJumpList.Launch(chosen);
                menu.Items.Add(entry);
            }
        }
    }

    // Section headings from the Jump List as the menu shows them; anything else (an application's own category
    // name) is shown as given.
    private static string SectionTitle(string title, bool chinese) => title switch
    {
        "Pinned" => chinese ? "已固定" : "Pinned",
        "Tasks" => chinese ? "任务" : "Tasks",
        "Recent" => chinese ? "最近" : "Recent",
        "Frequent" => chinese ? "常用" : "Frequent",
        _ => title
    };

    // The installed keyboard layouts, the one the window in front is typing in checked; choosing a layout switches
    // that window to it.
    private void LangMenu(Cell cell)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = cell.Host, Placement = PlacementMode.Top, HorizontalOffset = cell.Width / 2 - 70
        };
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => _menuOpen = false;
        var current = DockStatus.CurrentLayout();
        foreach (var (hkl, name) in DockStatus.Layouts())
        {
            var entry = new MenuItem { Header = name, IsCheckable = true, IsChecked = hkl == current };
            var chosen = hkl;
            entry.Click += (_, _) => { DockStatus.SwitchLayout(chosen); _forceRefresh = true; };
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    // The menu of the dock's empty places, as PixelPerch's dock menu has it: Windows' Task Manager and Settings,
    // auto-hide, hiding the Windows taskbar, the dock's settings, hiding the dock, and quitting BrimDeck.
    private void EmptyMenu()
    {
        var menu = Menu(null);
        menu.Placement = PlacementMode.MousePoint;
        menu.Items.Add(Entry(Loc.T("任务管理器", "Task Manager"), () => OpenShell("taskmgr.exe")));
        menu.Items.Add(Entry(Loc.T("Windows 设置", "Settings"), () => OpenShell("ms-settings:")));
        menu.Items.Add(new Separator());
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
        var taskbar = new MenuItem
        {
            Header = Loc.T("隐藏 Windows 任务栏", "Hide Windows taskbar"), IsCheckable = true, IsChecked = _settings.DockHideSystemTaskbar
        };
        taskbar.Click += (_, _) => ChangeSettings(s => s.DockHideSystemTaskbar = !s.DockHideSystemTaskbar);
        menu.Items.Add(taskbar);
        menu.Items.Add(new Separator());
        menu.Items.Add(Entry(Loc.T("程序坞设置", "Dock settings"),
            () => _app.OpenSettingsPage(SettingsWindow.DockSettingsPage)));
        // With auto-hide on, hiding is tucking it away now; with it off, hiding turns the dock off, which the
        // settings page (and only it) turns back on.
        menu.Items.Add(Entry(Loc.T("隐藏程序坞", "Hide dock"), () =>
        {
            if (_settings.DockAutoHide != DockAutoHide.Off) Tuck();
            else ChangeSettings(s => s.DockEnabled = false);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Entry(Loc.T("退出 BrimDeck", "Quit BrimDeck"), () => _app.ExitApplication()));
        menu.IsOpen = true;
    }

    // Opens a shell target ("taskmgr.exe", "ms-settings:") the way the keyboard's Win+R would; a shell that
    // refuses simply does nothing.
    private static void OpenShell(string target)
    {
        try { UI.OpenUrl(target); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.FileNotFoundException) { }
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
        PeekTick();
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
        GlideTuck(TuckedY);
        UpdateAppBar();
    }

    private void Reveal()
    {
        if (!_tucked) return;
        _tucked = false;
        GlideTuck(0);
        UpdateAppBar();
    }

    // Slides the dock down to its strip and back. The layered window moves its content inside the window; the
    // acrylic window (whose region is cut to the glass, so moving the content would leave a bare blur behind) moves
    // the window itself by the same distance, keeping its region with it.
    private void GlideTuck(double offset)
    {
        if (_acrylic)
        {
            double from = Top, to = _topBase - (_swellOn ? DockMetrics.LensSwell : 0) + offset;
            BeginAnimation(TopProperty, null);
            Top = to;
            if (Animate && Math.Abs(from - to) > 0.01)
                BeginAnimation(TopProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(Soft.Short))
                {
                    EasingFunction = Soft.Follow, FillBehavior = FillBehavior.Stop
                });
            return;
        }
        Soft.Glide(_slide, TranslateTransform.YProperty, offset, Animate, Soft.Short);
    }
}
