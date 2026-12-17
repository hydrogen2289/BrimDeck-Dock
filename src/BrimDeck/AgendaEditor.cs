using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;

namespace BrimDeck;

// The editor ("编辑区") of an event or a to-do, on the planner page (a new event, an event, a to-do opened whole with "展开", a to-do
// turned into an event) and on the notices page (a notice added as either). It takes the room its caller gives it: the planner's day
// column, or the whole page where the month is above or the page is low; the notices page's focus column, or the whole page where
// that column is narrow. Its buttons stay in its top row however much is written; under them an event has its title (two lines at
// most), its days and times, "全天", how it repeats and its reminder, where it came from and its body, which takes the height left;
// a to-do has its day, where it came from and its words, which take the height left. Where the room is lower than all that, the
// fields scroll under the top row.
//
// Heading names what is being done ("新建日程", "编辑待办"); without one (the notices page) the top row starts with "日程｜待办",
// and each kind keeps what was typed in it when switching. The event's main button is available only while the values make an
// event (AgendaBook.Shape); the to-do's while it has words. Enter in the title, the times or the to-do's words presses it; the
// body takes Enter as a new line.
internal sealed class AgendaEditor : Grid
{
    public enum Kind { Event, Todo }

    private readonly PanelLook _look;
    private readonly string? _heading;
    private readonly string _submitEvent, _submitTodo;
    private readonly Border _switchHolder;
    private readonly Button _submit, _delete;
    private readonly AgendaChoicePopup _deleteChoices;
    private readonly ScrollViewer _scroll;
    private readonly Grid _eventPart, _todoPart;
    private readonly TextBox _title, _body, _todoText;
    private readonly AgendaDayChip _todoDay;
    private bool? _switchDrawn;
    public AgendaDateField StartDay { get; }
    public AgendaTimeField StartTime { get; }
    public AgendaDateField EndDay { get; }
    public AgendaTimeField EndTime { get; }
    public ToggleButton AllDay { get; }
    public AgendaRepeatField Repeat { get; }
    public AgendaRemindField Remind { get; }
    public Kind Showing { get; private set; }
    public event Action? Submitted, Cancelled, Converting;
    public event Action<AgendaDeleteScope>? Deleted;
    // Set for an editor opened from a time of a repeating event: "删除" then asks whether only that time goes, that time and the
    // later ones (offered when the series has a time before it), or all of them.
    public bool Series { get; set; }
    public bool SeriesHasEarlier { get; set; }

    // heading: the words of the top row, or null for the "日程｜待办" switch. submitEvent and submitTodo: the main button's words for
    // each kind. delete: offer "删除". convert: a to-do offers "转为日程" (Converting). source: makes the line naming where the item
    // came from ("来自 QQ · 小周"), one for each kind; null for none.
    public AgendaEditor(PanelLook look, Action<TextBox> keyboard, Func<DateOnly> today, Kind kind, string? heading, string submitEvent, string submitTodo,
        bool delete = false, bool convert = false, Func<FrameworkElement>? source = null)
    {
        _look = look; _heading = heading; _submitEvent = submitEvent; _submitTodo = submitTodo;
        // Over a see-through surface the editor has no fill of its own: the page cuts away what lies under it instead
        // (PlannerPage.CutUnderEditor), so the panel's surface shows through it as through the rest of the panel.
        Background = look.Translucent ? Brushes.Transparent : UI.Brush(look.Hex("surface"));
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());

