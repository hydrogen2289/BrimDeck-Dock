using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The chosen day: its events as a list or as blocks on a time line, its to-dos, its note; the add bar under them; the editor over
// them; and what is typed in any of them.
internal sealed partial class PlannerPage
{
    private ScrollViewer? _eventScroll, _todoScroll, _blockScroll;
    private double _eventOffset, _todoOffset;
    // The minute of the day at the top of the time line; null until the view opens for a day. It opens an hour before the day's
    // first timed event, at 8:00 without one, today as any other day (AgendaCalendar.OpeningMinute); the "now" line shows the time.
    private double? _blockMinute;
    // While the page puts its rows back, moves of its scroll positions and focus are its own.
    private bool _rebuilding;
    // A press on the panel is under way (PressedAt to Released), and contents changed meanwhile wait for its end (Show). Drawn
    // during the press, they replaced the button pressed, and its release clicked nothing: a press on "待办" after typing in the
    // note saved the note, the saved note drew the page again, and the switch took a second press.
    private bool _pressing, _showAfterPress;
    // The list or blocks choice the add row's switch was last drawn for: drawn for the other, its fill glides over.
    private bool? _blocksDrawn;

    // The editor (AgendaEditor) over the day's column, or over the whole page where the month is above or the page is low, and what
    // it is for: "new", "event:<id>", "todo:<id>" (a to-do opened whole) or "convert:<id>" (a to-do becoming an event). For an
    // event, the day the time of it that was opened starts on (a repeating event's "只删除这一次" deletes that one).
    // _closing: an editor shrinking back to its row, taken away when it is done.
    private AgendaEditor? _editor;
    private string? _editorFor;
    private DateOnly _editorTime;
    private AgendaEditor? _closing;
    // The rows drawn last, by the Id of their event or to-do: where the editor grows from and shrinks back to.
    private readonly Dictionary<string, FrameworkElement> _rows = new(StringComparer.Ordinal);
    // A to-do whose words are being changed, in its box.
    private string? _editingTodo;
    private TextBox? _todoEdit;
    // The to-do bar: its box, the day button at its end and the day it adds to (the day shown, until another is picked there).
    private Border? _todoBar;
    private TextBox? _todoInput;
    private AgendaDayChip? _addChip;
    private DateOnly? _addDay;
    private bool _addDayPicked;
    private DateOnly? AddDay => _addDayPicked ? _addDay : _day;
    // The month a to-do's "改日期" opens, and the to-do it is open for.
    private AgendaDatePopup? _dayPopup;
    private string? _dayFor;
    // The note: one editor for the page (NoteEditor), holding the day it was filled for and the note as it was filled; what was typed
    // or changed is saved a moment after the typing stops.
    private Grid? _noteHost;
    private NoteEditor? _noteEditor;
    private FrameworkElement? _noteHint;
    private DateOnly? _noteDay;
    private AgendaNote? _noteLoaded;
    private bool _noteDirty;
    // Typing in the note where the week is over it (AgendaLayout.Narrow): the week folds away and the head shows the day and "完成".
    private bool _noteTyping;
    private readonly System.Windows.Threading.DispatcherTimer _noteSave;
    private static readonly TimeSpan NoteDelay = TimeSpan.FromSeconds(.8);

    // Each block counts at least this long when the blocks are put in columns: at the lowest hour, a block of PlannerTimeline.MinBlock
    // is an hour high, and a shorter event before another one would lie over it.
    private static readonly TimeSpan BlockSpan = TimeSpan.FromMinutes(Math.Ceiling(PlannerTimeline.MinBlock * 60 / AgendaCalendar.MinHourHeight));

    // ---- What the panel asks ----

    // The page holds the panel open while a month of it is open, and while the user types in it (the panel has the foreground).
    public bool Holds(bool active) => _dayPopup?.IsOpen == true || _addChip?.Popup.IsOpen == true || _editor?.PopupOpen == true
        || active && (_editor is not null || _editingTodo is not null || IsKeyboardFocusWithin);

    // Esc leaves a month, the editor, a to-do's words and the typing, in that order, before it closes the panel.
    public bool Escape()
    {
        if (_dayPopup?.IsOpen == true) { _dayPopup.Close(); return true; }
        if (_addChip?.Popup.IsOpen == true) { _addChip.Popup.Close(); return true; }
        if (_editor?.PopupOpen == true) { _editor.ClosePopups(); return true; }
        if (_editor is not null) { CloseEditor(null); return true; }
        if (_editingTodo is not null && _todoEdit is { } box)
        {
            _editingTodo = null; _todoEdit = null;
            Detach(box);
            _deck.AgendaEndTyping();
            Show();
            return true;
        }
        if (IsKeyboardFocusWithin) { SaveNote(); _deck.AgendaEndTyping(); Keyboard.ClearFocus(); return true; }
        return false;
    }

    // A press on the panel outside the box being typed in: what was typed is kept and the keyboard goes back to where it came from.
    // A press in another of the page's boxes is the typing's own. A press elsewhere in the editor takes the keyboard from its box but
    // leaves it with the panel, so the editor and the panel stay open.
    public void PressedAt(object? source)
    {
        _pressing = true;
        if (!IsKeyboardFocusWithin || source is not DependencyObject pressed) return;
        for (var node = pressed; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is TextBoxBase && AgendaDraw.Within(node, this)) return;
        if (_editor is { } editor && AgendaDraw.Within(pressed, editor)) { Keyboard.ClearFocus(); return; }
        SaveNote();
        CommitTodo();
        _deck.AgendaEndTyping();
        Keyboard.ClearFocus();
    }

