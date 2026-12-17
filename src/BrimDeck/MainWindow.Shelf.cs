using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;
using Path = System.Windows.Shapes.Path;

namespace BrimDeck;

// The clipboard and file transfer page: the clipboard at the left, the file transfer at the right, both lists at once. A click on a
// row pastes it into the window the user is typing in (the panel takes no focus, so that window keeps it); "›" or the details show
// the whole entry in place of the page (MainWindow.ShelfDetail.cs). The lists, categories and files are shared by every panel
// (ShelfService); what each panel shows (the chosen category, the search, the details) is its own.
public partial class MainWindow
{
    // The category each column shows is the same on every panel (ShelfService.ShowTab).
    private Guid? _clipTab { get => _app.Shelf.ClipTab; set => _app.Shelf.ShowTab(ShelfSide.Clipboard, value); }
    private Guid? _fileTab { get => _app.Shelf.FileTab; set => _app.Shelf.ShowTab(ShelfSide.Files, value); }
    private string _shelfQuery = "";
    private bool _shelfSearching;
    private (ShelfSide Side, Guid Id)? _shelfDetail;
    // The text entry being edited in place of the list, or the entry whose note is being written (_editingNote), and the details
    // to go back to after (MainWindow.ShelfDetail.cs).
    private Guid? _shelfEdit;
    private bool _editingNote;
    private (ShelfSide Side, Guid Id)? _editReturn;
    private readonly HashSet<Guid> _picked = [];
    private Guid? _pickAnchor;
    // The row that was just pasted: its time reads "已粘贴" on a blue background for a moment.
    private (Guid Id, string Text, long Until)? _flash;
    private DispatcherTimer? _flashTimer;
    // Files dragged over the panel (ShelfDragEnter): the page shown before, to go back to if they are not dropped.
    private bool _dropping, _dropOpened, _draggingOut;
    private DeckPage? _dropReturn;
    private DispatcherTimer? _dropLeave;
    private ContextMenu? _shelfMenu;
    private PointerPressObserver? _shelfMenuPress;
    private TextBox? _searchBox, _editBox;
    private double _clipOffset, _fileOffset;
    private Rectangle? _fileFrame;
    private readonly List<(Border Tab, Guid? Id, ShelfSide Side)> _shelfTabs = [];
    private readonly Dictionary<Guid, (Border Row, Grid Aux)> _shelfRows = [];
    private ShelfLayout _shelfLayout = ShelfLayout.For(ShelfSizes.Default.Width, ShelfSizes.Default.Height);
    private int _transferShown = -1;

    // The details replace the page switch and the clock with their own header.
    internal bool ShelfHidesSwitch => _shelfDetail is not null;
    // The panel stays open while a menu of the page is open, while the user types in it, and while files are dragged over it; the
    // planner page's typing and months hold it the same way (AgendaHolds).
    // Typing needs the foreground. Window.IsActive is false when Deactivated runs, but WPF clears the keyboard focus only on
    // WM_KILLFOCUS, which can come later: the search box still held it there and kept the panel open after a press elsewhere.
    internal bool ShelfHolds => _shelfMenu?.IsOpen == true || _shelfEdit is not null || _dropping || _draggingOut || _shareDrag is not null || _listShareDrag is not null || _banding
        || IsActive && _searchBox?.IsKeyboardFocusWithin == true || AgendaHolds;
    private ShelfData ShelfData => _app.Shelf.Data;