        // ---- The top row ----
        var head = new Grid { Height = 28 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 40 });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _switchHolder = new Border { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        if (heading is not null)
        {
            var words = AgendaDraw.Label(heading, 13, look.Primary, FontWeights.SemiBold);
            words.HorizontalAlignment = HorizontalAlignment.Left;
            head.Children.Add(words);
        }
        else head.Children.Add(_switchHolder);
        _deleteChoices = new AgendaChoicePopup(look);
        _delete = AgendaDraw.Pill(look, Loc.T("删除", "Delete"), Delete, danger: true);
        var cancel = AgendaDraw.Pill(look, Loc.T("取消", "Cancel"), () => Cancelled?.Invoke());
        _submit = AgendaDraw.Pill(look, submitEvent, Submit, main: true);
        _delete.Margin = new Thickness(0, 0, 6, 0); cancel.Margin = new Thickness(0, 0, 6, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (delete) buttons.Children.Add(_delete);
        buttons.Children.Add(cancel); buttons.Children.Add(_submit);
        Grid.SetColumn(buttons, 1); head.Children.Add(buttons);
        Children.Add(head);

        // ---- An event ----
        _title = Field(look, keyboard, 14, 20, FontWeights.SemiBold, Loc.T("标题", "Title"), out var titleField, sample: "中");
        _title.MaxLines = 2;
        _title.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };
        StartDay = AgendaFields.Date(look, Loc.T("开始日期", "Start date"));
        StartTime = AgendaFields.Time(look, keyboard, Loc.T("开始时间", "Start time"));
        EndDay = AgendaFields.Date(look, Loc.T("结束日期", "End date"));
        EndTime = AgendaFields.Time(look, keyboard, Loc.T("结束时间", "End time"), endOfDay: true);
        StartDay.Today = today; EndDay.Today = today;
        // The dash between the times, a short line in the middle of the fields' height, where their figures' middle is.
        var dash = new Rectangle { Width = 6, Height = 1.25, Fill = UI.Brush(look.Tertiary), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        StartDay.Margin = new Thickness(0, 0, 6, 6); StartTime.Margin = new Thickness(0, 0, 6, 6);
        EndDay.Margin = new Thickness(0, 0, 6, 6); EndTime.Margin = new Thickness(0, 0, 0, 6);
        // The start and the end each stay whole on one line; the end goes under the start where the room is too narrow for both.
        var times = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Children = { StartDay, StartTime, new Border { Height = 28, Margin = new Thickness(0, 0, 0, 6), Child = dash } } },
            new StackPanel { Orientation = Orientation.Horizontal, Children = { EndDay, EndTime } }
        } };
        AllDay = AgendaFields.Check(look, false, Loc.T("全天", "All day"));
        AllDay.VerticalAlignment = VerticalAlignment.Center;
        var allDayLabel = AgendaDraw.Label(Loc.T("全天", "All day"), 11.5, look.Secondary);
        allDayLabel.Margin = new Thickness(6, 0, 0, 0);
        var allDayRow = new StackPanel { Orientation = Orientation.Horizontal, Height = 24, Background = Brushes.Transparent, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left, Children = { AllDay, allDayLabel } };
        allDayRow.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is DependencyObject node && AgendaDraw.Within(node, AllDay)) return; AllDay.IsChecked = AllDay.IsChecked != true; e.Handled = true; };
        Repeat = new AgendaRepeatField(look) { VerticalAlignment = VerticalAlignment.Center };
        Remind = new AgendaRemindField(look, keyboard) { VerticalAlignment = VerticalAlignment.Center };
        var habits = new AgendaWrapRow { Margin = new Thickness(0, 6, 0, 0), Children = { Repeat, Remind } };
        _body = Field(look, keyboard, 12.5, 19, FontWeights.Normal, Loc.T("正文", "Body"), out var bodyField);
        _body.AcceptsReturn = true;
        _body.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        bodyField.Margin = new Thickness(0, 8, 0, 0); bodyField.MinHeight = 60;
        _eventPart = Part([titleField, times, allDayRow, habits, Source(source), bodyField]);

        // ---- A to-do ----
        _todoDay = new AgendaDayChip(look, today, 28, look.Fill, 12.5, full: true) { HorizontalAlignment = HorizontalAlignment.Left };
        var todoTools = new StackPanel { Orientation = Orientation.Horizontal, Children = { _todoDay } };
        if (convert)
        {
            var icon = AgendaDraw.CentredIcon(AgendaDraw.CalendarClock, 13, look.Secondary);
            var words = AgendaDraw.Label(Loc.T("转为日程", "Make it an event"), 12.5, look.Primary);
            words.Margin = new Thickness(6, 0, 0, 0);
            var toEvent = AgendaDraw.Face(look, new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, words } }, Loc.T("转为日程", "Make it an event"),
                () => Converting?.Invoke(), 28, 8, new Thickness(10, 0, 10, 0), look.Fill);
            AgendaDraw.Fit(toEvent, words, 28);
            toEvent.Margin = new Thickness(6, 0, 0, 0);
            todoTools.Children.Add(toEvent);
        }
        _todoText = Field(look, keyboard, 13, 20, FontWeights.Normal, Loc.T("待办内容", "To-do"), out var todoField);
        _todoText.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _todoText.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };
        todoField.Margin = new Thickness(0, 8, 0, 0); todoField.MinHeight = 60;
        _todoPart = Part([todoTools, Source(source), todoField]);

        var parts = new Grid { Children = { _eventPart, _todoPart } };
        _scroll = new ScrollViewer
        {
            Content = parts, Margin = new Thickness(0, 8, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false, PanningMode = PanningMode.VerticalOnly, Background = Brushes.Transparent
        };
        // The fields take at least the room there is, so the body (or the to-do's words) fills it; where they need more, they scroll.
        _scroll.SizeChanged += (_, _) => parts.MinHeight = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : _scroll.ActualHeight;
        MainWindow.PassWheel(_scroll);
        Grid.SetRow(_scroll, 1); Children.Add(_scroll);

        _title.TextChanged += (_, _) => Check(); _todoText.TextChanged += (_, _) => Check();
        StartTime.Changed += Check; EndTime.Changed += Check; EndDay.Changed += Check; Remind.Changed += Check;
        Remind.Entered += Submit;
        StartDay.Changed += () => { Repeat.First = StartDay.Date; Check(); };
        AllDay.Checked += (_, _) => AllDayChanged(); AllDay.Unchecked += (_, _) => AllDayChanged();
        StartTime.Box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };
        EndTime.Box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };

        // The editor appears under the press that opened it: the second press of a double-click on a row or the add bar landed on
        // a field or a button of the editor (issue 326). A press within the double-click time after it appears is the opening's own.
        Loaded += (_, _) => _shownAt = Environment.TickCount64;
        PreviewMouseDown += (_, e) => { if (Environment.TickCount64 - _shownAt < GetDoubleClickTime()) e.Handled = true; };
        Show(kind);
    }
    private long _shownAt;
    [System.Runtime.InteropServices.DllImport("user32")] private static extern uint GetDoubleClickTime();

    // A text field on the fill, wrapping, with its hint where its words go; size and line: its words' size and line height. sample:
    // while it is one line, its letters are centred by these (LetterBox); null keeps them at the top, as a field of many lines does.
    private static TextBox Field(PanelLook look, Action<TextBox> keyboard, double size, double line, FontWeight weight, string hint, out Grid field, string? sample = null)
    {
        var box = AgendaFields.Box(look, keyboard, size);
        ((LetterBox)box).Sample = sample;
        box.Background = UI.Brush(look.Fill);
        box.FontWeight = weight;
        box.TextWrapping = TextWrapping.Wrap;
        box.VerticalContentAlignment = VerticalAlignment.Top;
        box.Padding = new Thickness(7.5, 4.5, 7.5, 4.5);
        TextBlock.SetLineHeight(box, line); TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
        AutomationProperties.SetName(box, hint);
        var shown = AgendaFields.Hint(box, hint, look.Tertiary);
        shown.TextWrapping = TextWrapping.NoWrap;
        box.TextChanged += (_, _) => shown.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        field = new Grid { Children = { box, shown } };
        return box;
    }

    // The rows of one kind: each at its own height, the last (the body, the words) taking what is left.
    private static Grid Part(FrameworkElement?[] rows)
    {
        var part = new Grid();
        var shown = rows.Where(row => row is not null).ToList();
        for (int i = 0; i < shown.Count; i++)
        {
            part.RowDefinitions.Add(new RowDefinition { Height = i == shown.Count - 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(shown[i]!, i);
            part.Children.Add(shown[i]!);
        }
        return part;
    }

    private static FrameworkElement? Source(Func<FrameworkElement>? source)
    {
        if (source is null) return null;
        var line = source();
        line.Margin = new Thickness(0, 8, 0, 0);
        line.HorizontalAlignment = HorizontalAlignment.Left;
        return line;
    }

    // ---- Filling and reading ----

    // An event's values: an all-day event's end is its last day; a timed one ending at 00:00 ends at 24:00 of the day before. For a
    // series, its first time and how it repeats. remind: its reminder (AgendaEvent.Remind), null for none. An all-day event's hidden
    // times, shown when it is made timed, are a new event's.
    public void FillEvent(string title, string? body, DateTime start, DateTime end, bool allDay, AgendaRepeat repeat, int? remind)
    {
        _title.Text = title;
        _body.Text = body ?? "";
        StartDay.Date = DateOnly.FromDateTime(start);
        Repeat.First = StartDay.Date;
        Repeat.Repeat = repeat;
        StartTime.Set(start.TimeOfDay);
        if (allDay)
        {
            EndDay.Date = DateOnly.FromDateTime(end);
            var timedEnd = AgendaCalendar.NewEventEnd(start, AgendaCenter.Habits.AgendaEventMinutes);
            EndTime.Set(timedEnd.Date > start.Date ? TimeSpan.FromHours(24) : timedEnd.TimeOfDay);
        }
        else if (end.TimeOfDay == TimeSpan.Zero && end > start)
        {
            EndDay.Date = DateOnly.FromDateTime(end.AddDays(-1));
            EndTime.Set(TimeSpan.FromHours(24));
        }
        else
        {
            EndDay.Date = DateOnly.FromDateTime(end);
            EndTime.Set(end.TimeOfDay);
        }
        AllDay.IsChecked = allDay;
        AllDayChanged();
        Remind.Remind = remind;
        Check();
    }

    // A to-do's words and its day (null: "长期").
    public void FillTodo(string text, DateOnly? day)
    {
        _todoText.Text = text;
        _todoDay.Day = day;
        Check();
    }

    // The event the editor describes, or null while it cannot be one.
    public (string Title, string? Body, DateTime Start, DateTime End, bool AllDay, AgendaRepeat Repeat, int? Remind)? Event
    {
        get
        {
            string title = _title.Text.Trim();
            if (title.Length == 0 || !Remind.Valid) return null;
            string? body = _body.Text.Trim() is { Length: > 0 } text ? text : null;
            bool allDay = AllDay.IsChecked == true;
            if (allDay)
            {
                if (EndDay.Date < StartDay.Date) return null;
                return (title, body, AgendaTime.Midnight(StartDay.Date), AgendaTime.Midnight(EndDay.Date), true, Repeat.Repeat, Remind.Remind);
            }
            if (StartTime.Value is not { } from || EndTime.Value is not { } to || from >= TimeSpan.FromHours(24)) return null;
            var start = AgendaTime.Midnight(StartDay.Date) + from;
            var end = AgendaTime.Midnight(EndDay.Date) + to;
            return end > start ? (title, body, start, end, false, Repeat.Repeat, Remind.Remind) : null;
        }
    }

    // The to-do the editor describes, or null while it has no words.
    public (string Text, DateOnly? Day)? Todo => _todoText.Text.Trim() is { Length: > 0 } text ? (text, _todoDay.Day) : null;

    // The words of whichever kind is shown, for one kind turned into the other ("转为日程").
    public string TodoText => _todoText.Text;

    // The title (or the to-do's words) takes the keyboard: with its words selected (a title for the user to confirm or replace), or
    // with the caret after them.
    public void FocusText(Action<Control> begin, bool select)
    {
        var box = Showing == Kind.Event ? _title : _todoText;
        begin(box);
        box.Dispatcher.BeginInvoke(() => { if (select) box.SelectAll(); else box.CaretIndex = box.Text.Length; }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ---- Kinds, buttons and pop-ups ----

    private void Show(Kind kind)
    {
        Showing = kind;
        _eventPart.Visibility = kind == Kind.Event ? Visibility.Visible : Visibility.Collapsed;
        _todoPart.Visibility = kind == Kind.Todo ? Visibility.Visible : Visibility.Collapsed;
        if (_submit.Content is Border { Child: InkCentredText label }) { label.Text.Text = kind == Kind.Event ? _submitEvent : _submitTodo; label.InvalidateMeasure(); }
        AutomationProperties.SetName(_submit, kind == Kind.Event ? _submitEvent : _submitTodo);
        if (_heading is null) _switchHolder.Child = Switch(kind);
        Check();
    }

    // "日程｜待办": the panel's segmented switch (AgendaDraw.Segments); its fill glides to the other half on a choice.
    private Border Switch(Kind kind)
    {
        string[] names = [Loc.T("日程", "Event"), Loc.T("待办", "To-do")];
        var segments = new List<Button>();
        for (int i = 0; i < names.Length; i++)
        {
            var each = i == 0 ? Kind.Event : Kind.Todo;
            bool on = each == kind;
            var words = AgendaDraw.Label(names[i], 12, on ? _look.Primary : _look.Secondary);
            var button = AgendaDraw.Segment(_look, words, names[i], on, () => Show(each), bright => words.Text.Foreground = UI.Brush(bright ? _look.Primary : _look.Secondary),
                SwitchHeight, new Thickness(10, 0, 10, 0));
            AgendaDraw.Fit(button, words, SwitchHeight, names);
            if (on) AutomationProperties.SetItemStatus(button, Loc.T("已选中", "Selected"));
            segments.Add(button);
        }
        bool todo = kind == Kind.Todo;
        int? from = _switchDrawn is { } drawn && drawn != todo ? (drawn ? 1 : 0) : null;
        _switchDrawn = todo;
        return AgendaDraw.Segments(_look, segments, todo ? 1 : 0, from, Soft.At(this));
    }
    private const double SwitchHeight = 20;

    // Whether a pop-up of the editor is open (a month, the repeat rules, the reminder, the delete choices): the panel stays open.
    public bool PopupOpen => StartDay.Popup.IsOpen || EndDay.Popup.IsOpen || Repeat.Popup.IsOpen || Remind.PopupOpen || _deleteChoices.IsOpen || _todoDay.Popup.IsOpen;
    public void ClosePopups() { StartDay.Popup.Close(); EndDay.Popup.Close(); Repeat.Popup.Close(); Remind.ClosePopups(); _deleteChoices.Close(); _todoDay.Popup.Close(); }

    private void Delete()
    {
        if (!Series || Showing == Kind.Todo) { Deleted?.Invoke(AgendaDeleteScope.All); return; }
        var choices = new List<AgendaChoicePopup.Choice> { new(Loc.T("只删除这一次", "This one only"), () => Deleted?.Invoke(AgendaDeleteScope.This)) };
        if (SeriesHasEarlier) choices.Add(new(Loc.T("删除这一次及以后", "This one and later ones"), () => Deleted?.Invoke(AgendaDeleteScope.Later)));
        choices.Add(new(Loc.T("删除全部", "All of them"), () => Deleted?.Invoke(AgendaDeleteScope.All)));
        _deleteChoices.Show(_delete, choices);
    }

    private void AllDayChanged()
    {
        bool allDay = AllDay.IsChecked == true;
        StartTime.IsEnabledField = !allDay; EndTime.IsEnabledField = !allDay;
        Remind.AllDay = allDay;
        Check();
    }

    private bool Ready => Showing == Kind.Event ? Event is not null : Todo is not null;
    private void Check() => _submit.IsEnabled = Ready;
    private void Submit() { if (Ready) Submitted?.Invoke(); }

    // ---- Opening and closing ----

    // Grows from the rectangle given (where it was opened from: a row, the add bar, in the editor's own coordinates) to its whole
    // room: only its edges move, its fields stay where they are and show as the edges pass them (a clip). No fade.
    public void Grow(Func<Rect> from, bool animate) => Sweep(from, true, animate, null);

    // Shrinks back to the rectangle given (the row saved), then done.
    public void Shrink(Func<Rect> to, bool animate, Action done) => Sweep(to, false, animate, done);

    // Raised when the part of the editor that shows changes: a sweep begins (Clip is the moving rectangle) or ends.
    public event Action? Swept;

    // The rectangle is asked for once the editor is laid out, in its own coordinates; an empty one moves nothing.
    private void Sweep(Func<Rect> place, bool open, bool animate, Action? done)
    {
        if (!animate) { Clip = null; Swept?.Invoke(); done?.Invoke(); return; }
        if (ActualWidth > 0 && ActualHeight > 0) { Start(); return; }
        void Sized(object sender, SizeChangedEventArgs e) { SizeChanged -= Sized; Start(); }
        SizeChanged += Sized;

        void Start()
        {
            var rect = place();
            if (rect.IsEmpty || rect.Width <= 0) { Clip = null; Swept?.Invoke(); done?.Invoke(); return; }
            var whole = new Rect(0, 0, ActualWidth, ActualHeight);
            double radius = _look.Corner(8);
            var clip = new RectangleGeometry(open ? rect : whole, radius, radius);
            Clip = clip;
            IsHitTestVisible = open;
            Swept?.Invoke();
            var motion = new RectAnimation(open ? rect : whole, open ? whole : rect, TimeSpan.FromMilliseconds(Motion))
            {
                EasingFunction = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseInOut }
            };
            motion.Completed += (_, _) =>
            {
                if (open) { Clip = null; IsHitTestVisible = true; Swept?.Invoke(); }
                done?.Invoke();
            };
            clip.BeginAnimation(RectangleGeometry.RectProperty, motion);
        }
    }
    private const int Motion = 260;
}

// A to-do's day as a button ("今天 ⌄", "12月5日 周六 ⌄", "长期 ⌄") that opens a month with "长期" under it (AgendaDatePopup.ShowTodoDay):
// the planner's add bar, the to-do editor and the notices page's "已加入待办". height and rest: its face's height and fill (null:
// none until the pointer is on it).
internal sealed class AgendaDayChip : ContentControl
{
    private readonly PanelLook _look;
    private readonly Func<DateOnly> _today;
    private readonly InkCentredText _label;
    private readonly bool _full;
    private DateOnly? _day;
    public AgendaDatePopup Popup { get; }
    public event Action<DateOnly?>? Picked;

    // full: the editor's day field, written out ("11月22日 周日 · 今天", AgendaText.TodoDayFull) in the words' colour, as the event's
    // date fields; else the short day ("今天", AgendaText.TodoDay) of the add bar and the strip.
    public AgendaDayChip(PanelLook look, Func<DateOnly> today, double height, string? rest, double size = 12, bool full = false)
    {
        _look = look; _today = today; _full = full;
        var icon = AgendaDraw.CentredIcon(AgendaDraw.Calendar, size, look.Secondary);
        _label = AgendaDraw.Label("", size, full ? look.Primary : look.Secondary);
        _label.Margin = new Thickness(5, 0, 0, 0);
        var chevron = AgendaDraw.CentredIcon(AgendaDraw.Chevron, size - 1, look.Tertiary);
        chevron.Margin = new Thickness(3, 0, 0, 0);
        Popup = new AgendaDatePopup(look);
        var button = AgendaDraw.Face(look, new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, _label, chevron } }, Loc.T("日期", "Date"),
            () => Popup.ShowTodoDay(this, _day, _today(), day => { Day = day; Picked?.Invoke(day); }), height, 6, new Thickness(height >= 26 ? 10 : 6, 0, height >= 26 ? 8 : 5, 0), rest);
        AgendaDraw.Fit(button, _label, height);
        Content = button;
        Show();
    }

    public DateOnly? Day { get => _day; set { _day = value; Show(); } }

    private void Show()
    {
        _label.Text.Text = _full ? AgendaText.TodoDayFull(_day, _today()) : AgendaText.TodoDay(_day, _today());
        _label.InvalidateMeasure(); _label.InvalidateArrange();
        AutomationProperties.SetName((Button)Content, Loc.T("日期：", "Date: ") + _label.Text.Text);
    }
}
