using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Native;
using Path = System.Windows.Shapes.Path;

namespace BrimDeck;

// The clipboard page's full-content view, its header (back, position, previous and next; or the search box), typing (the search,
// editing a text entry) and its menus. Typing needs the keyboard, so the panel takes the focus while the user types and gives it
// back to the window it came from (ShelfService.TypingTarget), where a paste then goes.
public partial class MainWindow
{
    private bool _editCommitting;
    private System.Windows.Threading.DispatcherTimer? _searchDebounce;

    // ---- Header ----
    private void RenderShelfToolbar(double width)
    {
        ShelfToolbar.Children.Clear();
        ShelfToolbar.Visibility = Visibility.Visible;
        double right = _header.RightMargin + PanelHeader.SettingsWidth + 6;
        if (_shelfDetail is { } detail)
        {
            ClockLabel.Visibility = Visibility.Collapsed; ShelfSearchButton.Visibility = Visibility.Collapsed;
            var list = DetailList(detail.Side);
            int at = list.IndexOf(detail.Id);
            var left = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(_header.Side - 6, 0, 0, 0) };
            var back = ToolbarGlyph("M 5,0 L 0,5 L 5,10", Loc.T("返回", "Back"), CloseDetail);
            left.Children.Add(back);
            left.Children.Add(Label(DetailKind(detail.Side, detail.Id), 13, Look.Primary, HorizontalAlignment.Left, left: 4));
            if (at >= 0) left.Children.Add(Label($"{at + 1} / {list.Count}", 11.5, Look.Tertiary, HorizontalAlignment.Left, left: 8));
            var arrows = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, right, 0) };
            var up = ToolbarGlyph("M 0,5 L 5,0 L 10,5", Loc.T("上一条", "Previous"), () => StepDetail(-1));
            var down = ToolbarGlyph("M 0,0 L 5,5 L 10,0", Loc.T("下一条", "Next"), () => StepDetail(1));
            up.IsEnabled = at > 0; down.IsEnabled = at >= 0 && at < list.Count - 1;
            arrows.Children.Add(up); arrows.Children.Add(down);
            ShelfToolbar.Children.Add(left); ShelfToolbar.Children.Add(arrows);
            return;
        }
        if (_shelfSearching)
        {
            ShelfSearchButton.Visibility = Visibility.Collapsed;
            // The box takes the room right of the clock, up to its usual width (ShelfLayout.SearchWidth); only when that room is under
            // 140 does it keep 140 and cover the clock.
            double clock = ClockLabel.Text.Length > 0 ? TextWidth(ClockLabel.Text, 12, FontWeights.Normal) : 34;
            double room = width - right - (width + clock) / 2 - 12;
            double boxWidth = Math.Min(ShelfLayout.SearchWidth(width), Math.Max(room, 140)), height = _header.SwitchHeight;
            var box = _searchBox ??= NewSearchBox();
            (box.Parent as Panel)?.Children.Remove(box);
            var host = new Grid { Width = boxWidth, Height = height, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, right, 0) };
            box.FontSize = 12.5; box.Padding = new Thickness(26, 0, 28, 0); box.VerticalContentAlignment = VerticalAlignment.Center;
            host.Children.Add(box);
            // "×" at the right: it empties the box, or closes the search when the box is already empty.
            // A plain cross, drawn in a 20 DIP square about its middle (10, 10) so it sits centered; a cross laid out by its own bounds
            // is pushed off by its pen. The square is what takes the press.
            var cross = new Path { Data = CachedGeometry("M 6.5,6.5 L 13.5,13.5 M 13.5,6.5 L 6.5,13.5"), Stroke = UI.Brush(Look.Tertiary), StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            var clear = new Border { Width = 20, Height = 20, Background = Brushes.Transparent, Child = cross, Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            AutomationProperties.SetName(clear, Loc.T("清空搜索", "Clear search"));
            clear.MouseEnter += (_, _) => cross.Stroke = UI.Brush(Look.Primary);
            clear.MouseLeave += (_, _) => cross.Stroke = UI.Brush(Look.Tertiary);
            clear.MouseLeftButtonDown += (_, e) => e.Handled = true;
            clear.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (box.Text.Length == 0) { CloseSearch(); return; }
                box.Text = ""; box.Focus();
            };
            host.Children.Add(clear);
            host.Children.Add(new Path { Data = CachedGeometry("M 10.5,3.5 A 7,7 0 1 1 10.5,17.5 A 7,7 0 1 1 10.5,3.5 Z M 15.6,15.6 L 21,21"), Stroke = UI.Brush(Look.Tertiary), StrokeThickness = 2,
                Stretch = Stretch.Uniform, Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 0, 0), IsHitTestVisible = false });
            // The text starts 28 in (the box's padding 26 and the text box's own 2), where the caret blinks; the hint starts just after
            // it, so the caret does not cross its first letter.
            // It names the columns shown (DeckSettings.ShelfShown), and so does the box.
            // On "表情" and "符号" the clipboard's side looks through the page shown (MainWindow.ShelfPicker.cs).
            var page = Settings.ShelfShown == ShelfShown.Files ? null : PickerShown;
            bool alone = Settings.ShelfShown == ShelfShown.Clipboard;
            string what = page is PickerPage.Emoji ? (alone ? Loc.T("搜索表情", "Search emoji") : Loc.T("搜索表情与文件", "Search emoji and files"))
                : page is PickerPage.Symbols ? (alone ? Loc.T("搜索符号", "Search symbols") : Loc.T("搜索符号与文件", "Search symbols and files"))
                : Settings.ShelfShown switch
            {
                ShelfShown.Clipboard => Loc.T("搜索剪贴板", "Search clipboard"),
                ShelfShown.Files => Loc.T("搜索文件", "Search files"),
                _ => Loc.T("搜索剪贴板与文件", "Search clipboard and files")
            };
            AutomationProperties.SetName(box, what);
            var hint = Label(what, 12.5, Look.Tertiary, HorizontalAlignment.Left, left: 30);
            hint.IsHitTestVisible = false; hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; hint.Tag = "hint";
            host.Children.Add(hint);
            ShelfToolbar.Children.Add(host);
            // The clock is hidden only when the box reaches it.
            ClockLabel.Visibility = boxWidth > room ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        ShelfSearchButton.Visibility = Visibility.Visible;
        ClockLabel.Visibility = Visibility.Visible;
        if (_app.ClipboardSync.Connected(false))
        {
            // Drawn as the search button beside it is: a 24-unit drawing with a 2-unit pen shown at 15, in the same glyph style
            // (dimmed at rest, brighter under the pointer), so the two weigh the same.
            var arrow = new Path { Data = CachedGeometry("M 4.5,15 V 19.5 H 19.5 V 15 M 12,4 V 14.5 M 7.5,10 L 12,14.5 L 16.5,10"), StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            arrow.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Button.Foreground)) { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(arrow);
            string receiveName = Loc.T("接收微信输入法文件", "Receive files from WeType");
            var receive = new Button { Style = (Style)FindResource("PanelGlyphButton"), Content = new Viewbox { Width = 15, Height = 15, Child = canvas }, ToolTip = receiveName };
            AutomationProperties.SetName(receive, receiveName);
            receive.Click += (_, e) => { e.Handled = true; _app.ClipboardSync.OpenFileInbox(); };
            receive.MouseRightButtonUp += (_, e) => e.Handled = true;
            receive.HorizontalAlignment = HorizontalAlignment.Right;
            receive.VerticalAlignment = VerticalAlignment.Center;
            receive.Margin = new Thickness(0, 0, right + ShelfSearchButton.Width, 0);
            ShelfToolbar.Children.Add(receive);
        }
    }
    private Button ToolbarGlyph(string data, string name, Action click)
    {
        var path = new Path { Data = CachedGeometry(data), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        path.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Button.Foreground)) { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var button = new Button { Style = (Style)FindResource("PanelIconButton"), Width = 28, Height = _header.ButtonHeight, Content = path, ToolTip = name, Margin = new Thickness(1, 0, 0, 0) };
        button.IsEnabledChanged += (_, _) => button.Opacity = button.IsEnabled ? 1 : .35;
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) => { e.Handled = true; click(); };
        button.MouseRightButtonUp += (_, e) => e.Handled = true;
        return button;
    }
    private TextBox NewSearchBox()
    {
        var box = new TextBox { Style = (Style)FindResource("ShelfTextBox") };
        TakeKeyboardOnClick(box);
        box.TextChanged += (_, _) =>
        {
            _shelfQuery = box.Text;
            if (box.Parent is Grid host) foreach (var hint in host.Children.OfType<TextBlock>().Where(t => Equals(t.Tag, "hint"))) hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_shelfSearching || !IsShelfPage) return;
            if (box.Text.Length == 0) { _searchDebounce?.Stop(); RenderShelf(); return; }
            if (_searchDebounce is null)
            {
                _searchDebounce = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
                _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); if (_shelfSearching && IsShelfPage) RenderShelf(); };
            }
            _searchDebounce.Stop(); _searchDebounce.Start();
        };
        return box;
    }
    private void ShelfSearch_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounce?.Stop();
        _shelfSearching = true; _shelfDetail = null; _shelfQuery = _searchBox?.Text ?? "";
        RenderShelf();
        BeginTyping(_searchBox);
    }
    private void CloseSearch()
    {
        _searchDebounce?.Stop();
        _shelfSearching = false; _shelfQuery = "";
        if (_searchBox is not null) _searchBox.Text = "";
        EndTyping();
        RenderShelf();
    }

    // Esc leaves the menu, the typing, the search or the details, in that order, before it closes the panel.
    internal bool ShelfEscape()
    {
        if (!_expanded || !IsShelfPage) return false;
        if (_shelfMenu?.IsOpen == true) { _shelfMenu.IsOpen = false; return true; }
        if (_shelfEdit is not null) { LeaveEdit(); EndTyping(); RenderShelf(); return true; }
        if (_shelfSearching) { CloseSearch(); return true; }
        if (_shelfDetail is not null) { CloseDetail(); return true; }
        return false;
    }
    // Closing the panel ends the search, the typing and the details; the chosen categories stay. The page is built again at the next
    // opening only when one of them was ended: a page closed as it was built opens as it is.
    private void ResetShelf()
    {
        _searchDebounce?.Stop();
        bool ended = _shelfEdit is not null || _shelfDetail is not null || _shelfSearching || _shelfQuery.Length > 0 || _picked.Count > 0;
        if (_shelfEdit is not null || _shelfSearching) EndTyping();
        _shelfEdit = null; _editingNote = false; _editReturn = null; _shelfDetail = null; _shelfSearching = false; _shelfQuery = ""; _picked.Clear();
        if (_searchBox is not null) _searchBox.Text = "";
        _shelfMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        if (ended && IsShelfPage) _shelfStale = true;
    }

    // ---- Typing ----
    private void BeginTyping(Control? box)
    {
        if (box is null) return;
        var foreground = PasteInput.Foreground;
        if (PasteInput.IsOther(foreground)) _app.Shelf.TypingTarget = foreground;
        Activate();
        // Before the clicked box's own focusing (TakeKeyboardOnClick runs ahead of it), and again in case the activation came later.
        HoldKeyboard();
        TraceTyping(box, foreground);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => { HoldKeyboard(); box.Focus(); Keyboard.Focus(box); if (box is TextBox text) text.CaretIndex = text.Text.Length; });
    }
    // The panel in front with no window of this thread holding the keyboard takes it, or no box of it could (ThreadFocus).
    private void HoldKeyboard()
    {
        if (ThreadFocus.Restore(new WindowInteropHelper(this).Handle)) PlannerTrace.Note("keyboard focus was with no window; given to the panel");
    }
    // The panel opens without taking the keyboard, so a box that lost it (the panel closed and opened again, or another window was
    // used) takes it back when it is clicked.
    private void TakeKeyboardOnClick(Control box) => box.PreviewMouseLeftButtonDown += (_, _) => { if (!IsActive || !box.IsKeyboardFocusWithin) BeginTyping(box); };
    private void EndTyping()
    {
        // A panel holding the keyboard for a hotkey keeps it until it closes (PanelKeyboard): the focus goes back to the search
        // button, or to the page's button, instead of the keyboard going back to the window it came from.
        if (PanelKeys.Holding)
        {
            Dispatcher.BeginInvoke(() => { if (PanelKeys.Holding && _expanded) Keyboard.Focus(ShelfSearchButton.IsVisible ? ShelfSearchButton : PageButton(CurrentPage)); },
                System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        if (IsActive && PasteInput.IsOther(_app.Shelf.TypingTarget)) { PlannerTrace.Note("keyboard given back", stack: true); PasteInput.Activate(_app.Shelf.TypingTarget); }
    }
    private void RefocusTyping()
    {
        if (!IsActive) return;
        Control? box = _shelfEdit is not null ? _editBox : _shelfSearching ? _searchBox : null;
        if (box is not null) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => { if (box.IsVisible) { box.Focus(); Keyboard.Focus(box); } });
    }
    private void BeginEdit(Guid id)
    {
        _shelfEdit = id; _editingNote = false; _editReturn = null; _shelfDetail = null;
        _editBox = NewEditBox();
        _editBox.Text = ShelfData.Clips.FirstOrDefault(c => c.Id == id)?.Text ?? "";
        RenderShelf();
        BeginTyping(_editBox);
    }
    private TextBox NewEditBox()
    {
        var box = new TextBox { Style = (Style)FindResource("ShelfTextBox"), AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(box, Loc.T("文字内容", "Text"));
        TakeKeyboardOnClick(box);
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; CommitText(); } };
        return box;
    }
    // The typing ends: back to the details it was begun from, if the entry is still there, else to the list.
    private void LeaveEdit()
    {
        _shelfEdit = null; _editingNote = false;
        if (_editReturn is { } back && Find(back.Side, back.Id) is not null) _shelfDetail = back;
        _editReturn = null;
    }

    // ---- An entry's note ----
    // Written in place of the list as a text is edited: one line, the entry it is for shown above it. Enter saves, Esc cancels;
    // saved empty, the note is gone.
    private void BeginNote(Guid id)
    {
        if (ShelfData.Clips.FirstOrDefault(c => c.Id == id) is not { } clip) return;
        CloseMenu();
        _editReturn = _shelfDetail; _shelfDetail = null;
        _shelfEdit = id; _editingNote = true;
        _editBox = NewNoteBox();
        _editBox.Text = clip.Note;
        RenderShelf();
        BeginTyping(_editBox);
    }
    private TextBox NewNoteBox()
    {
        var box = new TextBox { Style = (Style)FindResource("ShelfTextBox"), AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, MaxLength = Shelf.MaxNote,
            Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, Loc.T("备注", "Note"));
        TakeKeyboardOnClick(box);
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; CommitNote(); } };
        return box;
    }
    private FrameworkElement NoteEditor(ShelfLayout layout)
    {
        var box = _editBox ??= NewNoteBox();
        (box.Parent as Panel)?.Children.Remove(box);
        box.FontSize = layout.Body; box.Height = layout.Row + 6;
        var panel = new StackPanel();
        var clip = ShelfData.Clips.FirstOrDefault(c => c.Id == _shelfEdit);
        string what = clip is null ? "" : clip.Kind == ClipKind.Image ? Loc.T("图片", "Picture") + $"  {clip.PixelWidth}×{clip.PixelHeight}" : Shelf.FirstLine(clip.Text).First;
        panel.Children.Add(Label(Loc.T("备注 · ", "Note · ") + Shelf.Shown(what, layout.ClipColumn, layout.Aux), layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
        box.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(box);
        var bar = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition()); bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(Label(Loc.T("Enter 保存 · Esc 取消 · 留空则删除备注", "Enter saves · Esc cancels · Empty removes the note"), layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = PillButton(Loc.T("取消", "Cancel"), false, () => { LeaveEdit(); EndTyping(); RenderShelf(); });
        var save = PillButton(Loc.T("保存", "Save"), true, CommitNote); save.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        Grid.SetColumn(buttons, 1); bar.Children.Add(buttons);
        panel.Children.Add(bar);
        return panel;
    }
    private void CommitNote()
    {
        if (_shelfEdit is not { } id || !_editingNote || _editBox is null) return;
        string note = Shelf.CleanNote(_editBox.Text);
        _editCommitting = true;
        LeaveEdit();
        if (ShelfData.Clips.FirstOrDefault(c => c.Id == id) is { } clip) clip.Note = note;
        EndTyping();
        _editCommitting = false;
        _app.Shelf.Edited();
        RenderShelf();
    }

    // A text entry edited in place of the list. Ctrl+Enter saves, Esc cancels. New phrases are written in the settings.
    private FrameworkElement TextEditor(ShelfLayout layout)
    {
        if (_editingNote) return NoteEditor(layout);
        var box = _editBox ??= NewEditBox();
        (box.Parent as Panel)?.Children.Remove(box);
        box.FontSize = layout.Body;
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(box);
        var bar = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition()); bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(Label(Loc.T("编辑 · Ctrl+Enter 保存 · Esc 取消", "Edit · Ctrl+Enter saves · Esc cancels"), layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = PillButton(Loc.T("取消", "Cancel"), false, () => { _shelfEdit = null; EndTyping(); RenderShelf(); });
        var save = PillButton(Loc.T("保存", "Save"), true, CommitText); save.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        Grid.SetColumn(buttons, 1); bar.Children.Add(buttons);
        Grid.SetRow(bar, 1); grid.Children.Add(bar);
        return grid;
    }
    private void CommitText()
    {
        if (_shelfEdit is not { } id || _editBox is null) return;
        string text = _editBox.Text;
        _editCommitting = true;
        _shelfEdit = null;
        if (text.Trim().Length > 0 && ShelfData.Clips.FirstOrDefault(c => c.Id == id) is { } clip) { clip.Text = text; clip.Kind = Shelf.Classify(text); _app.Shelf.DropRich(clip.Id); }
        EndTyping();
        _editCommitting = false;
        _app.Shelf.Edited();
        RenderShelf();
    }

    // ---- The full-content view ----
    private List<Guid> DetailList(ShelfSide side) => side == ShelfSide.Clipboard ? VisibleClips().Select(c => c.Id).ToList() : VisibleFiles().Select(f => f.Id).ToList();
    private void OpenDetail(ShelfSide side, Guid id) { CloseMenu(); _shelfDetail = (side, id); RenderShelf(); }
    private void CloseDetail() { _shelfDetail = null; RenderShelf(); }
    private void StepDetail(int step)
    {
        if (_shelfDetail is not { } detail) return;
        var list = DetailList(detail.Side);
        int at = list.IndexOf(detail.Id) + step;
        if (at < 0 || at >= list.Count) return;
        _shelfDetail = (detail.Side, list[at]); RenderShelf();
    }
    private string DetailKind(ShelfSide side, Guid id)
    {
        if (side == ShelfSide.Files) return Loc.T("文件详情", "File details");
        return (Find(side, id) as ClipEntry)?.Kind switch
        {
            ClipKind.Link => Loc.T("链接", "Link"), ClipKind.Image => Loc.T("图片", "Picture"), ClipKind.Code => Loc.T("代码", "Code"), ClipKind.Color => Loc.T("颜色", "Color"), _ => Loc.T("文本", "Text")
        };
    }

    private FrameworkElement DetailView(ShelfSide side, Guid id, double width, ShelfLayout layout)
    {
        bool wide = ShelfLayout.DetailSide(ContentCanvas.Width);
        var grid = new Grid();
        var entry = Find(side, id)!;
        FrameworkElement content = side == ShelfSide.Clipboard ? ClipDetail((ClipEntry)entry, layout) : FileDetail((TransferFile)entry, layout);
        var facts = side == ShelfSide.Clipboard ? ClipFacts((ClipEntry)entry) : FileFacts((TransferFile)entry);
        var actions = side == ShelfSide.Clipboard ? ClipActions((ClipEntry)entry) : FileActions((TransferFile)entry);
        if (wide)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(layout.Gap) });
            // 200 wide, or as wide as its buttons when they need more (a file's three), so the last is not cut off.
            actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(200, Math.Ceiling(actions.DesiredSize.Width) + 2)) });
            grid.Children.Add(content);
            // The page's own divider between the content and its facts, as between the two columns.
            var divider = new Border { Width = 1, Background = UI.Brush(Look.Hairline), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetColumn(divider, 1); grid.Children.Add(divider);
            var info = new DockPanel { LastChildFill = false };
            actions.Margin = new Thickness(0, 8, 0, 0);
            DockPanel.SetDock(actions, System.Windows.Controls.Dock.Bottom); info.Children.Add(actions);
            var list = new StackPanel();
            foreach (var (label, value, change) in facts)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, layout.Tier == ShelfTier.Compact ? 2 : 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) }); row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(Label(label, layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
                FrameworkElement shown = Label(value, layout.Aux, Look.Secondary, HorizontalAlignment.Left);
                if (change is not null) shown = LinkText(value, layout.Aux, change);
                Grid.SetColumn(shown, 1); row.Children.Add(shown);
                list.Children.Add(row);
            }
            DockPanel.SetDock(list, System.Windows.Controls.Dock.Top); info.Children.Add(list);
            Grid.SetColumn(info, 2); grid.Children.Add(info);
            return grid;
        }
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(content);
        var bottom = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition()); bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bool first = true;
        foreach (var (_, value, change) in facts)
        {
            if (value.Length == 0) continue;
            if (!first) line.Children.Add(Label("  ·  ", layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
            line.Children.Add(change is not null ? LinkText(value, layout.Aux, change) : Label(value, layout.Aux, Look.Tertiary, HorizontalAlignment.Left));
            first = false;
        }
        bottom.Children.Add(line);
        Grid.SetColumn(actions, 1); bottom.Children.Add(actions);
        Grid.SetRow(bottom, 1); grid.Children.Add(bottom);
        return grid;
    }
    // The value and the settings window's chevron, which is centered on the text where the "⌄" character sat low.
    private FrameworkElement LinkText(string text, double size, Action<FrameworkElement> click)
    {
        var label = Label(text, size, Look.Secondary, HorizontalAlignment.Left);
        var chevron = SettingsWindow.Chevron();
        chevron.FontSize = size; chevron.Foreground = UI.Brush(Look.Secondary);
        chevron.Margin = new Thickness(4, SettingsWindow.ChevronDrop.Top, 0, SettingsWindow.ChevronDrop.Bottom);
        var link = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        link.Children.Add(label); link.Children.Add(chevron);
        void Paint(string color) { label.Foreground = UI.Brush(color); chevron.Foreground = UI.Brush(color); }
        link.MouseEnter += (_, _) => Paint(Look.Primary);
        link.MouseLeave += (_, _) => Paint(Look.Secondary);
        link.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(link); };
        return link;
    }
    // A read-only text box, so the text can be selected; the whole entry is pasted with the button.
    private TextBox ReadOnlyText(string text, double size, FontFamily font) => new()
    {
        Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = UI.Brush(Look.Primary), CaretBrush = Brushes.Transparent,
        FontFamily = font, FontSize = size, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), SelectionBrush = UI.Brush(Look.Accent), FocusVisualStyle = null,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private FrameworkElement ClipDetail(ClipEntry clip, ShelfLayout layout)
    {
        double size = layout.DetailBody;
        switch (clip.Kind)
        {
            case ClipKind.Image:
            {
                var image = new Image { Source = _app.Shelf.CachedThumb(clip.Id), Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                CancellationTokenSource? reading = null;
                async void LoadPicture(object sender, DependencyPropertyChangedEventArgs args)
                {
                    if (!image.IsVisible) { reading?.Cancel(); return; }
                    using var request = new CancellationTokenSource();
                    reading = request;
                    try
                    {
                        var picture = await _app.Shelf.ReadDetailPicture(clip.Id, request.Token);
                        if (!request.IsCancellationRequested)
                        {
                            image.IsVisibleChanged -= LoadPicture;
                            image.StretchDirection = StretchDirection.DownOnly;
                            image.Source = picture;
                        }
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                    finally { if (ReferenceEquals(reading, request)) reading = null; }
                }
                image.IsVisibleChanged += LoadPicture;
                return new Border { Child = image, Margin = new Thickness(0, 2, 0, 2) };
            }
            case ClipKind.Color when Shelf.TryColor(clip.Text, out var c):
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                double swatch = Math.Min(96, Math.Max(48, ContentCanvas.Height - _header.Row - 60));
                panel.Children.Add(new Border { Width = swatch, Height = swatch, CornerRadius = new CornerRadius(Look.Corner(10)), Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)),
                    BorderBrush = UI.Brush(Look.Hairline), BorderThickness = new Thickness(1) });
                var forms = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var (hex, rgb, hsl) = Shelf.ColorForms(c);
                foreach (var (name, value) in new[] { ("HEX", hex), ("RGB", rgb), ("HSL", hsl) })
                {
                    bool copyOnly = Settings.ClipboardClickCopyOnly;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2), Cursor = Cursors.Hand, Background = Brushes.Transparent,
                        ToolTip = copyOnly ? Loc.T("单击复制这种写法", "Click to copy this form") : Loc.T("单击粘贴这种写法", "Click to paste this form") };
                    row.Children.Add(new BrowserLabel { Text = name, Width = 40, FontFamily = UI.PanelFont, FontSize = layout.Aux, Foreground = UI.Brush(Look.Tertiary), VerticalAlignment = VerticalAlignment.Center });
                    var text = new BrowserLabel { Text = value, FontFamily = MonoAsciiFont, FontSize = size - 1, Foreground = UI.Brush(Look.Primary), VerticalAlignment = VerticalAlignment.Center };
                    row.Children.Add(text);
                    row.MouseEnter += (_, _) => text.Foreground = UI.Brush(Look.Accent);
                    row.MouseLeave += (_, _) => text.Foreground = UI.Brush(Look.Primary);
                    row.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        if (!copyOnly) _app.Shelf.Paste(ShelfService.TextData(value), result => text.Text = value + "  " + PasteWord(result));
                        else text.Text = value + "  " + (_app.Shelf.Put(ShelfService.TextData(value)) ? Loc.T("已复制", "Copied") : ClipboardBusyWord);
                    };
                    forms.Children.Add(row);
                }
                panel.Children.Add(forms);
                return panel;
            }
            case ClipKind.Link:
            {
                var (host, _) = Shelf.SplitLink(clip.Text);
                var panel = new StackPanel();
                panel.Children.Add(Label(host, size + 2, Look.Primary, HorizontalAlignment.Left));
                var url = ReadOnlyText(clip.Text.Trim(), size - 1, UI.PanelFont); url.Foreground = UI.Brush(Look.Secondary); url.Margin = new Thickness(0, 6, 0, 10);
                panel.Children.Add(url);
                var open = PillButton(Loc.T("在浏览器中打开", "Open in browser"), false, () => { if (Shelf.IsLink(clip.Text.Trim())) OpenFile(clip.Text.Trim()); });
                open.HorizontalAlignment = HorizontalAlignment.Left; panel.Children.Add(open);
                return PassWheel(new ScrollViewer { Content = panel, Focusable = false });
            }
            case ClipKind.Code:
            {
                var lines = clip.Text.Replace("\r\n", "\n").Split('\n');
                var font = MonoFont;
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
                var numbers = new BrowserLabel { Text = string.Join("\n", Enumerable.Range(1, lines.Length)), FontFamily = font, FontSize = size - 1.5, Foreground = UI.Brush(Look.Tertiary),
                    TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 12, 0) };
                var code = ReadOnlyText(string.Join("\n", lines), size - 1.5, font); code.TextWrapping = TextWrapping.NoWrap;
                Grid.SetColumn(code, 1); grid.Children.Add(numbers); grid.Children.Add(code);
                return PassWheel(new ScrollViewer { Content = grid, Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
            }
            default:
                return PassWheel(new ScrollViewer { Content = ReadOnlyText(clip.Text, size, UI.PanelFont), Focusable = false });
        }
    }
    private FrameworkElement FileDetail(TransferFile file, ShelfLayout layout)
    {
        bool exists = ShelfFiles.Exists(file.Path);
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Top };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        double icon = layout.Tier == ShelfTier.Compact ? 32 : 48;
        // Read at the pixels it covers, the panel's scale included, as the tiles' pictures are (LargeSource): the Explorer's icon
        // (ShelfFiles.Icon) is 32 pixels at 100 %, stretched to 48 and blurred, more so at a panel scale of 150 %. Until it arrives
        // (FileIconsChanged builds the detail again), and for a file that is gone, the Explorer's icon stands in.
        int pixels = (int)Math.Ceiling(icon * VisualTreeHelper.GetDpi(this).DpiScaleX * Math.Max(1, _scale));
        var source = (exists ? ShelfFiles.Large(file.Path, pixels) : null) ?? ShelfFiles.Icon(file.Path);
        var image = new Image { Source = source, Width = icon, Height = icon, VerticalAlignment = VerticalAlignment.Top, Opacity = exists ? 1 : .45, Margin = new Thickness(0, 2, 14, 0) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        grid.Children.Add(image);
        var text = new StackPanel();
        var name = ReadOnlyText(file.Name, layout.DetailBody + 1, UI.PanelFont); name.FontWeight = FontWeights.SemiBold; name.Opacity = exists ? 1 : .55;
        text.Children.Add(name);
        string type = ShelfFiles.TypeName(file.Path);
        text.Children.Add(Label(exists ? type : Loc.T("原文件已不存在（被移动或删除）", "The original is gone (moved or deleted)"), layout.Aux, exists ? Look.Secondary : "#E5C890", HorizontalAlignment.Left, top: 4));
        var folder = ReadOnlyText(System.IO.Path.GetDirectoryName(file.Path) ?? "", layout.Aux, UI.PanelFont); folder.Foreground = UI.Brush(Look.Tertiary); folder.Margin = new Thickness(0, 4, 0, 0);
        text.Children.Add(folder);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        return PassWheel(new ScrollViewer { Content = grid, Focusable = false });
    }

    private List<(string Label, string Value, Action<FrameworkElement>? Change)> ClipFacts(ClipEntry clip)
    {
        var facts = new List<(string, string, Action<FrameworkElement>?)>();
        facts.Add((Loc.T("来源", "Source"), clip.Manual ? Loc.T("常用语", "Phrase") : clip.Source.Length > 0 ? clip.Source : Loc.T("未知", "Unknown"), null));
        facts.Add((Loc.T("时间", "Time"), clip.Copied.ToLocalTime().ToString(Loc.T("M月d日 HH:mm", "MMM d, HH:mm"), CultureInfo.CurrentCulture), null));
        facts.Add(clip.Kind == ClipKind.Image ? (Loc.T("尺寸", "Size"), $"{clip.PixelWidth} × {clip.PixelHeight}", null)
            : (Loc.T("长度", "Length"), Loc.T($"{clip.Text.Length} 字 · {Shelf.LineCount(clip.Text)} 行", $"{clip.Text.Length} chars · {Shelf.LineCount(clip.Text)} lines"), null));
        facts.Add((Loc.T("分类", "Category"), CategoryNames(ShelfSide.Clipboard, clip.Categories), target => OpenMenu(CategoryChoices(ShelfSide.Clipboard, [clip.Id]), target)));
        // The note, cut short here (the row and the editor show it whole); a click writes it.
        string note = clip.Note.Length == 0 ? Loc.T("添加备注", "Add note") : clip.Note.Length > NoteFact ? Shelf.Cut(clip.Note, NoteFact).TrimEnd() + "…" : clip.Note;
        facts.Add((Loc.T("备注", "Note"), note, _ => BeginNote(clip.Id)));
        return facts;
    }
    private List<(string Label, string Value, Action<FrameworkElement>? Change)> FileFacts(TransferFile file)
    {
        bool exists = ShelfFiles.Exists(file.Path);
        string size = !exists ? Loc.T("已不存在", "Missing") : ShelfFiles.IsFolder(file.Path) ? FolderFacts(file.Path) : ShelfFiles.FileSize(file.Path) is { } bytes ? Shelf.Size(bytes) : "";
        var facts = new List<(string, string, Action<FrameworkElement>?)> { (Loc.T("大小", "Size"), size, null) };
        if (exists && ShelfFiles.Modified(file.Path) is { } modified) facts.Add((Loc.T("修改", "Modified"), modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), null));
        facts.Add((Loc.T("加入", "Added"), Shelf.When(file.Added, DateTimeOffset.Now), null));
        facts.Add((Loc.T("分类", "Category"), CategoryNames(ShelfSide.Files, file.Categories), target => OpenMenu(CategoryChoices(ShelfSide.Files, [file.Id]), target)));
        return facts;
    }
    private const int NoteFact = 16;
    // The categories an entry is in, in their order, or "无".
    private string CategoryNames(ShelfSide side, List<Guid> ids) => ShelfData.Categories(side).Where(c => ids.Contains(c.Id)).Select(Shelf.CategoryName).ToList() is { Count: > 0 } names
        ? string.Join(Loc.T("、", ", "), names) : Loc.T("无", "None");

    private StackPanel ClipActions(ClipEntry clip)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        panel.Children.Add(PillButton(Loc.T("粘贴", "Paste"), true, () => PasteClip(clip)));
        // Text pastes as plain text from a button of its own beside "粘贴".
        if (clip.Kind != ClipKind.Image)
        {
            var plain = PillButton(Loc.T("粘贴为纯文本", "Paste as plain text"), false, () => PasteClip(clip, plain: true)); plain.Margin = new Thickness(6, 0, 0, 0);
            panel.Children.Add(plain);
        }
        Button more = null!;
        more = PillButton("⋯", false, () =>
        {
            var menu = NewMenu();
            menu.Items.Add(Item(Loc.T("只复制，不粘贴", "Copy only"), () => CopyClip(clip), MenuIcons.Copy));
            if (clip.Kind != ClipKind.Image) menu.Items.Add(Item(Loc.T("编辑…", "Edit…"), () => BeginEdit(clip.Id), MenuIcons.Edit));
            menu.Items.Add(NoteItem(clip));
            AddFiling(menu, clip);
            menu.Items.Add(Separator());
            menu.Items.Add(Item(Loc.T("删除", "Delete"), () => DeleteClips([clip]), MenuIcons.Delete, danger: true));
            OpenMenu(menu, more);
        });
        more.Margin = new Thickness(6, 0, 0, 0);
        panel.Children.Add(more);
        return panel;
    }
    private StackPanel FileActions(TransferFile file)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        if (!ShelfFiles.Exists(file.Path)) { panel.Children.Add(PillButton(Loc.T("移除", "Remove"), false, () => RemoveFiles([file]))); return panel; }
        panel.Children.Add(PillButton(Loc.T("打开", "Open"), true, () => OpenFile(file.Path)));
        var show = PillButton(Loc.T("在文件夹中显示", "Show in folder"), false, () => ShowInFolder(file.Path)); show.Margin = new Thickness(6, 0, 0, 0);
        panel.Children.Add(show);
        if (FileShareTargets([file]).Count > 0)
        {
            Button share = null!;
            share = PillButton(Loc.T("分享", "Share"), false, () => ShowShareChoices(file, share)); share.Margin = new Thickness(6, 0, 0, 0);
            panel.Children.Add(share);
        }
        Button more = null!;
        more = PillButton("⋯", false, () =>
        {
            var menu = NewMenu();
            menu.Items.Add(Item(Loc.T("粘贴", "Paste"), () => PasteFiles([file]), MenuIcons.Paste));
            menu.Items.Add(Item(Loc.T("复制路径", "Copy path"), () => CopyPath(file), MenuIcons.FilePath));
            if (FilingMenu(ShelfSide.Files, [file.Id]) is { } filing) { menu.Items.Add(Separator()); menu.Items.Add(filing); }
            menu.Items.Add(Separator());
            AddRemoval(menu, [file]);
            OpenMenu(menu, more);
        });
        more.Margin = new Thickness(6, 0, 0, 0);
        panel.Children.Add(more);
        return panel;
    }

    // Windows' share sheet (ShareSheet) takes files: folders and files that are gone are not offered, nor shortcuts, which Windows
    // will not hand over (access denied).
    private static List<TransferFile> Shareable(IEnumerable<TransferFile> files) =>
        files.Where(file => ShelfFiles.Exists(file.Path) && !ShelfFiles.IsFolder(file.Path)
            && !string.Equals(System.IO.Path.GetExtension(file.Path), ".lnk", StringComparison.OrdinalIgnoreCase)).ToList();
    // The panel closes as the sheet opens: it is always on top and would cover the sheet.
    private void ShareFiles(IReadOnlyList<TransferFile> files)
    {
        string title = files.Count == 1 ? files[0].Name : Loc.T($"{files.Count} 个文件", $"{files.Count} files");
        ShareSheet.Show(MonitorHandle, CapsuleScreenRect(), files.Select(file => file.Path).ToList(), title,
            opened: () => SetExpanded(false),
            failed: () => ShowShelfNotice(Loc.T("无法打开 Windows 分享面板", "Could not open the Windows share sheet")));
    }
    // Where the collapsed panel stands, in screen device pixels (as OccupiedArea): the capsule can be moved anywhere, the middle
    // of the screen too, and stays on top of the sheet.
    private Rect? CapsuleScreenRect()
    {
        if (!(_pixelsPerDip > 0) || !(Collapsed.Surface.Width > 0) || !(Collapsed.Surface.Height > 0)) return null;
        var r = _frame.ToScreen(Collapsed.Surface);
        return new Rect((MonitorBoundsDip.X + r.X) * _pixelsPerDip, (MonitorBoundsDip.Y + r.Y) * _pixelsPerDip, r.Width * _pixelsPerDip, r.Height * _pixelsPerDip);
    }

    private void DeleteClips(IReadOnlyList<ClipEntry> clips)
    {
        if (_shelfDetail is { Side: ShelfSide.Clipboard } detail && clips.Any(c => c.Id == detail.Id)) _shelfDetail = null;
        foreach (var clip in clips) _picked.Remove(clip.Id);
        _app.Shelf.Remove(clips);
    }
    private void RemoveFiles(IReadOnlyList<TransferFile> files)
    {
        if (_shelfDetail is { Side: ShelfSide.Files } detail && files.Any(f => f.Id == detail.Id)) _shelfDetail = null;
        foreach (var file in files) _picked.Remove(file.Id);
        _app.Shelf.RemoveFiles(files);
    }
    // Taking files off the list: "移除" only forgets them; "删除原文件", in red, sends the files themselves to the Recycle Bin
    // (so they can be brought back) and forgets them too.
    private void AddRemoval(ContextMenu menu, IReadOnlyList<TransferFile> files)
    {
        bool many = files.Count > 1;
        menu.Items.Add(Item(many ? Loc.T($"移除 {files.Count} 项", $"Remove {files.Count} files") : Loc.T("移除", "Remove"), () => RemoveFiles(files), MenuIcons.Remove));
        menu.Items.Add(Item(many ? Loc.T($"删除 {files.Count} 个原文件", $"Delete {files.Count} original files") : Loc.T("删除原文件", "Delete the original"), () => DeleteOriginals(files), MenuIcons.Delete, danger: true));
    }
    // A file the shell will not delete (in use, or no permission) stays on the list and says so.
    private void DeleteOriginals(IReadOnlyList<TransferFile> files)
    {
        var gone = new List<TransferFile>();
        foreach (var file in files)
        {
            if (ShelfFiles.Exists(file.Path) && !Native.RecycleBin.Send(file.Path)) { Flash(file.Id, Loc.T("无法删除", "Not deleted")); continue; }
            ShelfFiles.Forget(file.Path); gone.Add(file);
        }
        if (gone.Count > 0) RemoveFiles(gone);
    }
    private void CopyPath(TransferFile file) => Flash(file.Id, _app.Shelf.Put(ShelfService.TextData(file.Path)) ? Loc.T("已复制路径", "Path copied") : ClipboardBusyWord);

    // ---- Menus ----
    // The panel's menus only use and file what is here; categories and phrases are made and changed in the settings. A row has an
    // icon at the left; a choice (a category) has a check column instead. Only a row that opens more rows has an arrow.
    private static class MenuIcons
    {
        public const string Paste = "M 4.5,2.5 H 11.5 A 1.5,1.5 0 0 1 13,4 V 13 A 1.5,1.5 0 0 1 11.5,14.5 H 4.5 A 1.5,1.5 0 0 1 3,13 V 4 A 1.5,1.5 0 0 1 4.5,2.5 Z M 6,2.5 H 10 V 4.5 H 6 Z";
        public const string PlainText = "M 3,3.5 H 13 M 8,3.5 V 13.5 M 6,13.5 H 10";
        public const string Copy = "M 6.5,5 H 12 A 1.5,1.5 0 0 1 13.5,6.5 V 12 A 1.5,1.5 0 0 1 12,13.5 H 6.5 A 1.5,1.5 0 0 1 5,12 V 6.5 A 1.5,1.5 0 0 1 6.5,5 Z M 11,5 V 3.5 A 1,1 0 0 0 10,2.5 H 3.5 A 1,1 0 0 0 2.5,3.5 V 10 A 1,1 0 0 0 3.5,11 H 5";
        public const string Details = "M 4.5,2.5 H 11.5 A 2,2 0 0 1 13.5,4.5 V 11.5 A 2,2 0 0 1 11.5,13.5 H 4.5 A 2,2 0 0 1 2.5,11.5 V 4.5 A 2,2 0 0 1 4.5,2.5 Z M 5.5,6 H 10.5 M 5.5,8.5 H 10.5 M 5.5,11 H 8.5";
        public const string Edit = "M 10.5,2.5 L 13.5,5.5 L 6,13 H 3 V 10 Z";
        public const string Category = "M 2.5,2.5 H 7.7 L 13.7,8.5 L 8.5,13.7 L 2.5,7.7 Z M 4.3,5.3 A 1,1 0 1 1 6.3,5.3 A 1,1 0 1 1 4.3,5.3";
        public const string Delete = "M 2.5,4.5 H 13.5 M 6,4.5 V 3 H 10 V 4.5 M 4,4.5 L 4.7,13.5 H 11.3 L 12,4.5";
        public const string Open = "M 9,2.5 H 13.5 V 7 M 13.5,2.5 L 7.5,8.5 M 11.5,9.5 V 12.5 A 1,1 0 0 1 10.5,13.5 H 3.5 A 1,1 0 0 1 2.5,12.5 V 5.5 A 1,1 0 0 1 3.5,4.5 H 6.5";
        public const string Folder = "M 2,4.5 A 1,1 0 0 1 3,3.5 H 6.2 L 7.7,5 H 13 A 1,1 0 0 1 14,6 V 12 A 1,1 0 0 1 13,13 H 3 A 1,1 0 0 1 2,12 Z";
        public const string FilePath = "M 6.5,9.5 L 9.5,6.5 M 7,4.5 L 8,3.5 A 2.8,2.8 0 0 1 12,7.5 L 11,8.5 M 9,11.5 L 8,12.5 A 2.8,2.8 0 0 1 4,8.5 L 5,7.5";
        public const string Remove = "M 2.5,8 A 5.5,5.5 0 1 1 13.5,8 A 5.5,5.5 0 1 1 2.5,8 Z M 5.5,8 H 10.5";
        public const string Share = "M 8,2.5 V 10 M 5.5,5 L 8,2.5 L 10.5,5 M 3.5,8 V 12.5 A 1,1 0 0 0 4.5,13.5 H 11.5 A 1,1 0 0 0 12.5,12.5 V 8";
    }
    private ContextMenu NewMenu() => new() { Style = (Style)FindResource("ShelfMenu") };
    // check: null for an action; false or true for a choice, whose check column shows the one chosen.
    private MenuItem Item(string label, Action act, string? icon = null, string? hint = null, bool danger = false, bool? check = null, bool enabled = true, string? dot = null, bool star = false,
        FrameworkElement? glyph = null)
    {
        string color = danger ? Look.Hex("danger") : Look.Primary;
        var header = new DockPanel { LastChildFill = true };
        void Lead(FrameworkElement part) { DockPanel.SetDock(part, System.Windows.Controls.Dock.Left); header.Children.Add(part); }
        if (check is { } chosen)
            Lead(new Path { Data = CachedGeometry("M 1.5,5.2 L 4,7.7 L 8.5,2.5"), Stroke = UI.Brush(Look.Primary), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round, Width = 10, Height = 10, Margin = new Thickness(1, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = chosen ? Visibility.Visible : Visibility.Hidden });
        if (icon is not null) Lead(MenuGlyph(icon, danger ? color : Look.Secondary));
        if (glyph is not null) Lead(glyph);
        if (star) { var mark = StarGlyph(10, Look.Secondary, filled: false); mark.Margin = new Thickness(0, 0, 7, 0); mark.VerticalAlignment = VerticalAlignment.Center; Lead(mark); }
        if (dot is not null) Lead(new Ellipse { Width = 7, Height = 7, Fill = UI.Brush(dot), Margin = new Thickness(1, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        var text = new BrowserLabel { Text = label, Foreground = UI.Brush(color), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        header.Children.Add(text);
        var item = new MenuItem { Style = (Style)FindResource("ShelfMenuItem"), Header = header, InputGestureText = hint ?? "", IsEnabled = enabled, ToolTip = label };
        item.ToolTipOpening += (_, e) => { if (!UI.IsCut(text)) e.Handled = true; };
        AutomationProperties.SetName(item, label);
        if (check == true) AutomationProperties.SetItemStatus(item, Loc.T("已选中", "Selected"));
        item.Click += (_, e) => { e.Handled = true; CloseMenu(); act(); };
        // Another row's menu beside it closes as soon as the pointer comes onto this row.
        item.MouseEnter += (_, _) =>
        {
            if (item.Parent is ItemsControl owner)
                foreach (var other in owner.Items.OfType<MenuItem>().Where(other => other != item && other.IsSubmenuOpen)) other.IsSubmenuOpen = false;
        };
        return item;
    }
    private MenuItem Submenu(string label, string icon, IEnumerable<object> items)
    {
        var header = new DockPanel { LastChildFill = true };
        var glyph = MenuGlyph(icon, Look.Secondary); DockPanel.SetDock(glyph, System.Windows.Controls.Dock.Left); header.Children.Add(glyph);
        header.Children.Add(new BrowserLabel { Text = label, Foreground = UI.Brush(Look.Primary), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new MenuItem { Style = (Style)FindResource("ShelfMenuItem"), Header = header };
        AutomationProperties.SetName(item, label);
        foreach (var child in items) item.Items.Add(child);
        // Opens as soon as the pointer is on it, without the system's menu delay (400 ms by default).
        item.MouseEnter += (_, _) => { if (!item.IsSubmenuOpen) item.IsSubmenuOpen = true; };
        return item;
    }
    // A 14 DIP line icon drawn on a 16 grid.
    private static Path MenuGlyph(string data, string color) => new()
    {
        Data = CachedGeometry(data), Stroke = UI.Brush(color), StrokeThickness = 1.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        Width = 16, Height = 16, LayoutTransform = new ScaleTransform(.875, .875), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center
    };
    private Separator Separator() => new() { Style = (Style)FindResource("ShelfMenuSeparator") };
    private void CloseMenu()
    {
        _shelfMenuPress?.Dispose();
        _shelfMenuPress = null;
        if (_shelfMenu is { IsOpen: true } menu) menu.IsOpen = false;
    }
    // The menu's frame keeps 12 DIP around it for its shadow (ShelfResources.xaml); the offsets take that back.
    // 从按钮下方弹出时，偏移量按按钮的坐标计算，WPF 换算到屏幕时已经乘上面板的缩放；
    // 跟随鼠标弹出时，WPF 只按屏幕 DPI 换算偏移量，所以只在这种情况下乘 _scale。
    // alignRight: the menu's right edge under the button's (a button at the panel's right edge).
    private void OpenMenu(ContextMenu menu, FrameworkElement target, bool atPointer = false, bool alignRight = false)
    {
        CloseMenu();
        _shelfMenu = menu;
        menu.PlacementTarget = target;
        menu.Placement = atPointer ? PlacementMode.MousePoint : PlacementMode.Bottom;
        double scale = atPointer ? _scale : 1;
        menu.HorizontalOffset = -12 * scale;
        menu.VerticalOffset = (atPointer ? -12 : 4 - 12) * scale;
        if (alignRight && !atPointer)
        {
            // The sizes come in screen units: k turns the button's DIP into them, the panel's scale and the display's together,
            // which the menu's frame (scaled as the panel) takes too.
            menu.Placement = PlacementMode.Custom;
            menu.HorizontalOffset = menu.VerticalOffset = 0;
            menu.CustomPopupPlacementCallback = (popup, button, _) =>
            {
                double k = target.ActualWidth > 0 ? button.Width / target.ActualWidth : 1;
                return [new CustomPopupPlacement(new Point(button.Width - popup.Width + 12 * k, button.Height + (4 - 12) * k), PopupPrimaryAxis.Horizontal)];
            };
        }
        UI.Scale(menu, _scale);
        // The panel does not take the foreground, so a press in another app goes to that app and the menu never learns of it:
        // the menu would stay open, and hold the panel open with it. A press outside this app's windows closes it.
        var press = new PointerPressObserver(Dispatcher, point => { if (menu.IsOpen && !WindowsHost.OwnWindowAt(point)) menu.IsOpen = false; });
        _shelfMenuPress = press;
        menu.Closed += (_, _) =>
        {
            press.Dispose();
            if (ReferenceEquals(_shelfMenuPress, press)) _shelfMenuPress = null;
            if (ReferenceEquals(_shelfMenu, menu)) _shelfMenu = null;
            Dispatcher.BeginInvoke(() => { if (_expanded && !_pointerInside && !ShelfHolds) PointerChanged(false); });
        };
        menu.IsOpen = true;
    }

    private ContextMenu ClipMenu(ClipEntry clip)
    {
        // On one of several chosen entries, the menu acts on all of them (MainWindow.ShelfSelect.cs).
        if (_picked.Contains(clip.Id) && ShelfData.Clips.Where(c => _picked.Contains(c.Id)).ToList() is { Count: > 1 } chosen) return ClipsMenu(chosen);
        var menu = NewMenu();
        bool textual = clip.Kind != ClipKind.Image;
        menu.Items.Add(Item(Loc.T("粘贴", "Paste"), () => PasteClip(clip), MenuIcons.Paste));
        // Every text entry, as on its row and in its details.
        if (textual) menu.Items.Add(Item(Loc.T("粘贴为纯文本", "Paste as plain text"), () => PasteClip(clip, plain: true), MenuIcons.PlainText));
        menu.Items.Add(Item(Loc.T("只复制，不粘贴", "Copy only"), () => CopyClip(clip), MenuIcons.Copy));
        menu.Items.Add(Separator());
        menu.Items.Add(Item(Loc.T("查看详情", "Details"), () => OpenDetail(ShelfSide.Clipboard, clip.Id), MenuIcons.Details));
        if (textual) menu.Items.Add(Item(Loc.T("编辑…", "Edit…"), () => BeginEdit(clip.Id), MenuIcons.Edit));
        menu.Items.Add(NoteItem(clip));
        AddFiling(menu, clip);
        menu.Items.Add(Separator());
        menu.Items.Add(Item(Loc.T("删除", "Delete"), () => DeleteClips([clip]), MenuIcons.Delete, danger: true));
        return menu;
    }
    private MenuItem NoteItem(ClipEntry clip) => Item(clip.Note.Length > 0 ? Loc.T("修改备注…", "Edit note…") : Loc.T("添加备注…", "Add note…"), () => BeginNote(clip.Id), NoteData);
    // "加入常用" (or "移出常用") on its own row, and the user's categories, when there are any, in a menu beside it.
    private void AddFiling(ContextMenu menu, ClipEntry clip)
    {
        menu.Items.Add(Separator());
        bool favorite = clip.Categories.Contains(ShelfData.Favorites);
        menu.Items.Add(Item(favorite ? Loc.T("移出常用", "Remove from favorites") : Loc.T("加入常用", "Add to favorites"),
            () => SetCategory(ShelfSide.Clipboard, [clip.Id], ShelfData.Favorites, add: !favorite), StarData));
        if (FilingMenu(ShelfSide.Clipboard, [clip.Id]) is { } filing) menu.Items.Add(filing);
    }
    // "加入分类" with the user's categories, or nothing when the user has made none. An entry can be in several: a category all the
    // entries are in is checked, and choosing it takes them out of it; choosing another puts them in it as well.
    private MenuItem? FilingMenu(ShelfSide side, IReadOnlyList<Guid> ids)
    {
        var own = ShelfData.OwnCategories(side).ToList();
        if (own.Count == 0) return null;
        var lists = CategoriesOf(side, ids);
        bool All(Guid id) => lists.Count > 0 && lists.All(list => list.Contains(id));
        // The check column only when the entries are in one of these categories.
        bool inOwn = own.Any(category => All(category.Id));
        var items = own.Select(category => (object)Item(category.Name, () => SetCategory(side, ids, category.Id, add: !All(category.Id)),
            check: inOwn ? All(category.Id) : null, dot: category.Color)).ToList();
        return Submenu(Loc.T("加入分类", "Add to category"), MenuIcons.Category, items);
    }
    private ContextMenu FileMenu(TransferFile file)
    {
        var menu = NewMenu();
        if (!ShelfFiles.Exists(file.Path))
        {
            menu.Items.Add(Item(Loc.T("查看详情", "Details"), () => OpenDetail(ShelfSide.Files, file.Id), MenuIcons.Details));
            if (FilingMenu(ShelfSide.Files, [file.Id]) is { } lost) menu.Items.Add(lost);
            menu.Items.Add(Separator());
            menu.Items.Add(Item(Loc.T("移除", "Remove"), () => RemoveFiles([file]), MenuIcons.Remove));
            return menu;
        }
        var files = _picked.Contains(file.Id) && _picked.Count > 1 ? ShelfData.Files.Where(f => _picked.Contains(f.Id)).ToList() : [file];
        bool many = files.Count > 1;
        menu.Items.Add(Item(many ? Loc.T($"粘贴所选 {files.Count} 项", $"Paste {files.Count} files") : Loc.T("粘贴", "Paste"),
            () => PasteFiles(files), MenuIcons.Paste));
        AddShareMenu(menu, files);
        if (!many)
        {
            menu.Items.Add(Item(Loc.T("打开", "Open"), () => OpenFile(file.Path), MenuIcons.Open));
            menu.Items.Add(Item(Loc.T("在文件夹中显示", "Show in folder"), () => ShowInFolder(file.Path), MenuIcons.Folder));
            menu.Items.Add(Item(Loc.T("复制路径", "Copy path"), () => CopyPath(file), MenuIcons.FilePath));
            menu.Items.Add(Separator());
            menu.Items.Add(Item(Loc.T("查看详情", "Details"), () => OpenDetail(ShelfSide.Files, file.Id), MenuIcons.Details));
        }
        if (FilingMenu(ShelfSide.Files, files.Select(f => f.Id).ToList()) is { } filing) { if (many) menu.Items.Add(Separator()); menu.Items.Add(filing); }
        menu.Items.Add(Separator());
        AddRemoval(menu, files);
        return menu;
    }
    // The details' "分类": every category, "常用" too, those the entry is in checked; choosing one puts it in or takes it out.
    // "无" takes it out of all of them.
    private ContextMenu CategoryChoices(ShelfSide side, IReadOnlyList<Guid> ids)
    {
        var menu = NewMenu();
        var lists = CategoriesOf(side, ids);
        bool In(Guid id) => lists.Count > 0 && lists.All(list => list.Contains(id));
        menu.Items.Add(Item(Loc.T("无", "None"), () => { foreach (var list in lists) list.Clear(); _app.Shelf.Edited(); }, check: lists.All(list => list.Count == 0)));
        foreach (var category in ShelfData.Categories(side))
            menu.Items.Add(category.Id == ShelfData.Favorites
                ? Item(Shelf.CategoryName(category), () => SetCategory(side, ids, category.Id, add: !In(category.Id)), check: In(category.Id), star: true)
                : Item(category.Name, () => SetCategory(side, ids, category.Id, add: !In(category.Id)), check: In(category.Id), dot: category.Color));
        return menu;
    }
    // The user's categories, with their counts, when they do not fit beside "全部" and "常用".
    private ContextMenu CategoryListMenu(ShelfSide side, bool all = false)
    {
        var menu = NewMenu();
        var selected = side == ShelfSide.Clipboard ? _clipTab : _fileTab;
        string Number(Guid id) => (side == ShelfSide.Clipboard ? ShelfData.Clips.Count(c => c.Categories.Contains(id)) : ShelfData.Files.Count(f => f.Categories.Contains(id))).ToString(CultureInfo.InvariantCulture);
        void Choose(Guid? id) => ChooseShelfTab(side, id);
        // The check column only when one of them is the one shown, so the menu has no empty column at its left.
        var own = ShelfData.OwnCategories(side).ToList();
        bool chosen = all || own.Any(category => category.Id == selected);
        if (all) menu.Items.Add(Item(Loc.T("全部", "All"), () => Choose(null), check: selected is null));
        foreach (var category in own)
            menu.Items.Add(Item(category.Name, () => Choose(category.Id), hint: Number(category.Id), check: chosen ? selected == category.Id : null, dot: category.Color));
        return menu;
    }
}