    // The press is over (released on the panel, or the pointer left it with nothing held): contents that waited for it are drawn,
    // after the release has clicked what was pressed.
    public void Released()
    {
        _pressing = false;
        if (!_showAfterPress) return;
        _showAfterPress = false;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => { if (IsVisible) Show(); });
    }

    // The panel leaves the page or closes, or the user goes to another window: what was typed is kept.
    public void Flush() { SaveNote(); CommitTodo(); }

    public void Closed()
    {
        Flush();
        _dayPopup?.Close(); _addChip?.Popup.Close();
        bool hadTransient = _editor is not null || _marked is not null;
        // The editor goes without saving, as Esc takes it; the page is drawn again when the panel opens if transient state cleared.
        if (_editor is not null) { PlannerTrace.FormClosed("the panel closed"); DropEditor(); }
        Finish();
        _marked = null; _markTimer.Stop();
        if (hadTransient) { _shownKey = ""; _blocksFast = null; }
    }

    private static void Detach(FrameworkElement? element)
    {
        switch (element?.Parent)
        {
            case Panel panel: panel.Children.Remove(element); break;
            case Decorator decorator: decorator.Child = null; break;
            case ContentControl content: content.Content = null; break;
        }
    }

    // Another theme or language: the kept parts drew their colors and words from the old one, so they are made anew, with what was
    // typed in them kept (the note saved, a to-do's words kept, the to-do box's words carried over). An open editor closes.
    private void Restyle()
    {
        SaveNote();
        CommitTodo();
        _dayPopup?.Close(); _dayPopup = null;
        if (_editor is not null) DropEditor();
        Finish();
        string typed = _todoInput?.Text ?? "";
        _addChip?.Popup.Close();
        Detach(_todoBar); Detach(_noteHost);
        _todoBar = null; _todoInput = null; _addChip = null;
        _noteHost = null; _noteEditor = null; _noteHint = null; _noteDay = null; _noteLoaded = null; _noteFull = null;
        if (typed.Length > 0) { TodoBar(); _todoInput!.Text = typed; }
        _eventScroll = _todoScroll = _blockScroll = null;
        _blocksFast = null;
    }

    // The frame is built again: the kept parts leave the old one (the editor goes back over the new one, PlaceEditor).
    private void DetachTyping()
    {
        Detach(_editor); Detach(_todoBar); Detach(_noteHost); Detach(_todoEdit);
        Finish();
    }

    // ---- The body and the foot ----

    private void ShowBody(string baseKey, DateTime now)
    {
        _rows.Clear();
        _blocksFast = null;
        FrameworkElement content = _view switch
        {
            AgendaView.Todos => TodoList(),
            AgendaView.Note => NoteView(),
            _ => _blocks ? Blocks(baseKey, now) : EventList(now)
        };
        if (!ReferenceEquals(_body.Child, content)) { _rebuilding = true; try { _body.Child = content; } finally { _rebuilding = false; } }
    }

    private void ShowFooter()
    {
        FrameworkElement? foot = _view switch { AgendaView.Events => AddRow(), AgendaView.Todos => TodoBar(), _ => null };
        _footer.Visibility = foot is null ? Visibility.Collapsed : Visibility.Visible;
        if (!ReferenceEquals(_footer.Child, foot)) { _rebuilding = true; try { Detach(foot); _footer.Child = foot; } finally { _rebuilding = false; } }
        PlaceEditor();
    }

    private ScrollViewer NewScroll(Action<double> remember)
    {
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false,
            PanningMode = PanningMode.VerticalOnly, Background = Brushes.Transparent
        };
        NoticeFade.Foot(scroll, 18);
        // A day's list or to-dos with nothing to scroll let the wheel through to the panel (the pages or the volume).
        MainWindow.PassWheel(scroll);
        scroll.ScrollChanged += (_, e) => { if (!_rebuilding && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) remember(scroll.VerticalOffset); };
        return scroll;
    }

    // Puts the rows in and scrolls back to where the list was, keeping the focus of a box among them.
    private void Fill(ScrollViewer scroll, FrameworkElement content, double offset) => Fill(scroll, content, () => offset);

    // offset is asked for once the view is laid out: the block view's offset depends on the hour's height its layout fits.
    private void Fill(ScrollViewer scroll, FrameworkElement content, Func<double> offset)
    {
        var focused = Keyboard.FocusedElement as UIElement;
        bool within = focused is not null && AgendaDraw.Within(focused, scroll);
        _rebuilding = true;
        try
        {
            scroll.Content = content;
            if (within && focused is not null && AgendaDraw.Within(focused, content)) focused.Focus();
            if (offset() > 0 && scroll.IsLoaded) { scroll.UpdateLayout(); scroll.ScrollToVerticalOffset(offset()); }
            else if (offset() > 0) scroll.Loaded += Restore;
        }
        finally { _rebuilding = false; }
        void Restore(object sender, RoutedEventArgs e) { scroll.Loaded -= Restore; scroll.ScrollToVerticalOffset(offset()); }
    }

    private TextBlock Empty(string text)
    {
        var line = AgendaDraw.Words(text, 12, 18, Look.Tertiary);
        line.Margin = new Thickness(RowInset, 4, 0, 4);
        return line;
    }

    // How far a row's contents stand in from its fill, which reaches the column's edges: the to-do's box under the add bar's plus.
    private const double RowInset = 8;

    // ---- Events as a list ----

    private FrameworkElement EventList(DateTime now)
    {
        var scroll = _eventScroll ??= NewScroll(offset => _eventOffset = offset);
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var segments = Book.Segments(_day);
        if (segments.Count == 0) list.Children.Add(Empty(Loc.T("没有日程", "No events")));
        foreach (var segment in segments) list.Children.Add(EventRow(segment, now));
        Fill(scroll, list, _eventOffset);
        return scroll;
    }

    // An event's row: its times (or "全天"), the bar, its title and one line of what else there is to say (its body's first line
    // among it). Ended ones are grey. A click opens the editor on it.
    private FrameworkElement EventRow(AgendaSegment segment, DateTime now)
    {
        var item = segment.Event;
        bool past = AgendaQuery.Phase(segment, now) == AgendaPhase.Past, marked = _marked == item.Id, editing = _editorFor == "event:" + item.Id;
        var grid = new Grid();
        foreach (var width in new[] { 36.0, 8, 2, 8 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        if (segment.AllDay)
        {
            var all = AgendaDraw.Words(Loc.T("全天", "All day"), Loc.IsEnglish ? 10.5 : 12, 17, Look.Secondary);
            all.TextAlignment = TextAlignment.Right; all.TextTrimming = TextTrimming.None;
            grid.Children.Add(all);
        }
        else
        {
            var start = AgendaDraw.Words(AgendaText.Clock(segment.Start, segment.Day), 12, 17, past ? Look.Secondary : Look.Primary);
            var end = AgendaDraw.Words(AgendaText.Clock(segment.End, segment.Day), 11, 15, Look.Tertiary);
            start.TextAlignment = TextAlignment.Right; end.TextAlignment = TextAlignment.Right;
            grid.Children.Add(new StackPanel { Children = { start, end } });
        }
        var bar = new Border { Width = 2, CornerRadius = new CornerRadius(1), Background = UI.Brush(past ? Look.Track : Look.Accent) };
        Grid.SetColumn(bar, 2); grid.Children.Add(bar);
        var text = new StackPanel();
        text.Children.Add(AgendaDraw.Words(item.Title, 12.5, 17, past ? Look.Secondary : Look.Primary, past ? null : FontWeights.SemiBold));
        var phase = AgendaQuery.Phase(segment, now);
        string? status = AgendaText.Status(segment, now);
        string? repeat = AgendaText.Repeat(item);
        // The reminder, while it is still to come for this time of the event.
        string? remind = item.RemindAt > now ? AgendaReminders.Text(item.Remind, item.AllDay) : null;
        string? body = item.Detail is { } detail ? NoticeText.Summary(detail) : null;
        if (Second(item.Source, [repeat, body], status, phase == AgendaPhase.Ongoing && segment.Day == Today, marked, 11.5, 15, Look.Secondary, remind) is { } second) text.Children.Add(second);
        Grid.SetColumn(text, 4); grid.Children.Add(text);

        string rest = marked ? AgendaDraw.Tint(Look.Accent, .16) : editing ? Look.Fill : "#00000000";
        var row = new Border { Padding = new Thickness(RowInset, 5, RowInset, 5), CornerRadius = new CornerRadius(Look.Corner(8)), Background = UI.Brush(rest), Child = grid, Cursor = Cursors.Hand };
        Hover(row, rest);
        row.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenEvent(item, row); };
        AutomationProperties.SetName(row, item.Title + " " + (segment.AllDay ? Loc.T("全天", "All day") : AgendaText.Times(segment)));
        _rows[item.Id] = row;
        if (marked) RevealMarked(row);
        return row;
    }

    private void Hover(Border row, string rest)
    {
        Feedback.SetOwnHover(row, true);
        row.MouseEnter += (_, _) => row.Background = UI.Brush(Look.Hex("hover"));
        row.MouseLeave += (_, _) => row.Background = UI.Brush(rest);
    }

    // The second line: the source (its application's icon and "Outlook · 王敏", which opens the notice while it is kept), the other
    // words, the status (in the reminder color while the event is under way), the reminder (a bell in the reminder color and "提前 15 分钟") and
    // "刚加入". Null when there is nothing to say. The source and the words, which may be long (an event's body), are cut with "…"
    // when the line is short of room; the status, the reminder and "刚加入" follow them whole (PlannerLeadTail). In one line cut by
    // the TextBlock alone the bell, an element among the words, was still drawn when its words were cut, over the "…".
    private FrameworkElement? Second(AgendaSource? source, IEnumerable<string?> words, string? status, bool live, bool marked, double size, double line, string color, string? remind = null)
    {
        var lead = AgendaDraw.Words("", size, line, color);
        bool any = false;
        void Space() { if (any) lead.Inlines.Add(new Run(" · ")); any = true; }
        if (source is not null)
        {
            var icon = _deck.AgendaSourceIcon(source, 14);
            icon.Margin = new Thickness(0, 0, 5, 0);
            lead.Inlines.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
            var run = new Run(AgendaText.Source(source));
            if (_deck.AgendaNoticeKept(source.NoticeId))
            {
                run.Cursor = Cursors.Hand;
                run.MouseEnter += (_, _) => run.TextDecorations = TextDecorations.Underline;
                run.MouseLeave += (_, _) => run.TextDecorations = null;
                run.MouseLeftButtonDown += (_, e) => e.Handled = true;
                run.MouseLeftButtonUp += (_, e) => { e.Handled = true; Flush(); _deck.AgendaOpenNotice(source.NoticeId); };
                run.ToolTip = Loc.T("查看这条通知", "Show this notice");
            }
            lead.Inlines.Add(run);
            any = true;
        }
        foreach (var word in words) if (!string.IsNullOrWhiteSpace(word)) { Space(); lead.Inlines.Add(new Run(word.Trim())); }
        var block = AgendaDraw.Words("", size, line, color);
        bool tail = false;
        void Gap() { if (any || tail) block.Inlines.Add(new Run(" · ")); tail = true; }
        if (status is not null) { Gap(); block.Inlines.Add(new Run(status) { Foreground = live ? UI.Brush(Look.Reminder) : block.Foreground }); }
        if (remind is not null)
        {
            Gap();
            // The bell stands on the baseline and is lowered until the middle of its drawing (11.5 of its 24 units) is at the middle
            // of the words' ink (InkRise). BaselineAlignment.Center centres it on the font's line box instead, which left it a pixel
            // or more above the words.
            double bellSize = size - 0.5;
            var bell = AgendaDraw.Icon(AgendaRemindField.BellIcon, bellSize, Look.Reminder);
            bell.Margin = new Thickness(0, 0, 3, 0);
            bell.RenderTransform = new TranslateTransform(0, bellSize * (24 - 11.5) / 24 - Fonts.InkRise * size);
            block.Inlines.Add(new InlineUIContainer(bell) { BaselineAlignment = BaselineAlignment.Baseline });
            block.Inlines.Add(new Run(remind));
        }
        if (marked) { Gap(); block.Inlines.Add(new Run(Loc.T("刚加入", "Just added"))); }
        if (!tail) return any ? lead : null;
        if (!any) return block;
        return new PlannerLeadTail { ClipToBounds = true, Children = { lead, block } };
    }

    // ---- Events as blocks ----

    private static string BlocksState(IReadOnlyList<AgendaSegment> segments, DateTime now)
        => string.Join(';', segments.Where(segment => !segment.AllDay).Select(segment => ((int)AgendaQuery.Phase(segment, now)) + ":" + AgendaText.Left(segment, now)));

    private FrameworkElement Blocks(string baseKey, DateTime now)
    {
        var segments = Book.Segments(_day);
        if (_day == Today) _blocksFast = (baseKey, BlocksState(segments, now));
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        var whole = segments.Where(segment => segment.AllDay).ToList();
        if (whole.Count > 0)
        {
            // The all-day events and the whole days of longer ones, in one row over the time line; as many as fit.
            var chips = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var segment in whole)
            {
                var item = segment.Event;
                bool marked = _marked == item.Id;
                string words = segment.MultiDay ? $"{item.Title} · {AgendaText.DayOf(segment)}" : item.Title;
                var label = AgendaDraw.Words(words, 11.5, 18, Look.Primary);
                label.VerticalAlignment = VerticalAlignment.Center;
                var chip = new Border
                {
                    Height = 20, CornerRadius = new CornerRadius(Look.Corner(6)), Padding = new Thickness(8, 0, 8, 0), MaxWidth = 280, Margin = new Thickness(0, 0, 6, 0),
                    Background = UI.Brush(AgendaDraw.Tint(Look.Accent, marked ? .32 : .2)), BorderBrush = UI.Brush(Look.Accent), BorderThickness = new Thickness(2, 0, 0, 0), Child = label, Cursor = Cursors.Hand
                };
                chip.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenEvent(item, chip); };
                AutomationProperties.SetName(chip, words);
                chips.Children.Add(chip);
            }
            grid.Children.Add(new Border { Height = 20, ClipToBounds = true, Child = chips, Margin = new Thickness(0, 0, 0, 6) });
        }
        var scroll = _blockScroll ??= BlockScroll();
        // Until the view has been laid out it has no height, and the hour is the highest; the view's first size fits it (BlockScroll).
        var line = new PlannerTimeline { Hour = AgendaCalendar.HourHeightFor(scroll.ActualHeight) };
        for (int hour = 0; hour <= 24; hour++)
        {
            line.Add(new Border { Height = 1, Background = UI.Brush(Look.Hairline) }, new(PlannerTimeline.Kind.Line, hour * 60, hour * 60));
            var label = AgendaDraw.Words($"{hour:00}:00", 10.5, 12, Look.Tertiary);
            label.TextAlignment = TextAlignment.Right;
            line.Add(label, new(PlannerTimeline.Kind.Label, hour * 60, hour * 60));
        }
        if (_day == Today)
        {
            double minute = now.TimeOfDay.TotalMinutes;
            var mark = new Grid { Height = 6, IsHitTestVisible = false };
            mark.Children.Add(new Border { Height = 1.5, Background = UI.Brush(Look.Hex("danger")), VerticalAlignment = VerticalAlignment.Center });
            mark.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = UI.Brush(Look.Hex("danger")), HorizontalAlignment = HorizontalAlignment.Left });
            line.Add(mark, new(PlannerTimeline.Kind.Now, minute, minute));
        }
        foreach (var placement in AgendaQuery.Columns(segments, BlockSpan)) line.Add(Block(placement.Segment, now), Slot(placement));
        _blockMinute ??= AgendaCalendar.OpeningMinute(segments);
        Grid.SetRow(scroll, 1);
        _rebuilding = true;
        try { Detach(scroll); grid.Children.Add(scroll); } finally { _rebuilding = false; }
        // Asked for when the view scrolls, after its first layout has fitted the hour.
        Fill(scroll, line, () => _blockMinute is { } top ? line.OffsetOf(top) : 0);
        return grid;
    }

    // The block view's scroll: the hour's height follows the height the view has (AgendaCalendar.HourHeightFor), on its first layout
    // and on every resize of the panel, and the view keeps the same minute at its top.
    private ScrollViewer BlockScroll()
    {
        var scroll = NewScroll(offset => { if (_blockScroll?.Content is PlannerTimeline line) _blockMinute = line.MinuteAt(offset); });
        scroll.SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged || scroll.Content is not PlannerTimeline line) return;
            double hour = AgendaCalendar.HourHeightFor(scroll.ActualHeight);
            if (hour == line.Hour) return;
            line.Hour = hour;
            if (_blockMinute is { } top) scroll.ScrollToVerticalOffset(line.OffsetOf(top));
        };
        return scroll;
    }

    // The block's minutes of the day; one shorter than half an hour is drawn as long as half an hour.
    private static PlannerTimeline.Slot Slot(AgendaPlacement placement)
    {
        var segment = placement.Segment;
        double from = (segment.Start - AgendaTime.Midnight(segment.Day)).TotalMinutes, to = (segment.End - AgendaTime.Midnight(segment.Day)).TotalMinutes;
        return new(PlannerTimeline.Kind.Block, from, Math.Max(to, from + 30), placement.Column, placement.Columns);
    }

    // A block: its title and times on two lines, on one where it is too low for two (PlannerBlockWords); ended ones faint.
    private FrameworkElement Block(AgendaSegment segment, DateTime now)
    {
        var item = segment.Event;
        bool past = AgendaQuery.Phase(segment, now) == AgendaPhase.Past, marked = _marked == item.Id;
        string surface = Look.Hex("surface");
        string rest = AgendaDraw.Mix(surface, Look.Accent, past ? .14 : marked ? .45 : .3), over = AgendaDraw.Mix(surface, Look.Accent, past ? .2 : marked ? .5 : .38);
        string title = past ? Look.Secondary : Look.Primary;
        var times = AgendaText.Times(segment);
        if (AgendaText.Left(segment, now) is { } left) times += " · " + left;
        if (marked) times += " · " + Loc.T("刚加入", "Just added");
        var name = AgendaDraw.Words(item.Title, 11.5, 15, title, FontWeights.SemiBold);
        var when = AgendaDraw.Words(times, 11, 14, Look.Secondary);
        var two = new StackPanel { Margin = new Thickness(0, 1, 0, 0), Children = { name, when } };
        // One line fits the lowest block (PlannerTimeline.MinBlock).
        var one = AgendaDraw.Words("", 11.5, 14, title, FontWeights.SemiBold);
        one.Inlines.Add(new Run(item.Title));
        one.Inlines.Add(new Run(" " + times) { FontSize = 11, FontWeight = FontWeights.Normal, Foreground = UI.Brush(Look.Secondary) });
        one.VerticalAlignment = VerticalAlignment.Center;
        var content = new PlannerBlockWords(two, one);
        var block = new Border
        {
            CornerRadius = new CornerRadius(Look.Corner(5)), Background = UI.Brush(rest), BorderBrush = UI.Brush(past ? AgendaDraw.Tint(Look.Accent, .5) : Look.Accent),
            BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(6, 0, 6, 0), Child = content, ClipToBounds = true, Cursor = Cursors.Hand
        };
        Feedback.SetOwnHover(block, true);
        block.MouseEnter += (_, _) => block.Background = UI.Brush(over);
        block.MouseLeave += (_, _) => block.Background = UI.Brush(rest);
        block.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenEvent(item, block); };
        _rows[item.Id] = block;
        AutomationProperties.SetName(block, item.Title + " " + times);
        if (marked) RevealMarked(block);
        return block;
    }

    // ---- The add bar and the event form ----

    private FrameworkElement AddRow()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var plus = AgendaDraw.CentredIcon(AgendaDraw.Plus, 13, Look.Tertiary);
        var words = AgendaDraw.Label(Loc.T("添加日程", "Add event"), 12, Look.Tertiary);
        words.Margin = new Thickness(8, 0, 0, 0);
        var add = AgendaDraw.Face(Look, new StackPanel { Orientation = Orientation.Horizontal, Children = { plus, words } }, Loc.T("添加日程", "Add event"), () => OpenEvent(null, _footer), 28, 8, new Thickness(8, 0, 8, 0), Look.Fill);
        AgendaDraw.Fit(add, words, 28);
        add.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ((Border)add.Content).HorizontalAlignment = HorizontalAlignment.Stretch;
        grid.Children.Add(add);
        var segments = new List<Button>();
        foreach (var (blocks, data, name) in new[] { (false, "M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01", Loc.T("列表", "List")), (true, "M4 4h6v7H4zM14 8h6v9h-6zM4 15h6v5H4z", Loc.T("方块", "Blocks")) })
        {
            bool on = blocks == _blocks;
            var icon = AgendaDraw.CentredIcon(data, 13, on ? Look.Primary : Look.Secondary);
            bool choice = blocks;
            var button = AgendaDraw.Segment(Look, icon, name, on, () => SetBlocks(choice), bright => ((Path)((Canvas)icon.Child).Children[0]).Stroke = UI.Brush(bright ? Look.Primary : Look.Secondary),
                24, new Thickness(7, 0, 7, 0));
            segments.Add(button);
        }
        // Two pixels of track around 24 high segments: as tall as the add bar beside it. Drawn for the other choice than last
        // time, the fill glides over.
        int? from = _blocksDrawn is { } drawn && drawn != _blocks ? (drawn ? 1 : 0) : null;
        _blocksDrawn = _blocks;
        var group = AgendaDraw.Segments(Look, segments, _blocks ? 1 : 0, from, Soft.For(_deck.PanelSettings));
        group.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(group, 1);
        grid.Children.Add(group);
        return grid;
    }

    // ---- The editor ----

    // An event in the editor: empty for a new one, filled for an event (with "删除"). item may be one time of a repeating event
    // (AgendaEvent.Occurrence): the editor then shows the series, its first time and how it repeats, and a change applies to every
    // time of it. from: what was clicked (a row, a block, the add bar), where the editor grows from.
    private void OpenEvent(AgendaEvent? item, FrameworkElement from)
    {
        var series = item is null ? null : Book.FindEvent(item.Id) ?? item;
        var editor = NewEditor(AgendaEditor.Kind.Event, item is null ? Loc.T("新建日程", "New event") : Loc.T("编辑日程", "Edit event"),
            item is null ? Loc.T("添加", "Add") : Loc.T("保存", "Save"), delete: item is not null, convert: false, series?.Source);
        if (series is not null)
        {
            editor.FillEvent(series.Title, series.Detail, series.Start, series.End, series.AllDay, series.Repeat, series.Remind);
            _editorTime = item!.FirstDay;
            editor.Series = series.Repeats;
            editor.SeriesHasEarlier = series.OccursBefore(_editorTime);
        }
        else
        {
            // A new event lasts and reminds as the settings say (AgendaEventMinutes, AgendaRemindTimed).
            var habits = AgendaCenter.Habits;
            var start = AgendaCalendar.NewEventStart(_day, Now);
            editor.FillEvent("", null, start, AgendaCalendar.NewEventEnd(start, habits.AgendaEventMinutes), false, AgendaRepeat.None, habits.AgendaRemind(false));
        }
        Open(editor, item is null ? "new" : "event:" + item.Id, from, select: false);
    }

    // A to-do opened whole ("展开"), for words longer than its row: its day, "转为日程" and its words, which take the column.
    private void OpenTodo(AgendaTodo todo, FrameworkElement from)
    {
        var editor = NewEditor(AgendaEditor.Kind.Todo, Loc.T("编辑待办", "Edit to-do"), Loc.T("保存", "Save"), delete: true, convert: true, todo.Source);
        editor.FillTodo(todo.Text, todo.Day);
        string id = todo.Id;
        editor.Converting += () => { if (Book.FindTodo(id) is { } kept) Convert(kept, editor.TodoText, editor.Todo is { } typed ? typed.Day : kept.Day, null); };
        Open(editor, "todo:" + id, from, select: false);
    }

    // "转为日程": the to-do's words as a new event's (NoticeAgenda.Untitled: whole as the title when short enough; else the title is
    // for the user to choose, offered selected, and the words stay whole as the body), on its day (the day shown for one of "长期")
    // at a new event's time. Saved, the to-do is gone and the event is marked among its day's events; cancelled, nothing changes.
    // from: the row it was asked on; null from the to-do's editor, which the event's takes the place of.
    private void Convert(AgendaTodo todo, string text, DateOnly? day, FrameworkElement? from)
    {
        var words = NoticeAgenda.Untitled(text);
        var editor = NewEditor(AgendaEditor.Kind.Event, Loc.T("转为日程", "Make it an event"), Loc.T("转为日程", "Make it an event"), delete: false, convert: false, todo.Source);
        var habits = AgendaCenter.Habits;
        var start = AgendaCalendar.NewEventStart(day ?? _day, Now);
        editor.FillEvent(words.Title, words.Body, start, AgendaCalendar.NewEventEnd(start, habits.AgendaEventMinutes), false, AgendaRepeat.None, habits.AgendaRemind(false));
        Open(editor, "convert:" + todo.Id, from, select: words.Confirm);
    }

    private AgendaEditor NewEditor(AgendaEditor.Kind kind, string heading, string submit, bool delete, bool convert, AgendaSource? source)
        => new(Look, _deck.AgendaKeyboard, () => Today, kind, heading, submit, submit, delete, convert, source is null ? null : () => SourceLine(source));

    // "来自 QQ · 小周" with the application's icon: where an item added from a notice came from.
    private FrameworkElement SourceLine(AgendaSource source)
    {
        var line = AgendaDraw.Words("", 11.5, 16, Look.Tertiary);
        var icon = _deck.AgendaSourceIcon(source, 13);
        icon.Margin = new Thickness(0, 0, 5, 0);
        line.Inlines.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
        line.Inlines.Add(new Run(Loc.T("来自 ", "From ") + AgendaText.Source(source)));
        return line;
    }

    // Puts the editor over the page and grows it from where it was opened. select: the title's words are selected for the user to
    // keep or replace (a title taken from words too long to be one).
    private void Open(AgendaEditor editor, string what, FrameworkElement? from, bool select)
    {
        CommitTodo();
        _dayPopup?.Close();
        var origin = from is not null && from.IsVisible && AgendaDraw.Within(from, this) ? Bounds(from) : Rect.Empty;
        if (_editor is not null) DropEditor();
        Finish();
        editor.Submitted += () => SubmitEditor(editor);
        editor.Cancelled += () => { if (ReferenceEquals(_editor, editor)) CloseEditor(null); };
        editor.Deleted += scope => DeleteEditor(editor, scope);
        _editor = editor; _editorFor = what;
        if (Look.Translucent)
        {
            editor.Swept += CutUnderEditorSoon;
            editor.SizeChanged += (_, _) => CutUnderEditorSoon();
        }
        PlannerTrace.FormOpened(what);
        PlaceEditor();
        editor.Grow(() => InEditor(editor, origin), !origin.IsEmpty && Soft.For(_deck.PanelSettings));
        Show(force: true);
        editor.FocusText(_deck.AgendaBeginTyping, select);
    }

    // The editor over the day's column where the month is beside it, over the whole page where it is above or the page is low; and
    // one shrinking back over its rows the same way.
    private void PlaceEditor()
    {
        foreach (var each in new[] { _editor, _closing })
        {
            if (each is null) continue;
            if (!ReferenceEquals(each.Parent, this)) { Detach(each); Children.Add(each); }
            Panel.SetZIndex(each, 10);
            bool beside = _layout == AgendaLayout.Wide && ColumnDefinitions.Count == 3;
            Grid.SetColumn(each, beside ? 2 : 0);
            Grid.SetColumnSpan(each, beside ? 1 : Math.Max(1, ColumnDefinitions.Count));
        }
        // The page's children may have been made again for another layout.
        if (Look.Translucent && (_editor ?? _closing) is not null) CutUnderEditorSoon();
    }

    private Rect Bounds(FrameworkElement element) => element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize));

    // A rectangle of the page in the editor's own coordinates.
    private Rect InEditor(AgendaEditor editor, Rect rect)
    {
        if (rect.IsEmpty || !editor.IsVisible) return Rect.Empty;
        var at = editor.TranslatePoint(new Point(), this);
        return new Rect(rect.X - at.X, rect.Y - at.Y, rect.Width, rect.Height);
    }

    private void SubmitEditor(AgendaEditor editor)
    {
        if (!ReferenceEquals(_editor, editor) || _editorFor is not { } what) return;
        var now = Now;
        string? saved = null;
        if (editor.Showing == AgendaEditor.Kind.Todo)
        {
            if (editor.Todo is not { } todo || !what.StartsWith("todo:", StringComparison.Ordinal)) return;
            string id = what[5..];
            Book.SetTodoText(id, todo.Text);
            Book.SetTodoDay(id, todo.Day);
            saved = id;
        }
        else
        {
            if (editor.Event is not { } value) return;
            if (what.StartsWith("event:", StringComparison.Ordinal))
            {
                string id = what[6..];
                saved = (Book.UpdateEvent(id, value.Title, value.Start, value.End, value.AllDay, value.Body, value.Repeat, value.Remind)
                    ?? Book.AddEvent(value.Title, value.Start, value.End, value.AllDay, now, value.Body, repeat: value.Repeat, remind: value.Remind))?.Id;
            }
            else if (what.StartsWith("convert:", StringComparison.Ordinal))
            {
                var made = Book.TodoToEvent(what[8..], value.Title, value.Start, value.End, value.AllDay, value.Body, value.Repeat, value.Remind)
                    ?? Book.AddEvent(value.Title, value.Start, value.End, value.AllDay, now, value.Body, repeat: value.Repeat, remind: value.Remind);
                if (made is not null) { ShowMade(made); saved = made.Id; }
            }
            else saved = Book.AddEvent(value.Title, value.Start, value.End, value.AllDay, now, value.Body, repeat: value.Repeat, remind: value.Remind)?.Id;
        }
        CloseEditor(saved);
    }

    // A to-do turned into an event: the page goes to the event's day, its events, with the event marked for a while.
    private void ShowMade(AgendaEvent made)
    {
        SaveNote();
        _view = AgendaView.Events;
        var settings = _deck.PanelSettings;
        if (settings.AgendaView != _view) { settings.AgendaView = _view; _deck.AgendaSettingsEdited(); }
        _day = made.FirstDay; _month = new DateOnly(_day.Year, _day.Month, 1);
        _addDayPicked = false;
        _eventOffset = _todoOffset = 0; _blockMinute = null;
        _marked = made.Id; _markedDay = _day;
        _markTimer.Stop(); _markTimer.Start();
        _revealPending = true;
    }

    private void DeleteEditor(AgendaEditor editor, AgendaDeleteScope scope)
    {
        if (!ReferenceEquals(_editor, editor) || _editorFor is not { } what) return;
        var time = _editorTime;
        DropEditor();
        if (what.StartsWith("event:", StringComparison.Ordinal))
            _ = scope switch
            {
                AgendaDeleteScope.This => Book.SkipOccurrence(what[6..], time),
                AgendaDeleteScope.Later => Book.EndBefore(what[6..], time),
                _ => Book.RemoveEvent(what[6..])
            };
        else if (what.StartsWith("todo:", StringComparison.Ordinal)) Book.RemoveTodo(what[5..]);
        Show();
    }

    // Closes the editor; the keyboard goes back if it was in it. The page is drawn with what was saved, and the editor shrinks back
    // into the row of saved (or of what it was opened on), else into the add bar.
    private void CloseEditor(string? saved)
    {
        if (_editor is not { } editor) return;
        string? what = _editorFor;
        bool typing = editor.IsKeyboardFocusWithin;
        PlannerTrace.FormClosed(typing ? "CloseEditor, typing" : "CloseEditor");
        editor.ClosePopups();
        _editor = null; _editorFor = null;
        if (typing) _deck.AgendaEndTyping();
        Finish();
        _closing = editor;
        Show(force: true);
        string? id = saved ?? (what is { } opened && opened.IndexOf(':') is var colon and > 0 ? opened[(colon + 1)..] : null);
        UpdateLayout();
        var target = id is not null && _rows.TryGetValue(id, out var row) && row.IsVisible ? Bounds(row) : _footer.IsVisible ? Bounds(_footer) : Rect.Empty;
        editor.Shrink(() => InEditor(editor, target), !target.IsEmpty && Soft.For(_deck.PanelSettings), () => { if (ReferenceEquals(_closing, editor)) Finish(); });
    }

    // Takes the editor away at once, without saving (a press elsewhere is not one of these: the panel closing, another editor).
    private void DropEditor()
    {
        if (_editor is not { } editor) return;
        bool typing = editor.IsKeyboardFocusWithin;
        editor.ClosePopups();
        _editor = null; _editorFor = null;
        Detach(editor);
        CutUnderEditor();
        if (typing) _deck.AgendaEndTyping();
    }

    // The editor shrinking back is taken away.
    private void Finish()
    {
        if (_closing is not { } closing) return;
        _closing = null;
        Detach(closing);
        CutUnderEditor();
    }

    // Over a see-through surface the editor has no fill (AgendaEditor): the page's other children are cut away where the editor
    // shows, following its sweep as it grows and shrinks, so it covers them as an opaque editor does. Worked out once the page is
    // laid out, as the children's places are needed.
    private bool _cutPending;
    private void CutUnderEditorSoon()
    {
        if (_cutPending) return;
        _cutPending = true;
        Dispatcher.BeginInvoke(() => { _cutPending = false; CutUnderEditor(); }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void CutUnderEditor()
    {
        var editor = _editor ?? _closing;
        bool cut = editor is not null && Look.Translucent && ReferenceEquals(editor.Parent, this) && editor.ActualWidth > 0 && editor.ActualHeight > 0;
        foreach (UIElement child in Children)
        {
            if (child is AgendaEditor) continue;
            if (!cut || child is not FrameworkElement element) { child.ClearValue(UIElement.ClipProperty); continue; }
            if (Grid.GetColumnSpan(editor!) == 1 && Grid.GetColumn(element) != Grid.GetColumn(editor!)) { element.ClearValue(UIElement.ClipProperty); continue; }
            // The part of the editor that shows: the rectangle of its sweep (animated, so the cut moves with it), else all of it.
            Geometry shown = editor!.Clip as RectangleGeometry ?? new RectangleGeometry(new Rect(0, 0, editor.ActualWidth, editor.ActualHeight));
            var at = editor.TranslatePoint(new Point(), element);
            var under = new GeometryGroup { Children = { shown }, Transform = new TranslateTransform(at.X, at.Y) };
            var whole = new RectangleGeometry(new Rect(-4096, -4096, 8192 + element.ActualWidth, 8192 + element.ActualHeight));
            element.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, whole, under);
        }
    }

    // ---- To-dos ----

    private FrameworkElement TodoList()
    {
        var scroll = _todoScroll ??= NewScroll(offset => _todoOffset = offset);
        var today = Today;
        // Ticked ones where the settings put them (AgendaQuery.Arranged); the counts on the switches stay as they are.
        var todos = AgendaQuery.Arranged(Book.TodosOf(_day, today), AgendaCenter.Habits.AgendaDoneTodos);
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var todo in todos.Main) list.Children.Add(TodoRow(todo, today));
        if (todos.Main.Count == 0) list.Children.Add(Empty(Loc.T("没有待办", "No to-dos")));
        if (todos.LongTerm.Count > 0)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(AgendaDraw.Words(Loc.T("长期", "Anytime"), 11.5, 18, Look.Secondary, FontWeights.SemiBold));
            int open = todos.LongTerm.Count(todo => !todo.Done);
            if (open > 0) { var figure = AgendaDraw.Words(open.ToString(CultureInfo.InvariantCulture), 11.5, 18, Look.Tertiary); figure.Margin = new Thickness(6, 0, 0, 0); head.Children.Add(figure); }
            list.Children.Add(new Border { BorderBrush = UI.Brush(Look.Hairline), BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(RowInset, 6, 0, 0), Height = 30, Child = head });
            foreach (var todo in todos.LongTerm) list.Children.Add(TodoRow(todo, today));
        }
        Fill(scroll, list, _todoOffset);
        return scroll;
    }

    // A to-do: its box, its words (wrapping; struck through when done) and the source under them, standing RowInset in from the
    // row's fill. Under the pointer the end shows its actions over the words: open it whole ("展开"), move it to another day ("改日期"),
    // make it an event ("转为日程"), delete it. A click on the words changes them in place.
    private FrameworkElement TodoRow(AgendaTodo todo, DateOnly today)
    {
        bool marked = _marked == todo.Id;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var check = AgendaFields.Check(Look, todo.Done, Loc.T("完成：", "Done: ") + todo.Text);
        string id = todo.Id;
        // Done on the day shown: a "长期" one ticked on another day's list stays on that day (AgendaBook.SetDone).
        check.Checked += (_, _) => Book.SetDone(id, true, Now, _day);
        check.Unchecked += (_, _) => Book.SetDone(id, false, Now);
        var text = new StackPanel();
        TextBlock firstLine;
        if (_editingTodo == todo.Id && _todoEdit is { } edit)
        {
            Detach(edit);
            text.Children.Add(edit);
            firstLine = AgendaDraw.Words(InkCentredText.HasChinese(todo.Text) ? "中" : "H", 12.5, 18, Look.Primary);
        }
        else
        {
            var words = AgendaDraw.Words(todo.Text, 12.5, 18, todo.Done ? Look.Tertiary : Look.Primary, wrap: true);
            if (todo.Done) words.TextDecorations = TextDecorations.Strikethrough;
            words.Cursor = Cursors.IBeam; words.Background = Brushes.Transparent;
            words.MouseLeftButtonUp += (_, e) => { e.Handled = true; BeginTodoEdit(todo); };
            text.Children.Add(words);
            firstLine = words;
        }
        // The box level with the middle of the first line's letters (InkLineAligned), at any display scale.
        grid.Children.Add(new InkLineAligned(firstLine, check));
        if (Second(todo.Source, [], null, false, marked, 11, 15, Look.Tertiary) is { } second) { second.Margin = new Thickness(0, 1, 0, 0); text.Children.Add(second); }
        Grid.SetColumn(text, 2); grid.Children.Add(text);
        Border row = null!;
        // The actions lie over the end of the row, on the row's own hover fill over the surface, so the words under them are hidden.
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(Act(Loc.T("展开", "Expand"), Loc.T("展开编辑", "Open to edit"), () => { if (Book.FindTodo(id) is { } kept) OpenTodo(kept, row); }));
        Button move = null!;
        move = Act(Loc.T("改日期", "Change date"), Loc.T("改日期", "Change the date"), () => PickDay(id, move));
        actions.Children.Add(move);
        actions.Children.Add(Act(Loc.T("转为日程", "Make event"), Loc.T("转为日程", "Make it an event"), () => { if (Book.FindTodo(id) is { } kept) Convert(kept, kept.Text, kept.Day, row); }));
        var remove = AgendaDraw.IconButton(Look, "M3 6h18M19 6v14c0 1-1 2-2 2H7c-1 0-2-1-2-2V6M8 6V4c0-1 1-2 2-2h4c1 0 2 1 2 2v2M10 11v6M14 11v6", Loc.T("删除", "Delete"), () => Book.RemoveTodo(id));
        remove.Margin = new Thickness(2, 0, 0, 0);
        actions.Children.Add(remove);
        // Over a see-through surface an opaque shield would show as a block of the surface's full color, and a see-through one would
        // let the words show through: there the actions have no fill of their own, the row's hover fill shows under them, and the
        // words are cut away where they lie (CutUnder).
        bool clear = Look.Translucent;
        var cover = new Border { Background = clear ? null : UI.Brush(Look.Hex("hover")), Padding = new Thickness(8, 0, 0, 0), Child = actions };
        var shield = new Border { Background = clear ? Brushes.Transparent : UI.Brush(Look.Hex("surface")), Child = cover, Visibility = Visibility.Collapsed };
        if (clear) text.SizeChanged += (_, _) => CutUnder(text, shield);
        // The actions (20 tall, a pixel above the line's top) take no height of the row: taller than the line of words (18), they
        // made the row, and every row under it, move down by two pixels while the pointer was on it.
        var over = new PlannerOverlay { Child = shield, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -1, 0, 0) };
        Grid.SetColumn(over, 2);
        grid.Children.Add(over);

        string rest = marked ? AgendaDraw.Tint(Look.Accent, .16) : "#00000000";
        row = new Border { Padding = new Thickness(RowInset, 4, RowInset, 4), CornerRadius = new CornerRadius(Look.Corner(8)), Background = UI.Brush(rest), Child = grid };
        Feedback.SetOwnHover(row, true);
        void Paint(bool over)
        {
            bool shown = over || _dayFor == id;
            row.Background = UI.Brush(shown ? Look.Hex("hover") : rest);
            shield.Visibility = shown && _editingTodo != id ? Visibility.Visible : Visibility.Collapsed;
            if (clear) CutUnder(text, shield);
        }
        row.MouseEnter += (_, _) => Paint(true);
        row.MouseLeave += (_, _) => Paint(false);
        if (_dayFor == id) Paint(false);
        AutomationProperties.SetName(row, todo.Text);
        _rows[todo.Id] = row;
        if (marked) RevealMarked(row);
        return row;
    }

    // The to-do's words, less the room its actions take at the end of the first line while they show (the shield lies at the
    // column's right edge, a pixel above the words' top: TodoRow).
    // Measured here rather than read from the last layout, as it is called when the shield has just been shown.
    private static void CutUnder(FrameworkElement words, FrameworkElement shield)
    {
        if (shield.Visibility != Visibility.Visible) { words.ClearValue(UIElement.ClipProperty); return; }
        shield.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = shield.DesiredSize.Width, height = shield.DesiredSize.Height;
        if (width <= 0 || height <= 0) { words.ClearValue(UIElement.ClipProperty); return; }
        double all = words.ActualWidth, tall = words.ActualHeight;
        var whole = new RectangleGeometry(new Rect(-4, -4, all + 8, tall + 8));
        var under = new RectangleGeometry(new Rect(all - width, -1, width, height));
        var clip = new CombinedGeometry(GeometryCombineMode.Exclude, whole, under);
        clip.Freeze();
        words.Clip = clip;
    }

    // An action at the end of a to-do's row: its words, a fill under the pointer.
    private Button Act(string words, string name, Action click)
    {
        var label = AgendaDraw.Label(words, 11.5, Look.Secondary);
        var button = AgendaDraw.Face(Look, label, name, click, 20, 6, new Thickness(6, 0, 6, 0));
        AgendaDraw.Fit(button, label, 20);
        button.VerticalAlignment = VerticalAlignment.Center;
        return button;
    }

    // "改日期": the month with "长期" under it; another day takes the to-do off this day's list.
    private void PickDay(string id, FrameworkElement anchor)
    {
        if (Book.FindTodo(id) is not { } todo) return;
        _dayPopup ??= new AgendaDatePopup(Look);
        _dayPopup.Closed -= DayClosed; _dayPopup.Closed += DayClosed;
        _dayFor = id;
        _dayPopup.ShowTodoDay(anchor, todo.Day, Today, day => Book.SetTodoDay(id, day));
    }

    private void DayClosed() { _dayFor = null; Show(force: true); }

    private void BeginTodoEdit(AgendaTodo todo)
    {
        CommitTodo();
        if (_editor is not null) CloseEditor(null);
        var box = AgendaFields.Box(Look, _deck.AgendaKeyboard, 12.5, ring: false);
        box.TextWrapping = TextWrapping.Wrap; box.Text = todo.Text;
        TextBlock.SetLineHeight(box, 18); TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
        box.Margin = new Thickness(-2, 0, -2, 0);
        AutomationProperties.SetName(box, Loc.T("待办内容", "To-do"));
        box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; CommitTodo(endTyping: true); } };
        box.LostKeyboardFocus += (_, _) => { if (!_rebuilding && ReferenceEquals(_todoEdit, box)) Dispatcher.BeginInvoke(() => { if (ReferenceEquals(_todoEdit, box) && !box.IsKeyboardFocusWithin) CommitTodo(); }); };
        _editingTodo = todo.Id; _todoEdit = box;
        Show(force: true);
        _deck.AgendaBeginTyping(box);
    }

    // Keeps the words of the to-do being changed (blank words leave it as it was).
    private void CommitTodo(bool endTyping = false)
    {
        if (_editingTodo is not { } id || _todoEdit is not { } box) return;
        bool typing = box.IsKeyboardFocusWithin;
        _editingTodo = null; _todoEdit = null;
        // During a press the page is drawn again only after it (Show): the box stays in its row until then, not a blank row.
        if (!_pressing) Detach(box);
        if (box.Text.Trim().Length > 0) Book.SetTodoText(id, box.Text.Trim());
        if (typing && endTyping) _deck.AgendaEndTyping();
        Show();
    }

    // The bar under the to-dos: type and press Enter to add one to the day its button names, the day shown unless another was picked
    // there ("长期" among them). Words longer than a line make the bar taller, up to four lines.
    private FrameworkElement TodoBar()
    {
        if (_todoBar is null)
        {
            // The plus in a box as wide as a to-do's box and RowInset in from the bar's edge, as the box is from its row's: one under
            // the other. The typed words and the hint centred by their letters (LetterBox) while they are one line.
            var plus = AgendaDraw.CentredIcon(AgendaDraw.Plus, 13, Look.Tertiary);
            plus.HorizontalAlignment = HorizontalAlignment.Center;
            var plusBox = new Grid { Width = 14, Height = 25, VerticalAlignment = VerticalAlignment.Top, Children = { plus } };
            var input = AgendaFields.Box(Look, _deck.AgendaKeyboard, 12, ring: false);
            var letters = (LetterBox)input;
            letters.Sample = "中";
            input.Margin = new Thickness(8, 0, 0, 0);
            input.Height = 25;
            input.TextWrapping = TextWrapping.Wrap;
            TextBlock.SetLineHeight(input, 18); TextBlock.SetLineStackingStrategy(input, LineStackingStrategy.BlockLineHeight);
            AutomationProperties.SetName(input, Loc.T("添加待办", "Add to-do"));
            var hint = AgendaFields.Hint(input, Loc.T("添加待办", "Add to-do"), Look.Tertiary);
            hint.Height = 25; hint.TextWrapping = TextWrapping.NoWrap;
            bool multi = false;
            // One line: the field is as high as the bar and its letters in its middle. More: the lines from the top, the bar taller.
            void Fit()
            {
                bool more = input.LineCount > 1;
                if (more == multi) return;
                multi = more;
                letters.Sample = more ? null : "中";
                input.Height = more ? double.NaN : 25;
                input.MaxHeight = more ? 4 * 18 + 8 : double.PositiveInfinity;
                input.VerticalContentAlignment = more ? VerticalAlignment.Top : VerticalAlignment.Center;
                input.Padding = new Thickness(0, more ? 3.5 : 0, 0, more ? 3.5 : 0);
                input.VerticalScrollBarVisibility = more ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            }
            input.TextChanged += (_, _) =>
            {
                hint.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Dispatcher.BeginInvoke(Fit, System.Windows.Threading.DispatcherPriority.Loaded);
            };
            input.SizeChanged += (_, e) => { if (e.WidthChanged) Dispatcher.BeginInvoke(Fit, System.Windows.Threading.DispatcherPriority.Loaded); };
            input.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                if (input.Text.Trim().Length == 0) return;
                string text = input.Text;
                input.Text = "";
                Book.AddTodo(text, AddDay, Now);
            };
            _addChip = new AgendaDayChip(Look, () => Today, 20, null, 11.5) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 2.5, -2, 0) };
            _addChip.Picked += day => { _addDay = day; _addDayPicked = true; Show(); };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(plusBox);
            var field = new Grid { Children = { input, hint } };
            Grid.SetColumn(field, 1); grid.Children.Add(field);
            Grid.SetColumn(_addChip, 2); grid.Children.Add(_addChip);
            var bar = new Border { MinHeight = 28, CornerRadius = new CornerRadius(Look.Corner(8)), Background = UI.Brush(Look.Fill), Padding = new Thickness(RowInset - 1.5, 0, 6.5, 0), Child = grid,
                BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Cursor = Cursors.IBeam };
            input.GotKeyboardFocus += (_, _) => bar.BorderBrush = UI.Brush(Look.Accent);
            input.LostKeyboardFocus += (_, _) => bar.BorderBrush = Brushes.Transparent;
            _todoBar = bar; _todoInput = input;
        }
        _addChip!.Day = AddDay;
        return _todoBar;
    }

    // ---- The note ----

    private FrameworkElement NoteView()
    {
        if (_noteHost is null)
        {
            var editor = new NoteEditor(Look, 13);
            _deck.AgendaKeyboard(editor.Box);
            var hint = AgendaDraw.Words(Loc.T("写点什么，或粘贴图片", "Write something, or paste a picture"), 13, NoteEditor.LineHeight, Look.Tertiary);
            hint.IsHitTestVisible = false; hint.VerticalAlignment = VerticalAlignment.Top;
            editor.Changed += () =>
            {
                hint.Visibility = editor.Empty ? Visibility.Visible : Visibility.Collapsed;
                _noteDirty = true;
                _noteSave.Stop(); _noteSave.Start();
            };
            editor.Opened += OpenPicture;
            var box = editor.Box;
            box.LostKeyboardFocus += (_, _) => { if (!_rebuilding) SaveNote(); };
            // Where the week is over the note, it folds away while the note is typed in, leaving the note the room (ShowHeads).
            box.GotKeyboardFocus += (_, _) => { if (_layout == AgendaLayout.Narrow && !_noteTyping) { _noteTyping = true; ShowHeads(); } };
            box.LostKeyboardFocus += (_, _) => { if (_noteTyping && !_rebuilding) { _noteTyping = false; ShowHeads(); } };
            var words = new Grid { Children = { editor, hint }, Background = Brushes.Transparent, Cursor = Cursors.IBeam };
            _noteHost = new Grid { Margin = new Thickness(0, 2, 0, 0), Children = { words } };
            _noteEditor = editor; _noteHint = hint;
        }
        var note = _noteEditor!;
        var kept = Book.DayNote(_day);
        if (_noteDay != _day) { SaveNote(); Load(); }
        // Changed elsewhere (another panel, another program) while not being typed in here: the editor shows it.
        else if (!_noteDirty && !note.IsKeyboardFocusWithin && !AgendaNote.Same(kept, _noteLoaded)) Load();
        return _noteHost;

        void Load()
        {
            ClosePicture();
            var bytes = kept is { Pictures.Count: > 0 } ? Center.NotePictures(_day) : new Dictionary<string, byte[]>();
            note.Load(kept?.Text ?? "", kept?.Pictures ?? [], bytes);
            _noteHint!.Visibility = note.Empty ? Visibility.Visible : Visibility.Collapsed;
            _noteDay = _day; _noteLoaded = kept; _noteDirty = false;
        }
    }

    // "完成" in the head while the note is typed in: what was typed is kept and the keyboard goes back.
    private void EndNote()
    {
        SaveNote();
        _deck.AgendaEndTyping();
        Keyboard.ClearFocus();
        if (_noteTyping) { _noteTyping = false; ShowHeads(); }
    }

    // Saves the note being typed: its words and pictures (a blank one is removed).
    private void SaveNote()
    {
        _noteSave.Stop();
        if (!_noteDirty || _noteEditor is null || _noteDay is not { } day) return;
        _noteDirty = false;
        var content = _noteEditor.Read();
        Book.SetNoteContent(day, content.Text, content.Pictures, content.Bytes);
        _noteLoaded = Book.DayNote(day);
    }
}