    private void InitializeShelf()
    {
        Action changed = ShelfChanged, icons = FileIconsChanged, folders = FolderFiguresChanged;
        _app.Shelf.Changed += changed;
        // Another panel chose a category: this one shows it the next time its page is built (the panel that chose builds at once).
        Action tab = () =>
        {
            _shelfStale = true;
            if (IsShelfPage && _expanded && !_preview)
                Dispatcher.BeginInvoke(() => { if (_shelfStale && IsShelfPage) RenderShelf(lazy: true); });
        };
        _app.Shelf.TabChanged += tab;
        ShelfFiles.IconsChanged += icons;
        ShelfFiles.FoldersChanged += folders;
        Closed += (_, _) =>
        {
            _app.Shelf.Changed -= changed; _app.Shelf.TabChanged -= tab;
            ShelfFiles.IconsChanged -= icons; ShelfFiles.FoldersChanged -= folders;
            ReleaseShelfPageState();
        };
        HoverZone.AllowDrop = true;
        HoverZone.PreviewDragEnter += ShelfDragEnter;
        HoverZone.PreviewDragOver += ShelfDragOver;
        HoverZone.PreviewDragLeave += ShelfDragLeave;
        HoverZone.PreviewDrop += ShelfDrop;
        ShelfContent.Background = Brushes.Transparent;
        ExpandedContent.PreviewMouseDown += ShelfPreviewMouseDown;
        ExpandedContent.PreviewMouseUp += ShelfPreviewMouseUp;
        // A press anywhere else on the panel lets go of the search box: the keyboard goes back to the window it came from, and the
        // search and its results stay. A panel holding the keyboard for a hotkey keeps it (PanelKeyboard).
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (PanelKeys.Holding) return;
            if (_searchBox is not { IsKeyboardFocusWithin: true } box || box.Parent is not Visual host) return;
            if (e.OriginalSource is Visual pressed && (host == pressed || host.IsAncestorOf(pressed))) return;
            EndTyping(); Keyboard.ClearFocus();
        };
        // Typing ends when the user goes to another window; the panel then closes as usual once the pointer is away.
        Deactivated += (_, _) =>
        {
            if (_shelfEdit is not null && !_editCommitting) { LeaveEdit(); if (IsShelfPage) RenderShelf(); }
            if (_expanded && !_pointerInside && !ShelfHolds) PointerChanged(false);
        };
    }

    // A copy or a dropped file while the panel is closed is shown when it opens (ApplyDefaultMusicPage), not built at every copy;
    // one made while another page shows, when the page is next shown (RenderShelf).
    private bool _shelfStale;
    private void ShelfChanged()
    {
        if (IsShelfPage && _expanded && !_preview) RenderShelf(); else _shelfStale = true;
        int count = Settings.ShowsTransfer(EffectiveStyle) ? ShelfData.Files.Count : 0;
        if (count != _transferShown && !_expanded) RenderCompact();
    }
    // While collapsed, clipboard changes only mark the page stale instead of rebuilding across every monitor on a background
    // timer (which paged tens of MB back into the working set after every copy). When the pointer approaches one island's halo,
    // only that monitor builds its stale clipboard page at background priority ahead of expanding (QueueApproachPrebuild).
    private bool NeedsShelfApproachPrebuild =>
        _shelfStale && !_expanded && !_preview && IsShelfPage && !_dropping && _app.MemoryPlan.WarmAtStart && DeckPages.Shown(Settings, DeckPage.Clipboard);

    // Stops Shelf-owned timers and clears selection/transient state when the Clipboard page is released or the window closes.
    internal void ReleaseShelfPageState()
    {
        _shareSettle?.Stop(); _shareSettle = null;
        _flashTimer?.Stop(); _flashTimer = null; _flash = null;
        _fileClickWait?.Stop(); _fileClickWait = null; _fileClickPending = null;
        _dropLeave?.Stop(); _dropLeave = null;
        _movingTimer?.Stop(); _movingTimer = null; _movingOut.Clear(); _movingChecking = false;
        _searchDebounce?.Stop(); _searchDebounce = null;
        _shelfNoticeTimer?.Stop(); _shelfNoticeTimer = null;
        _pickerNoteTimer?.Stop(); _pickerNoteTimer = null; _pickerNoteText = null; _pickerNote = null;
        _wholeNameTimer?.Stop(); _wholeNameTimer = null; _wholeNameTarget = null;
        if (_wholeNameTip is not null) { _wholeNameTip.IsOpen = false; _wholeNameTip = null; }
        _picked.Clear(); _pickAnchor = null; _clipAnchor = null;
        CloseMenu();
    }

    // File icon/thumbnail arrival (ShelfFiles.IconsChanged): refreshes icons on built rows only, without rescanning folder totals.
    private void FileIconsChanged()
    {
        if (_shelfDetail is { Side: ShelfSide.Files }) { ShelfChanged(); return; }
        if (ShelfContent.Children.Count == 0) return;
        foreach (var (_, aux) in _shelfRows.Values) if (aux.Tag is RowEnd { RefreshIcon: { } refresh }) refresh();
    }

    // A folder's item count or total size has arrived (ShelfFiles.FoldersChanged): updates folder rows and the header's total.
    private void FolderFiguresChanged()
    {
        if (_shelfDetail is { Side: ShelfSide.Files }) { ShelfChanged(); return; }
        if (ShelfContent.Children.Count == 0) return;
        foreach (var (_, aux) in _shelfRows.Values) if (aux.Tag is RowEnd { RefreshFolder: { } refresh }) refresh();
        ShowFilesTotal();
    }

    // ---- The collapsed count ----
    // The width of the fixed marks of the row: the clock, the count and the devices (CompactMusicLayout).
    // The count shows the whole number, and its width follows the number's digits.
    private static double FixedFace(double scale, params double[] widths)
    {
        var shown = widths.Where(width => width > 0).ToArray();
        return shown.Sum() + Math.Max(0, shown.Length - 1) * CompactMusicLayout.Gap(scale);
    }
    private FrameworkElement? _compactTransfer;
    private FrameworkElement? TransferBadge(double scale)
    {
        int count = Settings.ShowsTransfer(EffectiveStyle) ? ShelfData.Files.Count : 0;
        _transferShown = count; _compactTransfer = null;
        if (count == 0) return null;
        var badge = CompactStacks.Tray(count, scale, VisualTreeHelper.GetDpi(this).DpiScaleX, Look);
        string tip = Loc.T($"文件中转：{count} 个文件", count == 1 ? "File transfer: 1 file" : $"File transfer: {count} files");
        AutomationProperties.SetName(badge, tip);
        _compactTransfer = badge;
        return badge;
    }
    // Opened while the pointer is on the count, the panel opens on this page.
    private bool PointerOnTransfer() => PointerOnPart(_compactTransfer);

    // ---- The page ----
    // What the page's rows were last built for, besides the entries and what the page itself has chosen (the categories, the
    // search, the details), each change of which builds it again (ShelfChanged, and the page's own actions). The minute is part of
    // it, as the rows show how long ago each copy was made.
    // The day is part of it, and the minute while the details show (they say when an entry was added); the rows' times change in
    // place (ShelfRowsCurrent).
    private sealed record ShelfBuild(double Width, double Height, object Settings, int Theme, string Language, DateTime Day, long DetailMinute, double Dpi, double Scale);
    private ShelfBuild? _shelfBuilt;

    // lazy: asked for with the data or the settings (RenderUsage) rather than by a change of the page itself. The usage is read every
    // minute, and each read used to build this page again, twice, whether or not the panel was open. A lazy render keeps the rows
    // while what they were built for is the same; while the panel is closed it builds nothing, and the page is built as the panel
    // opens (ApplyDefaultMusicPage), as it is after a copy made meanwhile.
    private void RenderShelf(bool lazy = false) => BuildShelf(lazy, null);
    private void BuildShelf(bool lazy, ShelfSide? resetScroll)
    {
        RefreshStatus();
        ShowPageContent(DeckPage.Clipboard);
        ModelToolbar.Visibility = Visibility.Collapsed; ApplicationPages.Visibility = Visibility.Collapsed;
        double width = ContentCanvas.Width, height = ContentCanvas.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        var layout = _shelfLayout = ShelfLayoutFor(width, height);
        ApplyPageHeader(PanelHeader.For(PanelHeader.ToolbarFor(height), layout.Side));
        bool showingDetail = _shelfDetail is { } open && Find(open.Side, open.Id) is not null;
        // In the lowest panels the toolbar leaves 2 DIP under the page switch (PanelHeader); the page keeps 4 more below it.
        // Stacked keeps the exact same page margins as side by side (only the collapsed sidebar protrudes StripOutset into the side margin).
        ShelfContent.Margin = new Thickness(layout.Side, height < 150 ? 4 : 0, layout.Side, layout.Tier == ShelfTier.Compact ? 8 : 12);
        var build = new ShelfBuild(width, height, Settings, Look.Generation, Loc.Language, DateTime.Today, showingDetail ? DateTime.Now.Ticks / TimeSpan.TicksPerMinute : 0,
            VisualTreeHelper.GetDpi(this).DpiScaleY, _scale);
        bool keep = lazy && !_shelfStale && build == _shelfBuilt && ShelfContent.Children.Count > 0 && (showingDetail || ShelfRowsCurrent(files: _expanded || _preview));
        if (lazy && !keep && !_expanded && !_preview) { _shelfStale = true; return; }
        if (!keep)
        {
            // Built while the panel is closed as well, when the page itself asks: the panel opens on what was built last.
            _shelfStale = false; _shelfBuilt = build;
            // The pointer may have left a row that is about to be replaced; its scroll positions are kept.
            RememberShelfScroll();
            if (resetScroll == ShelfSide.Clipboard) _clipOffset = 0;
            if (resetScroll == ShelfSide.Files) _fileOffset = 0;
            ShelfContent.Children.Clear();
            ClearShelfRows();
        }
        // The header's own parts are set again either way: another page shown meanwhile has hidden them.
        RenderShelfToolbar(width);
        if (showingDetail) { _deck = null; if (!keep) ShelfContent.Children.Add(DetailView(_shelfDetail!.Value.Side, _shelfDetail.Value.Id, width - 2 * layout.Side, layout)); return; }
        _shelfDetail = null;
        RenderPageSwitch();
        if (keep) return;

        // Side by side or stacked as cards (MainWindow.ShelfArrange.cs). Compute filtered lists once for the whole pass.
        List<ClipEntry> visibleClips = Settings.ShelfShown == ShelfShown.Files ? [] : VisibleClips();
        List<TransferFile> visibleFiles = Settings.ShelfShown == ShelfShown.Clipboard ? [] : VisibleFiles();
        ShelfContent.Children.Add(ShelfColumns(layout, visibleClips, visibleFiles));
        RefocusTyping();
    }

    // Rows and controls from the previous layout can keep their whole detached visual tree alive through their parent.
    private void ClearShelfRows()
    {
        _shelfRows.Clear(); _rowRules.Clear(); _shelfTimes.Clear(); _shelfFacts.Clear(); _shelfTabs.Clear();
        _fileFrame = null; _fileTotal = null; _divider = null; _acrossViewer = null; _acrossGlide = null;
    }
    // During a resize, and while the divider between the columns is dragged, the page is built again only where its sizes step (row
    // height, type size, what the file rows show); in between the file column takes the width the new size gives it and the clipboard
    // column the rest. Stacked, both cards stretch by themselves. The details keep the width they were built for until the drag ends.
    private void StretchShelf()
    {
        if (_shelfDetail is not null) return;
        double width = ContentCanvas.Width, height = ContentCanvas.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        var layout = ShelfLayoutFor(width, height);
        bool stepped = layout with { FileColumn = 0, ClipColumn = 0 } != _shelfLayout with { FileColumn = 0, ClipColumn = 0 };
        // While the divider is dragged, or the widths' slider in the settings, a step in what the file rows show does not build the
        // page at once: building takes long enough to be felt as a hitch in the drag. The columns keep following the pointer, and
        // the page is built once the pointer rests or the drag ends (SettleShare).
        bool dragged = _shareDrag is not null && !layout.Stacked && !_shelfLayout.Stacked && layout.Tier == _shelfLayout.Tier;
        if (stepped && !dragged) { RenderShelf(); return; }
        if (stepped) SettleShare(); else _shelfLayout = layout;
        if (layout.Stacked) { PlaceDeck(); return; }
        if (ShelfContent.Children.Count == 1 && ShelfContent.Children[0] is Grid { ColumnDefinitions.Count: 3 } grid)
            grid.ColumnDefinitions[2].Width = new GridLength(layout.FileColumn);
    }
    private void RememberShelfScroll()
    {
        foreach (var viewer in ShelfContent.Children.OfType<Grid>().SelectMany(grid => FindScrolls(grid)))
        {
            if (Equals(viewer.Tag, ShelfSide.Clipboard)) _clipOffset = viewer.VerticalOffset;
            // The file transfer's one row (FileView.Row) scrolls sideways: its place is how far across it stands.
            else if (Equals(viewer.Tag, ShelfSide.Files)) _fileOffset = viewer == _acrossViewer ? _acrossGlide?.Place ?? viewer.HorizontalOffset : viewer.VerticalOffset;
        }
        static IEnumerable<ScrollViewer> FindScrolls(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer viewer && viewer.Tag is ShelfSide) yield return viewer;
                else foreach (var inner in FindScrolls(child)) yield return inner;
            }
        }
    }

    private object? Find(ShelfSide side, Guid id) => side == ShelfSide.Clipboard ? ShelfData.Clips.FirstOrDefault(clip => clip.Id == id) : ShelfData.Files.FirstOrDefault(file => file.Id == id);
    private bool Searching => _shelfSearching && _shelfQuery.Trim().Length > 0;
    // "表情" and "符号" show no entries (MainWindow.ShelfPicker.cs).
    private List<ClipEntry> VisibleClips() => PickerShown is not null ? []
        : Searching
        ? ShelfData.Clips.Where(clip => Shelf.Matches(clip, _shelfQuery)).ToList()
        : ShelfData.Clips.Where(clip => _clipTab is not { } id || clip.Categories.Contains(id)).ToList();
    private List<TransferFile> VisibleFiles() => Searching
        ? ShelfData.Files.Where(file => Shelf.Matches(file.Name, _shelfQuery)).ToList()
        : ShelfData.Files.Where(file => _fileTab is not { } id || file.Categories.Contains(id)).ToList();

    // ---- Columns ----
    // The space between a column's header (its filters' underline) and its list.
    private const double ListGap = 4;
    private Grid ClipColumn(ShelfLayout layout, List<ClipEntry> clips)
    {
        var column = new Grid();
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(layout.Header + ListGap) });
        column.RowDefinitions.Add(new RowDefinition());
        column.Children.Add(ColumnHeader(ShelfSide.Clipboard, layout.ClipColumn, layout, clips, null));
        AddClipBody(column, layout, clips);
        return column;
    }
    private void AddClipBody(Grid column, ShelfLayout layout, List<ClipEntry> clips)
    {
        FrameworkElement body;
        if (_shelfEdit is not null) body = TextEditor(layout);
        else if (PickerShown is { } page) body = PickerBody(page, layout);
        else
        {
            // In the way the settings choose for the clipboard (MainWindow.ShelfViews.cs).
            body = clips.Count == 0 ? ClipEmpty(layout) : Banded(ClipList(clips, layout), ShelfSide.Clipboard);
            if (!Searching && _clipTab == ShelfData.Favorites) body = FavoritesBody(layout, body);
        }
        Grid.SetRow(body, 1); column.Children.Add(body);
    }
    private Grid FileColumn(ShelfLayout layout, List<TransferFile> files)
    {
        var column = new Grid();
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(layout.Header + ListGap) });
        column.RowDefinitions.Add(new RowDefinition());
        // The drop highlight: over the list, below the header: a faint fill and a thin dashed outline in the theme's accent, corner 8.
        // The list stays visible. It stands clear of the rows: up into the gap under the filters, and out to the left past a row's
        // background (8 DIP left of the text) to 12 DIP from the icons, stopping 4 DIP short of the divider in the gap between the
        // columns; on the right, the same distance from the text, whose row ends 4 DIP past it.
        // Stacked, stop 4 DIP short of the hairline divider (StripGap - 4), matching side by side (Gap / 2 - 4).
        double corner = Look.Corner(8), left = layout.Stacked ? Math.Min(12, layout.StripGap - 4) : Math.Min(12, layout.Gap / 2 - 4);
        var frame = new Rectangle { RadiusX = corner, RadiusY = corner, StrokeThickness = 1, StrokeDashArray = [4, 3], Margin = new Thickness(-left, -ListGap, -(left - 4), -4), IsHitTestVisible = false };
        Grid.SetRow(frame, 1); column.Children.Add(frame); _fileFrame = frame; ShowDropFrame();
        column.Children.Add(ColumnHeader(ShelfSide.Files, layout.FileColumn, layout, null, files));
        // In the way the settings choose for the file transfer (MainWindow.ShelfViews.cs).
        var body = files.Count == 0 ? FileEmpty(layout) : Banded(FileList(files, layout), ShelfSide.Files);
        Grid.SetRow(body, 1); column.Children.Add(body);
        return column;
    }
    private void ShowDropFrame()
    {
        if (_fileFrame is null) return;
        _fileFrame.Visibility = _dropping ? Visibility.Visible : Visibility.Hidden;
        if (!_dropping) return;
        var accent = Look.ColorOf("accent");
        _fileFrame.Fill = new SolidColorBrush(Color.FromArgb(18, accent.R, accent.G, accent.B));
        _fileFrame.Stroke = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B));
    }
    // A list or text with nothing to scroll lets the wheel through to the panel (PanelWheel: the volume or the pages); one that
    // scrolls keeps it. A scroll viewer marks every wheel handled, so this takes the mark back when there is nothing to scroll.
    internal static T PassWheel<T>(T viewer) where T : ScrollViewer
    {
        viewer.AddHandler(MouseWheelEvent, new MouseWheelEventHandler((_, e) => { if (viewer.ScrollableHeight < 1) e.Handled = false; }), true);
        return viewer;
    }
    // A list scrolls inside its column (ShelfRowList, which starts 8 DIP left of the column so a row's background reaches past its
    // text); the scroll bar is only a thin handle (App.xaml). This marks the list's side (RememberShelfScroll), goes back to its
    // scroll position, and fades the list out at the bottom while more of it lies below.
    private static ScrollViewer Fade(ScrollViewer viewer, ShelfSide side, double offset)
    {
        viewer.Tag = side;
        var fade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fade.GradientStops.Add(new GradientStop(Colors.Black, 0)); fade.GradientStops.Add(new GradientStop(Colors.Black, .9)); fade.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        void Mask() => viewer.OpacityMask = viewer.ScrollableHeight > 1 && viewer.VerticalOffset < viewer.ScrollableHeight - 1 ? fade : null;
        viewer.ScrollChanged += (_, _) => Mask();
        viewer.Loaded += (_, _) => { if (offset > 0) viewer.ScrollToVerticalOffset(offset); Mask(); };
        return viewer;
    }

    private FrameworkElement ClipEmpty(ShelfLayout layout)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, layout.Header / 2) };
        bool favorites = _clipTab == ShelfData.Favorites;
        string text = Searching ? Loc.T("没有匹配的内容", "Nothing matches")
            : favorites ? Loc.T("常用的内容放在这里，一直保留", "Favorites are kept here until you delete them")
            : _clipTab is not null ? Loc.T("这个分类还没有内容", "This category is empty")
            : !Settings.ClipboardRecord ? Loc.T("剪贴板记录尚未开启", "Clipboard history is off")
            : Loc.T("复制的内容会显示在这里", "What you copy appears here");
        panel.Children.Add(Label(text, layout.Body, Look.Secondary, HorizontalAlignment.Center));
        if (!Searching && favorites)
        {
            panel.Children.Add(Label(Loc.T("右键任意一条，选择“加入常用”", "Right-click an entry and choose Add to favorites"), layout.Aux, Look.Tertiary, HorizontalAlignment.Center, top: 4));
            var add = PillButton(Loc.T("在设置中添加常用语", "Add phrases in settings"), primary: false, () => _app.OpenSettingsPage(SettingsWindow.ClipboardSettingsPage));
            // The compact page has only one row left under the Favorites switch.
            if (layout.Tier == ShelfTier.Compact)
            {
                add.ToolTip = Loc.T("右键任意一条，选择“加入常用”", "Right-click an entry and choose Add to favorites");
                add.HorizontalAlignment = HorizontalAlignment.Center;
                add.VerticalAlignment = VerticalAlignment.Center;
                return add;
            }
            add.Margin = new Thickness(0, 10, 0, 0); add.HorizontalAlignment = HorizontalAlignment.Center; panel.Children.Add(add);
        }
        else if (!Searching && _clipTab is null && !Settings.ClipboardRecord)
        {
            panel.Children.Add(Label(Loc.T("开启后只保存在本机", "Kept only on this computer"), layout.Aux, Look.Tertiary, HorizontalAlignment.Center, top: 4));
            var on = PillButton(Loc.T("开启记录", "Turn on"), primary: true, () => _app.UpdateSettingsFor(Profile, SettingsWith(s => s.ClipboardRecord = true)));
            on.Margin = new Thickness(0, 10, 0, 0); on.HorizontalAlignment = HorizontalAlignment.Center; panel.Children.Add(on);
        }
        // Over the words of an empty clipboard or an empty category, the cards of what it takes (EmptyKinds); not over a search
        // that found nothing, nor over the offer to turn recording on.
        return !Searching && (_clipTab is not null || Settings.ClipboardRecord) ? WithKinds(ShelfSide.Clipboard, panel, layout) : panel;
    }
    private FrameworkElement FileEmpty(ShelfLayout layout)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, layout.Header / 2) };
        if (Searching) { panel.Children.Add(Label(Loc.T("没有匹配的文件", "No files match"), layout.Body, Look.Secondary, HorizontalAlignment.Center)); return panel; }
        panel.Children.Add(Label(_fileTab is null ? Loc.T("把文件拖到这里", "Drag files here") : Loc.T("这个分类还没有文件", "This category is empty"), layout.Body, Look.Secondary, HorizontalAlignment.Center));
        return WithKinds(ShelfSide.Files, panel, layout);
    }
    // A column or a category with nothing in it: over its words, three small cards of what the column takes (EmptyKinds). The
    // words and the cards stand in the middle of the column together; the cards go when the column is too low for both.
    private FrameworkElement WithKinds(ShelfSide side, StackPanel words, ShelfLayout layout)
    {
        var kinds = EmptyKinds(side, layout);
        words.Margin = new Thickness(0);
        words.Children.Insert(0, kinds);
        var host = new Grid();
        host.Children.Add(words);
        words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double needed = words.DesiredSize.Height;
        host.SizeChanged += (_, e) => kinds.Visibility = e.NewSize.Height >= needed ? Visibility.Visible : Visibility.Collapsed;
        return host;
    }

    // ---- The column's header: its name, then "全部" and the categories to show, and its buttons ----
    // The name is a plain title. The filters are text: the one shown is bright and underlined. The clipboard always has "全部" and
    // "常用"; the file transfer shows its filters only once the user has made a category. Categories are made and changed in the
    // settings, not here.
    private FrameworkElement ColumnHeader(ShelfSide side, double width, ShelfLayout layout, List<ClipEntry>? clips, List<TransferFile>? files)
    {
        var row = new Grid { Height = layout.Header, VerticalAlignment = VerticalAlignment.Top };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string name = side == ShelfSide.Clipboard ? Loc.T("剪贴板", "Clipboard") : Loc.T("文件中转", "File transfer");
        // The name and the filters, left to right; "分类 ⌄" last takes what room is left, its word trimmed to it.
        var tabs = new DockPanel { LastChildFill = false, VerticalAlignment = VerticalAlignment.Center };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, -4, 0) };
        Grid.SetColumn(buttons, 1);
        row.Children.Add(tabs); row.Children.Add(buttons);
        var title = Label(name, layout.Title, Look.Primary, HorizontalAlignment.Left); title.FontWeight = FontWeights.SemiBold;
        // Stacked, a click on the title brings the other card forward (MainWindow.ShelfArrange.cs); it looks as it does side by side.
        if (layout.Stacked) SwitchTitle(title, side);
        tabs.Children.Add(title);
        if (Searching)
        {
            int found = side == ShelfSide.Clipboard ? PickerShown is { } shownPage ? PickerResults(shownPage).Count : (clips ?? VisibleClips()).Count : (files ?? VisibleFiles()).Count;
            tabs.Children.Add(Label(Loc.T($"{found} 个结果", found == 1 ? "1 result" : $"{found} results"), layout.Aux, Look.Tertiary, HorizontalAlignment.Left, left: 10));
            return row;
        }
        double buttonsWidth = 0;
        if (side == ShelfSide.Clipboard)
        {
            // "清除" takes away at once what the filter shown holds (Shelf.Clear): in "全部" all that is not kept; in a category of the
            // user's, its entries, those also in another category only leaving this one. "常用" has none. The button stays while the
            // list shows anything, even when all of it is kept and a press takes nothing away.
            // "表情" and "符号" have none; there "已复制" shows for a moment after a copy (PickerNote).
            if (PickerShown is not null || _clipTab == ShelfData.Favorites) buttons.Children.Add(PickerNoteLabel(layout));
            else if (_clipTab != ShelfData.Favorites && (clips ?? VisibleClips()).Count > 0)
            {
                string tip = _clipTab is { } id && ShelfData.ClipCategories.FirstOrDefault(c => c.Id == id) is { } category
                    ? Loc.T($"清除“{category.Name}”中的全部内容", $"Clear everything in {category.Name}") : Loc.T("清除全部内容，“常用”和一直保留的分类不受影响", "Clear everything but Favorites and the categories kept");
                buttons.Children.Add(ClearButton(tip, () =>
                {
                    if (Shelf.Clearable(ShelfData, _clipTab).Count == 0) return;
                    var gone = Shelf.Clear(ShelfData, _clipTab);
                    if (gone.Count > 0) DeleteClips(gone); else _app.Shelf.Edited();
                }));
                buttonsWidth += ClearWidth;
            }
        }
        var categories = ShelfData.Categories(side);
        var own = ShelfData.OwnCategories(side).ToList();
        var selected = side == ShelfSide.Clipboard ? _clipTab : _fileTab;
        double titleWidth = TextWidth(name, layout.Title, FontWeights.SemiBold);
        // The file transfer dragged to a narrow strip (FileView.Column): beside its name there is room only for one "⌄", which
        // then lists "全部" with the categories, and for "清除".
        bool strip = side == ShelfSide.Files && width < StripWidth;
        // "全部" and "常用" always show. The user's categories follow them when they all fit; else they go into one filter with "⌄"
        // in the third place.
        bool favorites = categories.Any(category => category.Id == ShelfData.Favorites);
        double fixedWidth = categories.Count == 0 ? 0 : BarWidth + TabWidth(Loc.T("全部", "All"), layout, false) + (favorites ? TabWidth(Loc.T("常用", "Favorites"), layout, false) : 0);
        double ownWidth = own.Sum(category => TabWidth(category.Name, layout, true));
        if (side == ShelfSide.Files)
        {
            var visibleFiles = files ?? VisibleFiles();
            // "清除" as on the clipboard: every file in "全部", a category's files in it (those also in another category only leave
            // it); the files themselves stay where they are.
            bool clearable = visibleFiles.Count > 0;
            double clear = clearable ? ClearWidth : 0;
            buttonsWidth = clear;
            // "拖出全部" (its icon) shows only while there is a file to drag out, and gives way to the filters in a column too narrow for
            // both "全部 ⌄" and it (each file can still be dragged out on its own).
            if (!strip && visibleFiles.Any(file => ShelfFiles.Exists(file.Path)))
            {
                double free = width - clear - ButtonsMargin - titleWidth - 8;
                double least = fixedWidth + (own.Count == 0 ? 0 : Math.Min(ownWidth, PickerChrome));
                if (least + DragAllWidth <= free) { buttons.Children.Add(DragAllButton()); buttonsWidth += DragAllWidth; }
            }
            if (clearable)
            {
                string tip = _fileTab is { } id && ShelfData.FileCategories.FirstOrDefault(c => c.Id == id) is { } category
                    ? Loc.T($"清除“{category.Name}”中的文件记录", $"Clear the files listed in {category.Name}") : Loc.T("清除全部文件记录", "Clear every file listed");
                buttons.Children.Add(ClearButton(tip, () =>
                {
                    var gone = Shelf.ClearFiles(ShelfData, _fileTab);
                    if (gone.Count > 0) RemoveFiles(gone); else _app.Shelf.Edited();
                }));
            }
        }
        double room = width - buttonsWidth - ButtonsMargin - 4;
        bool fits = titleWidth + fixedWidth + ownWidth <= room;
        if (categories.Count > 0 && strip)
        {
            tabs.LastChildFill = true;
            tabs.Children.Add(FilterPicker(side, own.FirstOrDefault(category => category.Id == selected), layout, 0, all: true));
        }
        else if (categories.Count > 0)
        {
            tabs.Children.Add(new Border { Width = 1, Height = 12, Background = UI.Brush(Look.Hairline), Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            tabs.Children.Add(Tab(side, null, Loc.T("全部", "All"), layout, selected is null));
            if (favorites) tabs.Children.Add(Tab(side, ShelfData.Favorites, Loc.T("常用", "Favorites"), layout,
                selected == ShelfData.Favorites || ShelfData.PickerPageOf(selected) is not null));
            if (fits)
                foreach (var category in own) tabs.Children.Add(Tab(side, category.Id, category.Name, layout, selected == category.Id, category.Color));
            else if (own.Count > 0)
            {
                tabs.LastChildFill = true;
                tabs.Children.Add(FilterPicker(side, own.FirstOrDefault(category => category.Id == selected), layout,
                    width - buttonsWidth - ButtonsMargin - titleWidth - fixedWidth - PickerChrome));
            }
        }
        // The size of everything on the file transfer, where there is room for it beside the filters.
        if (side == ShelfSide.Files && fits && layout.FileColumn >= 260 && ShelfData.Files.Count > 0 && room - titleWidth - fixedWidth - ownWidth > 70)
        {
            var size = Label("", layout.Aux, Look.Tertiary, HorizontalAlignment.Right);
            size.Margin = new Thickness(0, 0, 4, 0);
            buttons.Children.Insert(0, size);
            _fileTotal = size;
            ShowFilesTotal();
        }
        return row;
    }
    // The header's total, set again as folder sizes arrive (FolderFiguresChanged).
    private TextBlock? _fileTotal;
    // Adding up the files' sizes asks the file system about every file. Done on this thread at each build of the page and again as
    // each icon arrived, it made the build longer by 30 to 45 ms with 300 files (ReadmeMedia shelf-many-perf, stacked). It is added
    // up on a pool thread; the label shows the last total until the new one comes. A total asked for while one is being added up
    // is added up once that one ends, with the files as they are then.
    private long? _filesTotal;
    private bool _filesTotalRunning, _filesTotalAgain;
    private void ShowFilesTotal()
    {
        if (_fileTotal is not { } label) return;
        if (_filesTotal is { } known) label.Text = Shelf.Size(known);
        if (_filesTotalRunning) { _filesTotalAgain = true; return; }
        _filesTotalRunning = true;
        var paths = ShelfData.Files.Select(file => file.Path).ToList();
        Task.Run(() => FilesTotal(paths)).ContinueWith(task => Dispatcher.BeginInvoke(() =>
        {
            _filesTotalRunning = false;
            if (task.IsCompletedSuccessfully) { _filesTotal = task.Result; if (_fileTotal is { } shown) shown.Text = Shelf.Size(task.Result); }
            if (_filesTotalAgain) { _filesTotalAgain = false; ShowFilesTotal(); }
        }), TaskScheduler.Default);
    }
    private static long FilesTotal(List<string> paths) => paths.Sum(path => ShelfFiles.FileSize(path) ?? (ShelfFiles.IsFolder(path) ? ShelfFiles.Folder(path).Size ?? 0 : 0));
    // The divider between the column's name and its filters, with its margins; the buttons' own margin (4 at the left, -4 at the
    // right); and "⌄" with the picker's padding, what is left of "分类 ⌄" when its word has no room.
    private const double BarWidth = 13, ButtonsMargin = 0, PickerChrome = 25;
    // Under this width the file transfer's header is a strip's: its name, one "⌄" for the filters, and "清除".
    private const double StripWidth = 150;
    // "已不存在" and other cautions on the page: the amber of the dark themes, darkened where the theme's surface is light.
    private string WarnColor => Look.Readable("#E5C890");
    private double TabWidth(string text, ShelfLayout layout, bool dot) => Math.Min(140, TextWidth(text, layout.Body, FontWeights.Normal)) + 12 + (dot ? 11 : 0);
    // A filter's height. Its text stays in the middle and the underline sits at its bottom, so the height sets the space between
    // them: 28 leaves about 5 DIP under the text; the compact page's header (26) allows only its own height.
    private static double TabHeight(ShelfLayout layout) => Math.Min(28, layout.Header);
    // The line under the filter shown, from left to right DIP inside its edges.
    private Border Underline(double left, double right) => new()
    {
        Height = 2, CornerRadius = new CornerRadius(1), Background = UI.Brush(Look.Accent), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(left, 0, right, 0)
    };
    // A category's dot with the space after it, its middle on the middle of the letters of its name (CentreOnInk); before the
    // name is laid out, or without one, moved from the middle of the line box by the font's own figure (InkShift).
    // DotReach: how far the underline of a filter with a dot runs past the end of its name.
    private const double DotWidth = 11, DotReach = 2;
    private Ellipse CategoryDot(string color, ShelfLayout layout, TextBlock? name = null)
    {
        var shift = new TranslateTransform(0, InkShift(layout.Body));
        var dot = new Ellipse { Width = 6, Height = 6, Fill = UI.Brush(color), Margin = new Thickness(0, 0, DotWidth - 6, 0), VerticalAlignment = VerticalAlignment.Center, RenderTransform = shift };
        if (name is not null) CentreOnInk(dot, name, shift, ownWords: true);
        return dot;
    }
    // How far below the middle of a line of the panel's text at this size the middle of its strokes lies: what a mark centred
    // on the line beside the text is moved by.
    private static readonly Dictionary<(string Font, double Size, double Dpi), double> InkShiftCache = [];
    private double InkShift(double size)
    {
        var face = Fonts.Face(UiFontRole.Panel);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key = (face.FontFamily.Source ?? "", size, dpi);
        if (InkShiftCache.TryGetValue(key, out double shift)) return shift;
        if (InkShiftCache.Count > 128) InkShiftCache.Clear();
        var line = new FormattedText("0", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, Brushes.White, dpi);
        shift = line.Baseline - Fonts.InkRise * size - line.Height / 2;
        InkShiftCache[key] = shift;
        return shift;
    }
    // The user's categories when they do not all fit: "分类 ⌄", or the one shown, underlined, with "⌄". A click lists them.
    // all: the list starts with "全部" (the header of a narrow strip, which has no room for it beside the name).
    private Border FilterPicker(ShelfSide side, ShelfCategory? shown, ShelfLayout layout, double labelRoom, bool all = false)
    {
        // The dot at the left, "⌄" at the right, the word between them, trimmed when the header is short of room.
        var content = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
        bool chosen = shown is not null;
        string text = shown?.Name ?? Loc.T("分类", "Categories");
        // In the narrowest file column only "⌄" (and the dot of the category shown) is left.
        var label = Label(text, layout.Body, chosen ? Look.Primary : Look.Tertiary, HorizontalAlignment.Left); label.MaxWidth = 110;
        if (shown is not null)
        {
            var dot = CategoryDot(shown.Color, layout, labelRoom >= 16 ? label : null);
            DockPanel.SetDock(dot, System.Windows.Controls.Dock.Left); content.Children.Add(dot);
        }
        // Without the settings' 1 DIP drop: beside the panel's filters that put the arrow below their middle (measured on screen).
        var chevron = SettingsWindow.Chevron(); chevron.FontSize = 11; chevron.Foreground = UI.Brush(Look.Secondary);
        chevron.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(chevron, System.Windows.Controls.Dock.Right); content.Children.Add(chevron);
        if (labelRoom >= 16) content.Children.Add(label);
        // "分类" shows whole or not at all (never "分…"); a category's own long name is trimmed.
        if (!chosen)
        {
            double whole = TextWidth(text, layout.Body, FontWeights.Normal);
            label.SizeChanged += (_, e) => { if (e.NewSize.Width + .5 < whole) label.Visibility = Visibility.Collapsed; };
        }
        var face = new Grid();
        face.Children.Add(content);
        // From the dot to "⌄", which balances the dot at the right.
        if (chosen) face.Children.Add(Underline(6, 6));
        var picker = new Border { Height = TabHeight(layout), CornerRadius = new CornerRadius(Look.Corner(6)), Child = face, Background = Brushes.Transparent, Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(picker, Loc.T("分类：", "Categories: ") + text);
        // Where the name has no room at all, only the dot and "⌄" are left, and the tip always says which category is shown.
        if (chosen)
        {
            if (label.Parent is null) picker.ToolTip = text;
            else CutTip(picker, label, text, layout);
        }
        picker.MouseEnter += (_, _) => { label.Foreground = UI.Brush(Look.Primary); chevron.Foreground = UI.Brush(Look.Primary); };
        picker.MouseLeave += (_, _) => { label.Foreground = UI.Brush(chosen ? Look.Primary : Look.Tertiary); chevron.Foreground = UI.Brush(Look.Secondary); };
        picker.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenMenu(CategoryListMenu(side, all), picker); };
        picker.MouseRightButtonUp += (_, e) => e.Handled = true;
        return picker;
    }
    // Wait for the first layout. When a tab is rebuilt under the pointer, WPF can queue a tip
    // before the label has a width and open it empty after layout clears the text.
    private void CutTip(FrameworkElement owner, TextBlock label, string text, ShelfLayout layout)
    {
        double whole = TextWidth(text, layout.Body, FontWeights.Normal);
        label.SizeChanged += (_, e) => owner.ToolTip = e.NewSize.Width + .5 < whole ? text : null;
    }
    // An icon button's note: shown as soon as the pointer is on the button and gone as soon as it leaves. WPF's own note waits a
    // moment, and stays open while the pointer moves toward it, over the button beside.
    private static ToolTip HoverTip(FrameworkElement owner, string text)
    {
        var tip = new ToolTip { Content = text, PlacementTarget = owner, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, VerticalOffset = 4 };
        owner.MouseEnter += (_, _) => tip.IsOpen = true;
        owner.MouseLeave += (_, _) => tip.IsOpen = false;
        owner.Unloaded += (_, _) => tip.IsOpen = false;
        return tip;
    }
    // "清除": a bin, 22 DIP square with 2 at its right; what it clears is said when the pointer rests on it.
    private const double ClearWidth = 24;
    private const string BinIcon = "M 2.5,4.5 H 13.5 M 6,4.5 V 3 H 10 V 4.5 M 4,4.5 L 4.7,13.5 H 11.3 L 12,4.5 M 6.8,7 V 11 M 9.2,7 V 11";
    private Border ClearButton(string tip, Action click)
    {
        var glyph = MenuGlyph(BinIcon, Look.Secondary); glyph.Margin = new Thickness(0); glyph.HorizontalAlignment = HorizontalAlignment.Center;
        var button = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(Look.Corner(6)), Child = glyph, Background = Brushes.Transparent,
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        HoverTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.MouseEnter += (_, _) => { button.Background = UI.Brush(Look.Hex("hover")); glyph.Stroke = UI.Brush(Look.Primary); };
        button.MouseLeave += (_, _) => { button.Background = Brushes.Transparent; glyph.Stroke = UI.Brush(Look.Secondary); };
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        button.MouseRightButtonUp += (_, e) => e.Handled = true;
        return button;
    }
    // "拖出全部": held and dragged, it takes every file shown here, as copies, to a folder or another application. Its icon is the
    // four arrows of moving, as the pointer shows over it; what it does is said when the pointer rests on it.
    private const string DragOutIcon = "M 8,1.5 V 14.5 M 1.5,8 H 14.5 M 6,3.5 L 8,1.5 L 10,3.5 M 6,12.5 L 8,14.5 L 10,12.5 M 3.5,6 L 1.5,8 L 3.5,10 M 12.5,6 L 14.5,8 L 12.5,10";
    private const double DragAllWidth = 24;
    private Border DragAllButton()
    {
        var glyph = MenuGlyph(DragOutIcon, Look.Secondary); glyph.Margin = new Thickness(0); glyph.HorizontalAlignment = HorizontalAlignment.Center;
        var button = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(Look.Corner(6)), Child = glyph, Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        var tip = HoverTip(button, Loc.T("拖出全部文件", "Drag out all files"));
        AutomationProperties.SetName(button, Loc.T("拖出全部文件", "Drag out all files"));
        button.MouseEnter += (_, _) => { button.Background = UI.Brush(Look.Hex("hover")); glyph.Stroke = UI.Brush(Look.Primary); };
        button.MouseLeave += (_, _) => { button.Background = Brushes.Transparent; glyph.Stroke = UI.Brush(Look.Secondary); };
        // A click without a drag keeps saying what it does.
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; tip.IsOpen = true; };
        button.MouseRightButtonUp += (_, e) => e.Handled = true;
        AttachFileDrag(button, () => VisibleFiles().Where(file => ShelfFiles.Exists(file.Path)).ToList());
        return button;
    }
    private void ChooseShelfTab(ShelfSide side, Guid? id)
    {
        if (side == ShelfSide.Clipboard) _clipTab = id; else _fileTab = id;
        _picked.Clear();
        BuildShelf(lazy: false, resetScroll: side);
    }

    // A filter: its text, a dot in the category's color, and the underline when it is the one shown.
    private Border Tab(ShelfSide side, Guid? id, string text, ShelfLayout layout, bool selected, string? color = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        var label = new BrowserLabel { Text = text, FontFamily = UI.PanelFont, FontSize = layout.Body, Foreground = UI.Brush(selected ? Look.Primary : Look.Tertiary),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 140 };
        if (color is not null) content.Children.Add(CategoryDot(color, layout, label));
        content.Children.Add(label);
        var face = new Grid();
        face.Children.Add(content);
        // The underline is in the panel theme's accent, so it follows the theme. With a dot it reaches DotReach past the name: the
        // dot lies a little apart at the left, so a line from the dot to the name's end looked left of the filter's weight, while one
        // starting under the dot's middle looked too far right.
        if (selected) face.Children.Add(Underline(6, color is null ? 6 : 6 - DotReach));
        var tab = new Border
        {
            Height = TabHeight(layout), CornerRadius = new CornerRadius(Look.Corner(6)), Child = face, Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, AllowDrop = true
        };
        AutomationProperties.SetName(tab, text);
        CutTip(tab, label, text, layout);
        if (selected) AutomationProperties.SetItemStatus(tab, Loc.T("已选中", "Selected"));
        _shelfTabs.Add((tab, id, side));
        tab.MouseEnter += (_, _) => label.Foreground = UI.Brush(Look.Primary);
        tab.MouseLeave += (_, _) => { if (!selected) label.Foreground = UI.Brush(Look.Tertiary); };
        tab.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ChooseShelfTab(side, id);
        };
        tab.MouseRightButtonUp += (_, e) => e.Handled = true;
        // Entries dragged from the list onto a category, and files dragged in from the computer onto a file category, go into that
        // category, staying in the others they are in. "全部" takes only files from the computer.
        tab.DragOver += (_, e) => { e.Effects = TabAccepts(side, id, e.Data) ? DragDropEffects.Copy : DragDropEffects.None; HighlightTab(tab, e.Effects != DragDropEffects.None); e.Handled = true; };
        tab.DragLeave += (_, _) => HighlightTab(tab, false);
        tab.Drop += (_, e) => { e.Handled = true; HighlightTab(tab, false); DropOnTab(side, id, e.Data); };
        return tab;
    }
    private void HighlightTab(Border tab, bool on)
    {
        var accent = Look.ColorOf("accent");
        tab.BorderThickness = new Thickness(on ? 1 : 0);
        tab.BorderBrush = on ? new SolidColorBrush(accent) : null;
        if (on) tab.Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B));
        else tab.Background = Brushes.Transparent;
    }
    private const string ShelfFormat = "BrimDeck.ShelfItems";
    private static bool TabAccepts(ShelfSide side, Guid? id, IDataObject data)
    {
        if (ShelfData.PickerPageOf(id) is not null) return false;
        if (data.GetDataPresent(ShelfFormat)) return id is not null && data.GetData(ShelfFormat) is string text && text.StartsWith(side + "|", StringComparison.Ordinal);
        return side == ShelfSide.Files && DroppedFiles.May(data);
    }
    private void DropOnTab(ShelfSide side, Guid? id, IDataObject data)
    {
        if (data.GetDataPresent(ShelfFormat) && data.GetData(ShelfFormat) is string text && text.StartsWith(side + "|", StringComparison.Ordinal))
        {
            var ids = text[(side.ToString().Length + 1)..].Split(',').Select(part => Guid.TryParse(part, out var g) ? g : Guid.Empty).ToHashSet();
            if (id is { } category) SetCategory(side, ids, category, add: true);
            return;
        }
        if (side == ShelfSide.Files && DroppedFiles.Paths(data) is { Length: > 0 } paths) { EndDrop(dropped: true); AddDropped(paths, id); }
    }
    // Puts entries in a category or takes them out of it; their other categories stay.
    private void SetCategory(ShelfSide side, IEnumerable<Guid> ids, Guid category, bool add)
    {
        var set = ids.ToHashSet();
        Shelf.SetCategory(side == ShelfSide.Clipboard ? ShelfData.Clips.Where(clip => set.Contains(clip.Id)).Select(clip => clip.Categories)
            : ShelfData.Files.Where(file => set.Contains(file.Id)).Select(file => file.Categories), category, add);
        _app.Shelf.Edited();
    }
    // The categories of the entries given, one list each.
    private List<List<Guid>> CategoriesOf(ShelfSide side, IReadOnlyList<Guid> ids) => side == ShelfSide.Clipboard
        ? [.. ShelfData.Clips.Where(clip => ids.Contains(clip.Id)).Select(clip => clip.Categories)]
        : [.. ShelfData.Files.Where(file => ids.Contains(file.Id)).Select(file => file.Categories)];

    // ---- Rows ----
    private Border RowFrame(ShelfLayout layout, double height, bool picked)
    {
        var frame = new Border
        {
            Height = height, CornerRadius = new CornerRadius(Look.Corner(6)), Padding = new Thickness(8, 0, 4, 0), Margin = new Thickness(-8, 0, 0, 0),
            Background = picked ? PickedFill : Brushes.Transparent, Cursor = Cursors.Hand
        };
        return frame;
    }
    private Border ClipRow(ClipEntry clip, ShelfLayout layout)
    {
        bool two = layout.TwoLines && (clip.Kind == ClipKind.Image || clip.Kind is ClipKind.Text or ClipKind.Code && clip.Text.AsSpan().Trim().Contains('\n'));
        double height = two ? layout.Row + (clip.Kind == ClipKind.Image ? Math.Max(0, layout.ThumbHeight + 6 - layout.Row) : layout.Body * 1.45) : layout.Row;
        var frame = RowFrame(layout, height, _picked.Contains(clip.Id));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var firstLine = Shelf.FirstLine(clip.Text);
        var content = ClipContent(clip, layout, two, firstLine);
        grid.Children.Add(content);
        // The note, after the text: it stays under the pointer, as it is what tells the entry from the others.
        if (NoteTag(clip, layout.Aux, Math.Min(160, Math.Round(layout.ClipColumn * .4))) is { } note)
        {
            note.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(note, 1); grid.Children.Add(note);
        }
        // In "全部", the categories an entry is in, in their order: a dot in each one's color, a star for "常用", at most three (the
        // tip names them all). Under the pointer they give way, as the time does (ShowMore).
        var aux = AuxSlot(clip.Manual ? Loc.T("常用语", "Phrase") : Shelf.When(clip.Copied, DateTimeOffset.Now), layout, () => OpenDetail(ShelfSide.Clipboard, clip.Id),
            extras: ClipDeeds(clip));
        var end = (RowEnd)aux.Tag;
        var mark = ClipMarkStrip(clip, end.Label, new Thickness(8, 0, 0, 0));
        if (mark is not null) { Grid.SetColumn(mark, 2); grid.Children.Add(mark); }
        end.Mark = mark; TrackTime(clip, exact: false, end.Label, end.Label);
        Grid.SetColumn(aux, 3); grid.Children.Add(aux);
        frame.Child = grid;
        AutomationProperties.SetName(frame, ClipName(clip, firstLine.First));
        _shelfRows[clip.Id] = (frame, aux);
        AttachRow(frame, aux, ShelfSide.Clipboard, clip.Id, picked: _picked.Contains(clip.Id),
            click: () => ClickClip(clip),
            menu: () => ClipMenu(clip),
            drag: () => ClipDrag(clip));
        if (_flash is { } flash && flash.Id == clip.Id && flash.Until > Environment.TickCount64) ShowFlash(frame, aux, flash.Text);
        return frame;
    }
    // An entry's picture in the frame given, `width` by `height`: decoded off this thread (ShelfService.Thumb), the frame shows
    // it when it arrives, and what was read before meanwhile. It is decoded at the device pixels it covers, the panel's scale
    // included; filling the frame (UniformToFill), a picture wider than the frame's shape is as wide as the frame's height makes
    // it, its sides cut. Decoded at twice the frame's width, it was stretched once the display's and the panel's scales came to
    // more than two (150 % each), and down a wide picture cut to fill its frame.
    private void ShowThumb(Border frame, ClipEntry clip, double width, double height)
    {
        void Show(System.Windows.Media.Imaging.BitmapSource? picture) { if (picture is not null) frame.Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill }; }
        double shape = clip.PixelHeight > 0 ? (double)clip.PixelWidth / clip.PixelHeight : 0;
        double across = shape > 0 ? Math.Max(width, height * shape) : width;
        int pixels = (int)Math.Ceiling(across * VisualTreeHelper.GetDpi(this).DpiScaleX * Math.Max(1, _scale));
        // No more than the picture has.
        if (clip.PixelWidth > 0) pixels = Math.Min(pixels, clip.PixelWidth);
        Show(_app.Shelf.Thumb(clip.Id, Math.Max(1, pixels), Show));
    }
    private FrameworkElement ClipContent(ClipEntry clip, ShelfLayout layout, bool two, (string First, int More) firstLine)
    {
        // The text is given no more than the column's width holds (Shelf.Shown); the row's own room is less.
        double room = layout.ClipColumn;
        switch (clip.Kind)
        {
            case ClipKind.Image:
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var thumb = new Border { Width = layout.Thumb, Height = layout.ThumbHeight, CornerRadius = new CornerRadius(Look.Corner(3)), Background = UI.Brush(Look.Fill), ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
                ShowThumb(thumb, clip, layout.Thumb, layout.ThumbHeight);
                panel.Children.Add(thumb);
                panel.Children.Add(Label(Loc.T("图片", "Picture") + $"  {clip.PixelWidth}×{clip.PixelHeight}", layout.Aux, Look.Secondary, HorizontalAlignment.Left, left: 8));
                return panel;
            }
            case ClipKind.Color when Shelf.TryColor(clip.Text, out var c):
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(Look.Corner(3)), Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)),
                    BorderBrush = UI.Brush(Look.Hairline), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center });
                var text = Highlighted(clip.Text.Trim(), layout.Body, Look.Primary, mono: true); text.Margin = new Thickness(8, 0, 0, 0);
                panel.Children.Add(text);
                return panel;
            }
            case ClipKind.Link:
            {
                var (host, rest) = Shelf.SplitLink(clip.Text);
                var block = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = layout.Body, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
                if (Searching) AddHighlighted(block.Inlines, Shelf.Shown(clip.Text.Trim(), room, layout.Body), Look.Primary);
                else { block.Inlines.Add(new Run(Shelf.Shown(host, room, layout.Body)) { Foreground = UI.Brush(Look.Primary) }); block.Inlines.Add(new Run(Shelf.Shown(rest, room, layout.Body)) { Foreground = UI.Brush(Look.Tertiary) }); }
                return block;
            }
            default:
            {
                bool code = clip.Kind == ClipKind.Code;
                var (first, more) = firstLine;
                if (two)
                {
                    var lines = ClipPreviewLines(clip.Text, 2, out int count);
                    string shown = string.Join("\n", lines.Select(line => Shelf.Shown(code ? line.Replace("\t", "  ") : line.Trim(), room, layout.Body)));
                    var block = Highlighted(shown, layout.Body, Look.Primary, mono: code);
                    block.TextWrapping = TextWrapping.NoWrap;
                    if (count > 2) { block.Inlines.Add(new Run("  +" + (count - 2) + Loc.T(" 行", " lines")) { Foreground = UI.Brush(Look.Tertiary), FontSize = layout.Aux }); }
                    return block;
                }
                var line = Highlighted(Shelf.Shown(first, room, layout.Body), layout.Body, Look.Primary, mono: code);
                if (more > 0) line.Inlines.Add(new Run("  +" + more + Loc.T(" 行", more == 1 ? " line" : " lines")) { Foreground = UI.Brush(Look.Tertiary), FontSize = layout.Aux, FontFamily = UI.PanelFont });
                return line;
            }
        }
    }
    private TextBlock Highlighted(string text, double size, string color, bool mono = false)
    {
        var block = new BrowserLabel { FontFamily = mono ? MonoFont : UI.PanelFont, FontSize = mono ? size - .5 : size, Foreground = UI.Brush(color),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        AddHighlighted(block.Inlines, text, color);
        return block;
    }
    // The search's matches on a blue background.
    private void AddHighlighted(InlineCollection inlines, string text, string color)
    {
        if (!Searching) { inlines.Add(new Run(text)); return; }
        var accent = Look.ColorOf("accent");
        var mark = new SolidColorBrush(Color.FromArgb(90, accent.R, accent.G, accent.B));
        int at = 0;
        foreach (var (start, length) in Shelf.MatchesIn(text, _shelfQuery))
        {
            if (start > at) inlines.Add(new Run(text[at..start]));
            inlines.Add(new Run(text.Substring(start, length)) { Background = mark, Foreground = UI.Brush(Look.Primary) });
            at = start + length;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
    }

    private Border FileRow(TransferFile file, ShelfLayout layout)
    {
        bool exists = ShelfFiles.Exists(file.Path), folder = exists && ShelfFiles.IsFolder(file.Path);
        var frame = RowFrame(layout, layout.Row, _picked.Contains(file.Id));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.Icon + 8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Image { Source = ShelfFiles.Icon(file.Path), Width = layout.Icon, Height = layout.Icon, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Opacity = exists ? 1 : .45 };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        grid.Children.Add(icon);
        // The facts at the right: size (or the folder's items, then its size), and the date where there is room.
        string Facts()
        {
            string facts = !exists ? Loc.T("已不存在", "Missing") : folder ? FolderFacts(file.Path) : ShelfFiles.FileSize(file.Path) is { } bytes ? Shelf.Size(bytes) : "";
            if (layout.FileDate && exists && ShelfFiles.Modified(file.Path) is { } modified) facts += "   " + modified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return facts;
        }
        string facts = Facts();
        bool showFacts = !exists || layout.FileSize;
        // Short of room, the name is cut at the end of its stem; an extension of up to four letters (.docx) always shows after it.
        string extension = Shelf.SplitName(file.Name).Extension;
        var stem = Label(file.Name[..^extension.Length], layout.Body, Look.Primary, HorizontalAlignment.Left);
        var ext = Label(extension, layout.Body, Look.Primary, HorizontalAlignment.Left);
        ext.ClipToBounds = true;
        if (Searching)
        {
            stem.Inlines.Clear(); AddHighlighted(stem.Inlines, file.Name[..^extension.Length], Look.Primary);
            ext.Inlines.Clear(); AddHighlighted(ext.Inlines, extension, Look.Primary);
        }
        var name = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Opacity = exists ? 1 : .45 };
        DockPanel.SetDock(ext, System.Windows.Controls.Dock.Right);
        name.Children.Add(ext); name.Children.Add(stem);
        // The whole name, after a moment, when the row shows only part of it (WholeNameTip).
        bool tipped = false;
        void NameTip(string shown)
        {
            double factsWidth = showFacts ? TextWidth(shown, layout.Aux, FontWeights.Normal) + 10 : 0;
            double nameRoom = Math.Max(20, layout.FileColumn - layout.Icon - 8 - 12 - Math.Max(factsWidth, 22));
            if (!tipped && TextWidth(file.Name, layout.Body, FontWeights.Normal) > nameRoom) { tipped = true; WholeNameTip(name, () => file.Name); }
        }
        NameTip(facts);
        Grid.SetColumn(name, 1); grid.Children.Add(name);
        var aux = AuxSlot(showFacts ? facts : "", layout, () => OpenDetail(ShelfSide.Files, file.Id), warn: !exists, extras: FileDeeds(file, exists));
        Grid.SetColumn(aux, 2); grid.Children.Add(aux);
        // The icon arrives after the row is built (ShelfFiles.Icon, FileIconsChanged), a folder's figures likewise (FolderFiguresChanged);
        // a flash shows its word meanwhile and keeps the figures to put back (label.Tag).
        if (aux.Tag is RowEnd end)
        {
            end.RefreshIcon = () => { var source = ShelfFiles.Icon(file.Path); if (!ReferenceEquals(icon.Source, source)) icon.Source = source; };
            if (folder && showFacts)
                end.RefreshFolder = () =>
                {
                    string now = Facts();
                    if (end.Label.Tag is string) end.Label.Tag = now; else end.Label.Text = now;
                    NameTip(now);
                };
        }
        frame.Child = grid;
        AutomationProperties.SetName(frame, file.Name);
        _shelfRows[file.Id] = (frame, aux);
        KeepFacts(file);
        AttachFile(frame, aux, file, exists);
        return frame;
    }
    private static string FolderFacts(string path)
    {
        var stats = ShelfFiles.Folder(path);
        if (stats.Size is { } size) return Shelf.Size(size);
        return stats.Items is { } items ? Loc.T($"{items} 项", items == 1 ? "1 item" : $"{items} items") : "…";
    }

    // The time or size at the end of a row; under the pointer it gives way to "›", which shows the whole entry, and to the
    // row's other buttons at its left (extras): "粘贴为纯文本" on a text; on a file "在文件夹中显示" and "从文件中转中移除".
    private Grid AuxSlot(string text, ShelfLayout layout, Action open, bool warn = false, IReadOnlyList<RowDeed>? extras = null)
    {
        var slot = new Grid { VerticalAlignment = VerticalAlignment.Center, MinWidth = 22, Margin = new Thickness(8, 0, 0, 0) };
        var label = Label(text, layout.Aux, warn ? WarnColor : Look.Tertiary, HorizontalAlignment.Right);
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        // The settings' chevron (the icon font's, as the expandable rows there), turned to point right; no hover note.
        var chevron = SettingsWindow.Chevron(); chevron.FontSize = 11; chevron.Margin = new Thickness(0); chevron.Foreground = UI.Brush(Look.Secondary);
        chevron.RenderTransform = new RotateTransform(-90);
        // A 22 DIP face; the press is taken over the row's whole height and 36 DIP across, reaching into the row's right padding.
        // Beside "粘贴为纯文本" both press areas narrow, so the two faces stand 4 DIP apart.
        var detail = RowAction(chevron, extras is not { Count: > 0 } ? 36 : 28, new Thickness(0, 0, 4, 0), layout, open);
        AutomationProperties.SetName(detail, Loc.T("查看详情", "Details"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        // The other buttons, each menu icon taking the press over 26 DIP across; they show with "›", and take no room before.
        foreach (var one in extras ?? [])
        {
            var glyph = MenuGlyph(one.Icon, Look.Secondary); glyph.Margin = new Thickness(0); glyph.HorizontalAlignment = HorizontalAlignment.Center;
            if (one.Solid) glyph.Fill = glyph.Stroke;
            var button = RowAction(glyph, 26, new Thickness(2, 0, 2, 0), layout, one.Act);
            HoverTip(button, one.Note);
            AutomationProperties.SetName(button, one.Note);
            button.Visibility = Visibility.Collapsed;
            actions.Children.Add(button);
        }
        actions.Children.Add(detail);
        var more = new Border { Child = actions, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -4, 0), Visibility = Visibility.Hidden };
        slot.Children.Add(label); slot.Children.Add(more);
        slot.Tag = new RowEnd(label, more);
        return slot;
    }
    // A button at a row's end: a 22 DIP face (its icon centred, hover lights it) inside a press area as tall as the row.
    private Border RowAction(FrameworkElement icon, double width, Thickness faceMargin, ShelfLayout layout, Action act)
    {
        var face = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(Look.Corner(6)), Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, Margin = faceMargin, Child = icon };
        var button = new Border { Width = width, Height = layout.Row, Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = face };
        void Paint(string color) { if (icon is Shape shape) { shape.Stroke = UI.Brush(color); if (shape.Fill is not null) shape.Fill = shape.Stroke; } else if (icon is TextBlock text) text.Foreground = UI.Brush(color); }
        button.MouseEnter += (_, _) => { face.Background = UI.Brush(Look.Hex("pressed")); Paint(Look.Primary); };
        button.MouseLeave += (_, _) => { face.Background = Brushes.Transparent; Paint(Look.Secondary); };
        button.MouseLeftButtonDown += (_, e) => e.Handled = true;
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; act(); };
        return button;
    }
    // A row's end: the time or size, the buttons that take its place under the pointer, and the category's mark beside it.
    private sealed class RowEnd(TextBlock label, Border more)
    {
        public TextBlock Label { get; } = label;
        public Border More { get; } = more;
        public FrameworkElement? Mark { get; set; }
        // Sets a file's picture when it arrives (FileIconsChanged), and a folder's figures when they arrive (FolderFiguresChanged).
        public Action? RefreshIcon { get; set; }
        public Action? RefreshFolder { get; set; }
        // Where the buttons take the place of a line of the entry itself (a file's name under its icon), what makes room for them.
        public Action<bool>? Narrow { get; set; }
        // What else gives way to the buttons with the label: the other lines of facts of an entry three lines high.
        public FrameworkElement? Others { get; set; }
    }
    private static void ShowMore(Grid aux, bool on)
    {
        if (aux.Tag is not RowEnd end) return;
        end.Label.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        end.More.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        if (end.Mark is not null) end.Mark.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        if (end.Others is not null) end.Others.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        // The other buttons take their room only while they show, so the row keeps its text's width the rest of the time.
        if (end.More.Child is StackPanel { Children.Count: > 1 } actions)
            for (int i = 0; i < actions.Children.Count - 1; i++) actions.Children[i].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        end.Narrow?.Invoke(on);
    }

    // Hover lights the row and shows "›"; press darkens it; a click (a press and release without moving away) does the row's action.
    // `rest` is the fill the entry has by itself, where it has one (a block).
    private void AttachRow(Border frame, Grid aux, ShelfSide side, Guid id, bool picked, Action click, Func<ContextMenu> menu, Func<DataObject>? drag, Brush? rest = null)
    {
        rest = picked ? PickedFill : rest ?? Brushes.Transparent;
        Point? pressed = null;
        bool flashing() => _flash is { } flash && flash.Id == id && flash.Until > Environment.TickCount64;
        // While the row's own menu is open the row stays lit, though the pointer is on the menu. The menu open now: a right click
        // on the row with its menu open closes that menu and opens another, and the first one's Closed, which can come after the
        // second has opened, must not put the row out; nor is there a MouseEnter to light it again, for the pointer never left.
        ContextMenu? heldBy = null;
        frame.MouseEnter += (_, _) => { if (!flashing()) frame.Background = picked ? rest : UI.Brush(Look.Hex("hover")); if (!flashing()) ShowMore(aux, true); };
        frame.MouseLeave += (_, _) => { pressed = null; if (!flashing() && heldBy is null) { frame.Background = rest; ShowMore(aux, false); } };
        frame.MouseLeftButtonDown += (_, e) => { pressed = e.GetPosition(frame); if (!flashing()) frame.Background = picked ? rest : UI.Brush(Look.Hex("pressed")); e.Handled = true; };
        frame.MouseLeftButtonUp += (_, e) =>
        {
            if (pressed is null) return;
            pressed = null; e.Handled = true;
            if (!flashing()) frame.Background = picked ? rest : UI.Brush(Look.Hex("hover"));
            click();
        };
        frame.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var opened = menu();
            heldBy = opened;
            if (!flashing()) { frame.Background = picked ? rest : UI.Brush(Look.Hex("hover")); ShowMore(aux, true); }
            opened.Closed += (_, _) =>
            {
                if (!ReferenceEquals(heldBy, opened)) return;
                heldBy = null;
                if (!frame.IsMouseOver && !flashing()) { frame.Background = rest; ShowMore(aux, false); }
            };
            OpenMenu(opened, frame, atPointer: true);
        };
        if (drag is not null)
            frame.MouseMove += (_, e) =>
            {
                if (pressed is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
                var now = e.GetPosition(frame);
                if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                pressed = null; frame.Background = rest;
                var data = drag();
                data.SetData(ShelfFormat, side + "|" + id);
                DragOut(frame, data);
            };
    }
    private void AttachFileDrag(FrameworkElement source, Func<List<TransferFile>> files, TransferFile? rowFile = null)
    {
        Point? start = null;
        bool right = false, suppressMenu = false;
        void LeftDown(object sender, MouseButtonEventArgs e)
        {
            if (_draggingOut) return;
            right = false;
            if (rowFile is not null && e.ClickCount == 2 && _fileClickPending?.Id == rowFile.Id
                && !PasteInput.KeyDown(0x11) && !PasteInput.KeyDown(0x10))
            {
                start = null;
                _fileClickWait!.Stop();
                _fileClickPending = null;
                e.Handled = true;
                if (ShelfFiles.Exists(rowFile.Path)) OpenFile(rowFile.Path);
                return;
            }
            start = e.GetPosition(source);
        }
        if (rowFile is null) source.PreviewMouseLeftButtonDown += LeftDown;
        else source.MouseLeftButtonDown += LeftDown;
        source.PreviewMouseRightButtonDown += (_, e) => { if (_draggingOut) return; right = true; suppressMenu = false; start = e.GetPosition(source); };
        source.PreviewMouseRightButtonUp += (_, e) => { start = null; if (suppressMenu) { e.Handled = true; suppressMenu = false; } };
        source.PreviewMouseLeftButtonUp += (_, _) => start = null;
        source.MouseLeave += (_, e) => { if ((right ? e.RightButton : e.LeftButton) != MouseButtonState.Pressed) start = null; };
        source.PreviewMouseMove += (_, e) =>
        {
            if (_draggingOut || start is not { } from || (right ? e.RightButton : e.LeftButton) != MouseButtonState.Pressed) return;
            var now = e.GetPosition(source);
            if (Math.Abs(now.X - from.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(now.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            var list = files();
            if (list.Count == 0) return;
            suppressMenu = right;
            // The setting is what the left button does; the right button does the other.
            bool move = (Settings.TransferDragOut == TransferDragOut.Move) != right;
            var data = ShelfService.FileData(list.Select(file => file.Path), move);
            data.SetData(ShelfFormat, ShelfSide.Files + "|" + string.Join(",", list.Select(file => file.Id)));
            if (source is Border row) row.Background = _picked.Count > 0 && list.Count > 1 ? PickedFill : row.Tag as Brush ?? Brushes.Transparent;
            bool removeCopy = move && Settings.TransferRemoveAfterCopyDrop;
            var allowed = move ? DragDropEffects.Copy | DragDropEffects.Move : DragDropEffects.Copy;
            if (removeCopy) allowed |= DragDropEffects.Link;
            var result = DragOut(source, data, allowed, right, move);
            // Copy-configured gestures never consume transfer entries, even when
            // the optional fallback for move-configured gestures is enabled.
            if (move && removeCopy && (result is DragDropEffects.Copy or DragDropEffects.Link) && _externalFileDrop)
                RemoveFiles(list);
            else if (move) WatchMoved(list);
            e.Handled = true;
        };
    }
    // Dragged out of the panel, clipboard entries are copied; files are copied, or, when the drag is set to move, moved where the
    // target takes moves (a chat window or a browser takes only copies). Files carry a word beside the pointer that says which
    // (DragHint); `moving` is what their drag is set to do.
    private bool _externalFileDrop;
    private DragDropEffects DragOut(DependencyObject source, DataObject data, DragDropEffects allowed = DragDropEffects.Copy, bool right = false, bool? moving = null)
    {
        DragHint? hint = null;
        GiveFeedbackEventHandler? feedback = null;
        _draggingOut = true;
        // Finish the popup's input lifetime before injecting buttons or entering
        // OLE. Popup.Closed may arrive later than IsOpen becoming false.
        CloseMenu();
        _externalFileDrop = false;
        QueryContinueDragEventHandler dropping = (_, e) =>
        {
            if (!e.EscapePressed && (e.KeyStates & (DragDropKeyStates.LeftMouseButton | DragDropKeyStates.RightMouseButton | DragDropKeyStates.MiddleMouseButton)) == 0)
                _externalFileDrop = FileDropTarget.IsExternalCopyTarget() && !PasteInput.KeyDown(0x11);
        };
        if (source is UIElement dragSource) dragSource.PreviewQueryContinueDrag += dropping;
        try
        {
            using var gesture = right && source is UIElement element ? RightFileDrag.Begin(element) : null;
            if (right && gesture is null) return DragDropEffects.None;
            if (moving is { } move && source is UIElement hinted)
            {
                // Windows reports what the place under the pointer would do each time the pointer moves; the word follows it.
                var word = hint = new DragHint(Look);
                feedback = (_, e) => word.Say(DragWord(e.Effects, move));
                hinted.GiveFeedback += feedback;
                word.Say(DragWord(DragDropEffects.None, move));
            }
            return DragDrop.DoDragDrop(source, data, allowed);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        finally
        {
            if (feedback is not null) ((UIElement)source).GiveFeedback -= feedback;
            hint?.Close();
            if (source is UIElement dragSourceEnd) dragSourceEnd.PreviewQueryContinueDrag -= dropping;
            _draggingOut = false;
            if (_expanded && !_pointerInside) PointerChanged(false);
        }
        return DragDropEffects.None;
    }
    // The word beside the pointer. Over BrimDeck itself, where the drag begins and letting go moves no file, it is what this drag
    // is set to do; elsewhere what the place under the pointer says it will do, and nothing where it takes no files.
    private static string? DragWord(DragDropEffects effects, bool move)
    {
        if (WindowsHost.OwnWindowAt(WindowsHost.Cursor())) effects = move ? DragDropEffects.Move : DragDropEffects.Copy;
        return effects.HasFlag(DragDropEffects.Move) ? Loc.T("移动", "Move")
            : effects.HasFlag(DragDropEffects.Copy) ? Loc.T("复制", "Copy")
            : effects.HasFlag(DragDropEffects.Link) ? Loc.T("链接", "Link") : null;
    }
    // Files dragged out to be moved leave the list once they are gone from where they were. The drag's result does not tell: the
    // Explorer moves files itself and reports no move, and it may still be moving them after the drag ends (a large file to another
    // drive takes a while). So they are looked for every second for five minutes; a file still there was copied, or not dropped.
    private readonly Dictionary<Guid, long> _movingOut = [];
    private DispatcherTimer? _movingTimer;
    private int _movingStep;
    private bool _movingChecking;
    private void WatchMoved(IReadOnlyList<TransferFile> files)
    {
        long until = Environment.TickCount64 + 5 * 60_000;
        foreach (var file in files) _movingOut[file.Id] = until;
        _movingStep = 0;
        CheckMoved(null, EventArgs.Empty);
        if (_movingOut.Count == 0) return;
        _movingTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _movingTimer.Interval = TimeSpan.FromSeconds(1);
        _movingTimer.Tick -= CheckMoved; _movingTimer.Tick += CheckMoved;
        _movingTimer.Start();
    }
    private void CheckMoved(object? sender, EventArgs e)
    {
        if (_movingChecking) return;
        long now = Environment.TickCount64;
        var pending = new List<TransferFile>();
        foreach (var (id, until) in _movingOut.ToList())
        {
            var file = ShelfData.Files.FirstOrDefault(f => f.Id == id);
            if (file is null || now > until) { _movingOut.Remove(id); continue; }
            pending.Add(file);
        }
        if (pending.Count == 0) { _movingTimer?.Stop(); return; }
        _movingChecking = true;
        _ = Task.Run(() => pending.Where(file => !ShelfFiles.Exists(file.Path)).ToList()).ContinueWith(task => Dispatcher.BeginInvoke(() =>
        {
            _movingChecking = false;
            if (task.IsCompletedSuccessfully && task.Result is { Count: > 0 } gone)
            {
                foreach (var file in gone)
                {
                    _movingOut.Remove(file.Id);
                    ShelfFiles.Forget(file.Path);
                }
                RemoveFiles(gone);
            }
            if (_movingOut.Count == 0) { _movingTimer?.Stop(); return; }
            if (_movingTimer is not null)
            {
                _movingStep++;
                int sec = _movingStep < 10 ? 1 : _movingStep < 20 ? 2 : _movingStep < 30 ? 3 : 5;
                _movingTimer.Interval = TimeSpan.FromSeconds(sec);
            }
        }), TaskScheduler.Default);
    }
    // A picture is dragged as a file as well (ShelfService.PictureFile), which is how browsers and Electron applications take one.
    private DataObject ClipDrag(ClipEntry clip)
    {
        var data = _app.Shelf.ClipData(clip);
        if (_app.Shelf.PictureFile(clip) is { } path) data.SetFileDropList([path]);
        return data;
    }

    // ---- Actions ----
    private void PasteClip(ClipEntry clip, bool plain = false)
        => _app.Shelf.Paste(clip, plain, result => Flash(clip.Id, PasteWord(result)));
    // Copied again, the entry moves to the top as any new copy does, and the list shows it there.
    private void CopyClip(ClipEntry clip)
    {
        if (!_app.Shelf.Copy(clip)) { Flash(clip.Id, ClipboardBusyWord); return; }
        Shelf.Recopied(ShelfData, clip, DateTimeOffset.Now);
        _clipOffset = 0;
        Flash(clip.Id, Loc.T("已复制", "Copied"));
        _app.Shelf.Edited();
    }
    private void ClickFile(TransferFile file)
    {
        bool ctrl = PasteInput.KeyDown(0x11), shift = PasteInput.KeyDown(0x10);
        if (ctrl || shift)
        {
            // Ctrl adds or removes one file; Shift takes every file from the last one chosen to this one.
            PickOnly(ShelfSide.Files);
            var visible = VisibleFiles();
            if (shift && _pickAnchor is { } anchor && visible.FindIndex(f => f.Id == anchor) is var from and >= 0)
            {
                int to = visible.FindIndex(f => f.Id == file.Id);
                if (!ctrl) _picked.Clear();
                for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++) _picked.Add(visible[i].Id);
            }
            else if (!_picked.Remove(file.Id)) { _picked.Add(file.Id); _pickAnchor = file.Id; }
            RenderShelf();
            return;
        }
        if (_picked.Count > 0) { _picked.Clear(); RenderShelf(); }
        _pickAnchor = file.Id;
        if (!ShelfFiles.Exists(file.Path)) return;
        WaitForSecondClick(file);
    }
    // A single click pastes the file only after the double-click time has passed without a second click on it. A click on
    // another file meanwhile pastes the waiting file at once and then waits for its own second click.
    private System.Windows.Threading.DispatcherTimer? _fileClickWait;
    private TransferFile? _fileClickPending;
    private void WaitForSecondClick(TransferFile file)
    {
        if (_fileClickWait is null)
        {
            _fileClickWait = new System.Windows.Threading.DispatcherTimer();
            _fileClickWait.Tick += (_, _) =>
            {
                _fileClickWait.Stop();
                if (_fileClickPending is not { } waiting) return;
                _fileClickPending = null;
                PasteFiles([waiting]);
            };
        }
        if (_fileClickWait.IsEnabled && _fileClickPending is { } earlier) { _fileClickWait.Stop(); _fileClickPending = null; PasteFiles([earlier]); }
        _fileClickPending = file;
        _fileClickWait.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        _fileClickWait.Start();
    }
    private void PasteFiles(IReadOnlyList<TransferFile> files)
    {
        var present = files.Where(file => ShelfFiles.Exists(file.Path)).ToList();
        if (present.Count == 0) return;
        _app.Shelf.Paste(ShelfService.FileData(present.Select(file => file.Path)), result => { string word = PasteWord(result); foreach (var file in present) Flash(file.Id, word); });
    }
    // Another program held the clipboard for over a second, and nothing was put there.
    private static string ClipboardBusyWord => Loc.T("剪贴板被占用", "Clipboard busy");
    // What the row says after a click: pasted, or copied with the paste left to the user. The window of a program run as
    // administrator takes no paste from BrimDeck: the row says copied, and the reason, too long for a row's end, stands at the
    // foot of the panel for a moment.
    private string PasteWord(PasteResult result)
    {
        if (result == PasteResult.Pasted) return Loc.T("已粘贴", "Pasted");
        if (result == PasteResult.Busy) return ClipboardBusyWord;
        if (result == PasteResult.Elevated)
        {
            ShowShelfNotice(Loc.T("已复制，目标窗口是管理员权限，请手动粘贴", "Copied. Target runs as administrator; paste manually"));
            return Loc.T("已复制", "Copied");
        }
        return Loc.T("已复制，请手动粘贴", "Copied. Paste manually");
    }
    private Border? _shelfNotice;
    private DispatcherTimer? _shelfNoticeTimer;
    // A line at the foot of the panel, across its width, gone after three seconds: it holds what no row has room for.
    private void ShowShelfNotice(string text)
    {
        if (_shelfNotice is null)
        {
            _shelfNotice = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 6, 12, 6), BorderThickness = new Thickness(1), IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 10),
                Child = new BrowserLabel { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis } };
            Grid.SetRow(_shelfNotice, 1); Panel.SetZIndex(_shelfNotice, 10);
            ContentCanvas.Children.Add(_shelfNotice);
            _shelfNoticeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(3) };
            _shelfNoticeTimer.Tick += (_, _) => { _shelfNoticeTimer!.Stop(); _shelfNotice!.Visibility = Visibility.Collapsed; };
        }
        _shelfNotice.Background = UI.Brush(Look.Glass("popup")); _shelfNotice.BorderBrush = UI.Brush(Look.Hex("popupBorder"));
        var line = (TextBlock)_shelfNotice.Child; line.Text = text; line.Foreground = UI.Brush(Look.Primary);
        AutomationProperties.SetLiveSetting(_shelfNotice, AutomationLiveSetting.Polite); AutomationProperties.SetName(_shelfNotice, text);
        _shelfNotice.Visibility = Visibility.Visible;
        _shelfNoticeTimer!.Stop(); _shelfNoticeTimer.Start();
    }
    private void Flash(Guid id, string text)
    {
        _flash = (id, text, Environment.TickCount64 + 1200);
        if (_shelfRows.TryGetValue(id, out var row)) ShowFlash(row.Row, row.Aux, text);
        _flashTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(1250) };
        _flashTimer.Tick -= FlashEnded; _flashTimer.Tick += FlashEnded;
        _flashTimer.Stop(); _flashTimer.Start();
    }
    private void FlashEnded(object? sender, EventArgs e)
    {
        _flashTimer?.Stop();
        if (_flash is not { } flash) return;
        _flash = null;
        if (_shelfRows.TryGetValue(flash.Id, out var row))
        {
            bool over = row.Row.IsMouseOver;
            row.Row.Background = _picked.Contains(flash.Id) ? PickedFill : over ? UI.Brush(Look.Hex("hover")) : row.Row.Tag as Brush ?? Brushes.Transparent;
            if (row.Aux.Tag is RowEnd { Label: var label } && label.Tag is string original) { label.Text = original; label.Tag = null; label.Foreground = UI.Brush(Look.Tertiary); label.Margin = new Thickness(0); }
            ShowMore(row.Aux, over);
        }
    }
    private void ShowFlash(Border row, Grid aux, string text)
    {
        var accent = Look.ColorOf("accent");
        row.Background = new SolidColorBrush(Color.FromArgb(51, accent.R, accent.G, accent.B));
        if (aux.Tag is RowEnd end)
        {
            // A row too narrow for the whole of it (a tile, a narrow column) says only its first part: "已复制".
            if (row.ActualWidth > 0 && TextWidth(text, end.Label.FontSize, FontWeights.Normal) > row.ActualWidth - 16) text = text.Split('，', '.')[0];
            end.Label.Tag ??= end.Label.Text;
            // On the tinted row the word keeps as far from the right edge as the entry does from the left (8 DIP: the row's right
            // padding is 4).
            end.Label.Text = text; end.Label.Foreground = UI.Brush(Look.Primary); end.Label.Margin = new Thickness(0, 0, 4, 0);
            end.Label.Visibility = Visibility.Visible; end.More.Visibility = Visibility.Hidden;
            end.Narrow?.Invoke(true);
        }
    }

    private static void OpenFile(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { }
    }
    private static void ShowInFolder(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    // ---- Files dragged in ----
    // Files dragged onto the collapsed island arrive with a button held, and the hover may open the panel before the drag reaches
    // the window: OLE looks for the window under the pointer only as the pointer moves. Opened so, the panel opens on this page
    // with the file transfer in front, not on the page of the part under the pointer, so no other page shows first; the drag that
    // follows finds the page ready and builds nothing again while the panel is still opening. A press that began on the island is no
    // drag coming in; a drag that never reaches the window (not files) leaves the drop after a moment, as a drag taken away does.
    private bool DragArriving => !_islandPressed && (PasteInput.KeyDown(0x01) || PasteInput.KeyDown(0x02)) && TakesDrops;
    private void OpenForDrag()
    {
        _hoverPart = null;
        BeginDrop(opened: true);
        StartDropLeave(400);
    }
    // The page turned into a place to drop files: the clipboard page with the file transfer in front, its column lit.
    private void BeginDrop(bool opened)
    {
        _dropping = true;
        _shelfDetail = null; _shelfEdit = null; _editingNote = false; _editReturn = null; _shelfSearching = false; _shelfQuery = "";
        if (opened)
        {
            _dropOpened = true; _dropReturn = null;
            _hover.Stop();
            if (!IsShelfPage) SelectPage(DeckPage.Clipboard, remember: false);
            SetExpanded(true);
        }
        else
        {
            _dropOpened = false;
            _dropReturn = IsShelfPage ? null : CurrentPage;
            if (!IsShelfPage) SelectPage(DeckPage.Clipboard, remember: false);
        }
        RenderShelf();
    }
    private void StartDropLeave(double milliseconds)
    {
        _dropLeave ??= new DispatcherTimer(DispatcherPriority.Input, Dispatcher);
        _dropLeave.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _dropLeave.Tick -= DropLeft; _dropLeave.Tick += DropLeft;
        _dropLeave.Stop(); _dropLeave.Start();
    }
    // Into the collapsed island the panel opens on this page; into the panel on another page it turns to this page. The file transfer
    // column lights up; over a file category, that category does too. Taken away without dropping, the panel goes back.
    private void ShelfDragEnter(object sender, DragEventArgs e)
    {
        _dropLeave?.Stop();
        // Showing the clipboard alone, files dragged over the panel have nowhere to go.
        // A selection of desktop icons with "此电脑" or "回收站" among them comes without a list of paths: its files are read from
        // the shell's own list (DroppedFiles).
        if (_draggingOut || !Settings.ClipboardPage || Settings.ShelfShown == ShelfShown.Clipboard || DroppedFiles.Paths(e.Data).Length == 0) return;
        e.Effects = DragDropEffects.Copy; e.Handled = true;
        if (_dropping) return;
        BeginDrop(opened: !_expanded);
    }
    private void ShelfDragOver(object sender, DragEventArgs e)
    {
        _dropLeave?.Stop();
        if (_draggingOut || !_dropping) return;
        e.Effects = DragDropEffects.Copy;
        // A file category under the pointer lights up as well (Tab's own DragOver); elsewhere the whole column takes the files.
        if (e.OriginalSource is DependencyObject over && _shelfTabs.Any(tab => tab.Side == ShelfSide.Files && tab.Tab.IsAncestorOf(over))) return;
        e.Handled = true;
    }
    private void ShelfDragLeave(object sender, DragEventArgs e)
    {
        if (!_dropping) return;
        // Leave also fires when the pointer moves between parts of the panel; it counts only if no part takes the drag right after.
        StartDropLeave(120);
    }
    private void DropLeft(object? sender, EventArgs e) => EndDrop(dropped: false);
    private void ShelfDrop(object sender, DragEventArgs e)
    {
        _dropLeave?.Stop();
        if (_draggingOut || !_dropping) return;
        if (e.OriginalSource is DependencyObject over && _shelfTabs.FirstOrDefault(tab => tab.Side == ShelfSide.Files && tab.Tab.IsAncestorOf(over)) is { Tab: not null } tab)
        { HighlightTab(tab.Tab, false); EndDrop(dropped: true); AddDropped(DroppedFiles.Paths(e.Data), tab.Id); e.Handled = true; return; }
        e.Handled = true;
        EndDrop(dropped: true);
        AddDropped(DroppedFiles.Paths(e.Data), null);
    }
    private void AddDropped(string[] paths, Guid? category)
    {
        foreach (var path in paths) ShelfFiles.Forget(path);
        if (paths.Length == 0) return;
        _fileTab = category; _fileOffset = 0; _picked.Clear();
        _app.Shelf.AddFiles(paths, category);
    }
    private void EndDrop(bool dropped)
    {
        _dropLeave?.Stop();
        if (!_dropping) return;
        _dropping = false;
        // Stacked, the file transfer stays in front once files are dropped; taken away, the card that was in front comes back.
        if (dropped) _shelfFront = ShelfSide.Files;
        if (!dropped)
        {
            if (_dropOpened) { _dropOpened = false; if (!_pointerInside) SetExpanded(false); }
            else if (_dropReturn is { } back) SelectPage(back, remember: false);
            _dropReturn = null;
        }
        _dropOpened = false; _dropReturn = null;
        if (IsShelfPage && _expanded) RenderShelf();
    }

    // ---- Small parts ----
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private static readonly FontFamily MonoAsciiFont = new("Cascadia Mono, Consolas");
    private static readonly Dictionary<string, Geometry> GlyphCache = new(StringComparer.Ordinal);
    private static Geometry CachedGeometry(string data)
    {
        if (!GlyphCache.TryGetValue(data, out var geometry))
        {
            geometry = Geometry.Parse(data);
            geometry.Freeze();
            GlyphCache[data] = geometry;
        }
        return geometry;
    }
    private static TextBlock Label(string text, double size, string color, HorizontalAlignment align, double top = 0, double left = 0) => new BrowserLabel()
    {
        Text = text, FontFamily = UI.PanelFont, FontSize = size, Foreground = UI.Brush(color), HorizontalAlignment = align, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(left, top, 0, 0)
    };
    private static readonly Dictionary<(string Font, int Weight), Typeface> TypefaceCache = [];
    private double TextWidth(string text, double size, FontWeight weight, FontFamily? font = null)
    {
        var family = font ?? UI.PanelFont;
        var key = (family.Source ?? "", weight.ToOpenTypeWeight());
        if (!TypefaceCache.TryGetValue(key, out var typeface))
        {
            if (TypefaceCache.Count > 64) TypefaceCache.Clear();
            typeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
            TypefaceCache[key] = typeface;
        }
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface,
            size, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }
    // "常用"'s star: outlined in the menus, filled where it marks an entry.
    private const string StarData = "M 8,1.8 L 9.9,5.7 L 14.2,6.3 L 11.1,9.3 L 11.8,13.6 L 8,11.6 L 4.2,13.6 L 4.9,9.3 L 1.8,6.3 L 6.1,5.7 Z";
    private static Path StarGlyph(double size, string color, bool filled) => new()
    {
        Data = CachedGeometry(StarData), Stroke = UI.Brush(color), StrokeThickness = 1.3, StrokeLineJoin = PenLineJoin.Round, Fill = filled ? UI.Brush(color) : null,
        Stretch = Stretch.Uniform, Width = size, Height = size
    };
    // A capsule button: 26 high, corner 13, 12 px text; the main action is white with black text, the others 12 % white.
    private Button PillButton(string text, bool primary, Action click)
    {
        var label = new BrowserLabel { Text = text, FontFamily = UI.PanelFont, FontSize = 12, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = primary ? UI.Brush(Look.Hex("surface")) : UI.Brush(Look.Primary), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var face = new Border { Height = 26, CornerRadius = new CornerRadius(Look.Corner(13)), Padding = new Thickness(12, 0, 12, 0), Child = label,
            Background = primary ? UI.Brush(Look.Primary) : UI.Brush(Look.FillSelected) };
        var button = new Button { Content = face, Cursor = Cursors.Hand, Focusable = false, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        button.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        // Its hover is its own (the face dims), so a theme's hover mark leaves it alone.
        Feedback.SetOwnHover(button, true);
        button.MouseEnter += (_, _) => face.Opacity = .86;
        button.MouseLeave += (_, _) => face.Opacity = 1;
        button.Click += (_, e) => { e.Handled = true; click(); };
        button.MouseRightButtonUp += (_, e) => e.Handled = true;
        AutomationProperties.SetName(button, text);
        return button;
    }
    private DeckSettings SettingsWith(Action<DeckSettings> change)
    {
        var copy = Settings.Copy();
        change(copy);
        return copy;
    }
}