// The block view's time line: the hours' lines and names, the "now" line and the blocks, each placed by its Slot in minutes of the
// day; Hour turns minutes into height, and a new Hour lays the line out again without building it again. The blocks share the
// width right of the axis by their columns (AgendaQuery.Columns), with a small gap between them.
internal sealed class PlannerTimeline : Panel
{
    public enum Kind { Line, Label, Now, Block }
    // Top and Bottom: minutes of the day.
    public sealed record Slot(Kind Kind, double Top, double Bottom, int Column = 0, int Columns = 1);
    private readonly Dictionary<UIElement, Slot> _slots = [];
    private UIElement? _now;
    private const double AxisWidth = 40, LabelWidth = 34, BlockLeft = 44, Gap = 3, NowLeft = 36;
    // A block is at least high enough for one line of its words. Below NamedEvery an hour, every other hour is named: a name on
    // every line left the names 2 DIP apart.
    public const double MinBlock = 14;
    private const double NamedEvery = 20;
    private double _hour = AgendaCalendar.MaxHourHeight;

    public double Hour
    {
        get => _hour;
        set { if (value == _hour) return; _hour = value; InvalidateMeasure(); }
    }

    // The scroll offset that puts minute at the view's top, its line TimelineTop below it, and the minute at an offset.
    public double OffsetOf(double minute) => minute * _hour / 60;
    public double MinuteAt(double offset) => offset * 60 / _hour;

    private double Y(double minute) => AgendaCalendar.TimelineTop + minute * _hour / 60;

    public void Add(UIElement child, Slot slot)
    {
        _slots[child] = slot;
        if (slot.Kind == Kind.Now) _now = child;
        // The now line is drawn under the blocks: it goes in before them.
        if (slot.Kind == Kind.Block) Children.Add(child);
        else Children.Insert(Children.Cast<UIElement>().TakeWhile(c => _slots[c].Kind != Kind.Block).Count(), child);
    }

    public void MoveNow(double minute)
    {
        if (_now is null) return;
        _slots[_now] = new(Kind.Now, minute, minute);
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsFinite(available.Width) ? available.Width : 300;
        foreach (UIElement child in Children) child.Measure(Place(_slots[child], width).Size);
        return new Size(width, AgendaCalendar.TimelineTop * 2 + 24 * _hour);
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (UIElement child in Children)
        {
            var slot = _slots[child];
            // Opacity, not Visibility: it changes no layout.
            if (slot.Kind == Kind.Label) child.Opacity = _hour < NamedEvery && (int)(slot.Top / 60) % 2 == 1 ? 0 : 1;
            child.Arrange(Place(slot, final.Width));
        }
        return final;
    }

    private Rect Place(Slot slot, double width) => slot.Kind switch
    {
        Kind.Line => new Rect(AxisWidth, Y(slot.Top), Math.Max(0, width - AxisWidth), 1),
        Kind.Label => new Rect(0, Y(slot.Top) - 5, LabelWidth, 12),
        Kind.Now => new Rect(NowLeft, Y(slot.Top) - 3, Math.Max(0, width - NowLeft), 6),
        _ => Block(slot, width)
    };

    private Rect Block(Slot slot, double width)
    {
        double room = Math.Max(0, width - BlockLeft), each = (room - Gap * (slot.Columns - 1)) / Math.Max(1, slot.Columns);
        double left = BlockLeft + slot.Column * (each + Gap);
        double top = Y(slot.Top);
        return new Rect(left, top, Math.Max(0, each), Math.Max(MinBlock, Y(slot.Bottom) - 1 - top));
    }
}

// A block's words: the title over its times where the block is high enough for both (TwoLines), on one line where it is not. The
// block's height follows the hour's (PlannerTimeline.Hour), so the choice is made at each measure; only the chosen form is a child.
// Lays its child over what is beside it without taking any height: it asks for its child's width and no height, and the child
// keeps its own height from the top (a to-do's actions, which must not make its row taller).
internal sealed class PlannerOverlay : Decorator
{
    protected override Size MeasureOverride(Size available)
    {
        if (Child is null) return new Size();
        Child.Measure(new Size(available.Width, double.PositiveInfinity));
        return new Size(Child.DesiredSize.Width, 0);
    }

    protected override Size ArrangeOverride(Size final)
    {
        Child?.Arrange(new Rect(0, 0, final.Width, Child.DesiredSize.Height));
        return final;
    }
}

// One line of two parts: the lead, cut with "…" when the line is short of room, and the tail right after it, always whole (cut at
// the line's end only when it is wider than the line itself).
internal sealed class PlannerLeadTail : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        if (Children.Count != 2) return new Size();
        UIElement lead = Children[0], tail = Children[1];
        tail.Measure(new Size(double.PositiveInfinity, available.Height));
        lead.Measure(new Size(Math.Max(0, available.Width - tail.DesiredSize.Width), available.Height));
        double width = lead.DesiredSize.Width + tail.DesiredSize.Width;
        return new Size(double.IsInfinity(available.Width) ? width : Math.Min(width, available.Width), Math.Max(lead.DesiredSize.Height, tail.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (Children.Count != 2) return final;
        UIElement lead = Children[0], tail = Children[1];
        double leadWidth = Math.Min(lead.DesiredSize.Width, Math.Max(0, final.Width - tail.DesiredSize.Width));
        lead.Arrange(new Rect(0, 0, leadWidth, final.Height));
        tail.Arrange(new Rect(leadWidth, 0, tail.DesiredSize.Width, final.Height));
        return final;
    }
}

internal sealed class PlannerBlockWords(FrameworkElement two, FrameworkElement one) : FrameworkElement
{
    private const double TwoLines = 30;
    private FrameworkElement? _shown;

    protected override int VisualChildrenCount => _shown is null ? 0 : 1;
    protected override Visual GetVisualChild(int index) => _shown ?? throw new ArgumentOutOfRangeException(nameof(index));

    protected override Size MeasureOverride(Size available)
    {
        var form = available.Height >= TwoLines ? two : one;
        if (!ReferenceEquals(form, _shown))
        {
            if (_shown is not null) { RemoveVisualChild(_shown); RemoveLogicalChild(_shown); }
            _shown = form;
            AddLogicalChild(form); AddVisualChild(form);
        }
        form.Measure(available);
        return form.DesiredSize;
    }

    protected override Size ArrangeOverride(Size final)
    {
        _shown?.Arrange(new Rect(final));
        return final;
    }
}
