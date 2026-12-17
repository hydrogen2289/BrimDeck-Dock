using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The notices page's editor for adding a notice to the planner or changing what it added: the strip's pencil (a time read, before it
// is added), its "修改" (what was added), "加入日程" for a notice without a time, and "加入日程" on a time whose title is too long to
// take as it is (NoticeEventText.Confirm). It is the planner's own editor (AgendaEditor) with "日程｜待办" in its top row: it covers
// the focus column where that column is at least EditorColumn wide, and the whole page where it is narrower. Its fields take the
// keyboard as the planner's do. It stays while the page would draw itself again for a tick or a change of data; another notice in
// front, another page or the panel closing shuts it without saving.
public partial class MainWindow
{
    private NoticeFormState? _noticeForm;
    // The least width of the focus column for the editor to cover it alone; on a narrower one it covers the list as well.
    private const double EditorColumn = 360;

    private sealed record NoticeFormState(string NoticeId, AgendaEditor Editor, string? EventId, string? TodoId);

    // From the strip's pencil, or "加入日程" on a time whose title is for the user to confirm (select): a new event at the time read,
    // or a to-do on its day once switched. typing false leaves the keyboard where it is (the README renderer, whose window must not
    // take the foreground).
    private void OpenNoticeForm(Notice notice, NoticeAgendaTime time, bool typing = true, bool select = false)
    {
        var moment = time.Moment;
        // A new event: without an end read it lasts, and it reminds, as the settings say.
        var habits = AgendaCenter.Habits;
        var end = moment.End ?? (moment.AllDay ? moment.Start : AgendaCalendar.NewEventEnd(moment.Start, habits.AgendaEventMinutes));
        var text = NoticeAgenda.EventText(notice, time);
        ShowNoticeForm(notice, null, null, AgendaEditor.Kind.Event, text, moment.Start, end, moment.AllDay, AgendaRepeat.None, habits.AgendaRemind(moment.AllDay),
            NoticeAgenda.TodoText(notice), DateOnly.FromDateTime(moment.Start), typing, select || text.Confirm);
    }

    // "加入日程" on a notice without a time: a new event at the next half hour, to set its time; a to-do of today once switched.
    private void OpenNoticeForm(Notice notice, bool typing = true)
    {
        var now = DateTime.Now;
        var habits = AgendaCenter.Habits;
        var start = AgendaCalendar.NewEventStart(DateOnly.FromDateTime(now), now);
        var text = NoticeAgenda.EventText(notice, null);
        ShowNoticeForm(notice, null, null, AgendaEditor.Kind.Event, text, start, AgendaCalendar.NewEventEnd(start, habits.AgendaEventMinutes), false, AgendaRepeat.None,
            habits.AgendaRemind(false), NoticeAgenda.TodoText(notice), DateOnly.FromDateTime(now), typing, text.Confirm);
    }

    // From "修改": the event or the to-do the notice added. Switched to the other kind, the words go along as a start.
    private void OpenNoticeForm(Notice notice, AgendaEvent? item, AgendaTodo? todo, bool typing = true)
    {
        var habits = AgendaCenter.Habits;
        if (item is not null)
            ShowNoticeForm(notice, item.Id, null, AgendaEditor.Kind.Event, new NoticeEventText(item.Title, item.Detail, false), item.Start, item.End, item.AllDay, item.Repeat, item.Remind,
                item.Title, item.FirstDay, typing, false);
        else if (todo is not null)
        {
            var start = AgendaCalendar.NewEventStart(todo.Day ?? DateOnly.FromDateTime(DateTime.Now), DateTime.Now);
            ShowNoticeForm(notice, null, todo.Id, AgendaEditor.Kind.Todo, NoticeAgenda.Untitled(todo.Text), start, AgendaCalendar.NewEventEnd(start, habits.AgendaEventMinutes), false,
                AgendaRepeat.None, habits.AgendaRemind(false), todo.Text, todo.Day, typing, false);
        }
    }

    // text: the event's title and body to start from; repeat and remind: how it repeats (a series is shown by its first time, and a
    // change applies to every time of it) and its reminder, null for none. words and day: the to-do's. select: the title is for the
    // user to confirm, and takes the keyboard selected.
    private void ShowNoticeForm(Notice notice, string? eventId, string? todoId, AgendaEditor.Kind kind, NoticeEventText text, DateTime start, DateTime end, bool allDay,
        AgendaRepeat repeat, int? remind, string words, DateOnly? day, bool typing, bool select)
    {
        CloseNoticeForm();
        bool existing = eventId is not null || todoId is not null;
        var source = AgendaSource.From(notice);
        var editor = new AgendaEditor(Look, AgendaKeyboard, () => DateOnly.FromDateTime(DateTime.Now), kind, null,
            existing ? Loc.T("保存", "Save") : Loc.T("加入日程", "Add event"), existing ? Loc.T("保存", "Save") : Loc.T("加入待办", "Add to-do"),
            source: () => NoticeSourceLine(source));
        editor.FillEvent(text.Title, text.Body, start, end, allDay, repeat, remind);
        editor.FillTodo(words, day);
        var state = new NoticeFormState(notice.Id, editor, eventId, todoId);
        editor.Submitted += () => SaveNoticeForm(state);
        editor.Cancelled += () => { CloseNoticeForm(); RenderNotices(); };
        _noticeForm = state;
        RenderNotices();
        if (typing) editor.FocusText(AgendaBeginTyping, select);
    }

    // "来自 QQ · 小周" with the application's icon, as the planner's editor writes it.
    private FrameworkElement NoticeSourceLine(AgendaSource source)
    {
        var line = AgendaDraw.Words("", 11.5, 16, Look.Tertiary);
        var icon = AgendaSourceIcon(source, 13);
        icon.Margin = new Thickness(0, 0, 5, 0);
        line.Inlines.Add(new InlineUIContainer(icon) { BaselineAlignment = BaselineAlignment.Center });
        line.Inlines.Add(new Run(Loc.T("来自 ", "From ") + AgendaText.Source(source)));
        return line;
    }

    private void SaveNoticeForm(NoticeFormState state)
    {
        if (!ReferenceEquals(_noticeForm, state)) return;
        var editor = state.Editor;
        bool asTodo = editor.Showing == AgendaEditor.Kind.Todo;
        var todo = editor.Todo;
        var item = editor.Event;
        if (asTodo ? todo is null : item is null) return;
        var notice = _app.Notices.Hub.Notices.FirstOrDefault(n => n.Id == state.NoticeId);
        CloseNoticeForm();
        var book = _app.Agenda.Book;
        var now = DateTime.Now;
        if (state.EventId is { } eventId && book.FindEvent(eventId) is not null)
        {
            if (asTodo) { if (book.EventToTodo(eventId, todo!.Value.Day) is { } made) book.SetTodoText(made.Id, todo.Value.Text); }
            else { var v = item!.Value; book.UpdateEvent(eventId, v.Title, v.Start, v.End, v.AllDay, v.Body, v.Repeat, v.Remind); }
        }
        else if (state.TodoId is { } todoId && book.FindTodo(todoId) is not null)
        {
            if (asTodo) { book.SetTodoText(todoId, todo!.Value.Text); book.SetTodoDay(todoId, todo.Value.Day); }
            else { var v = item!.Value; book.TodoToEvent(todoId, v.Title, v.Start, v.End, v.AllDay, v.Body, v.Repeat, v.Remind); }
        }
        else if (notice is not null)
        {
            // New, or what it was to change is gone meanwhile (removed on the planner page): added afresh from the notice.
            var source = AgendaSource.From(notice);
            if (asTodo) book.AddTodo(todo!.Value.Text, todo.Value.Day, now, source);
            else { var v = item!.Value; book.AddEvent(v.Title, v.Start, v.End, v.AllDay, now, v.Body, source, v.Repeat, v.Remind); }
        }
        RenderNotices();
    }

    // Shuts the editor without saving; the keyboard goes back if it was in it.
    private void CloseNoticeForm()
    {
        if (_noticeForm is not { } state) return;
        _noticeForm = null;
        // The retained columns may now contain an empty editor host (and a hidden
        // list on narrow panels). Rebuild both when the notices page next appears.
        _pageKey = "";
        bool typing = state.Editor.IsKeyboardFocusWithin;
        state.Editor.ClosePopups();
        Detach(state.Editor);
        if (typing) AgendaEndTyping();
    }

    // RenderNotices with this notice in front: an editor for another one (or none) is shut.
    private void KeepNoticeForm(Notice? focus)
    {
        if (_noticeForm is { } state && state.NoticeId != focus?.Id) CloseNoticeForm();
    }

    // While the editor is open for the notice in front, the page is not built again for a tick or for data (UpdateNoticeRows): a
    // rebuild would take the keyboard and the input method's words away from the field being typed in.
    private bool NoticeFormKeepsPage(NoticeCenter center) => _noticeForm is { } state && FocusedNotice(center)?.Id == state.NoticeId;

    // The focus column while the editor is open for the notice: the editor alone, in the column's place. wide: whether it covers
    // the column only; on a narrower column it covers the whole page (RenderNotices lays it over the list).
    private FrameworkElement? NoticeFormColumn(Notice notice, out bool wide)
    {
        wide = true;
        if (_noticeForm is not { } state || state.NoticeId != notice.Id) return null;
        Detach(state.Editor);
        wide = FocusColumnWidth() >= EditorColumn;
        return new Grid { Margin = new Thickness(0, 4, wide ? 20 : 0, 0), Children = { state.Editor } };
    }

    // The focus column's width as RenderNotices shares the page: by proportion, the list never under ListMinimum.
    private double FocusColumnWidth()
    {
        double total = ContentCanvas.Width - PageMargin.Left - PageMargin.Right;
        if (!double.IsFinite(total) || total <= 0) return EditorColumn;
        double list = NoticeListWidth(total);
        return Math.Max(FocusMinimum, total - list) - 20;
    }

    private static void Detach(FrameworkElement form)
    {
        if (form.Parent is Panel panel) panel.Children.Remove(form);
        else if (form.Parent is ContentControl holder) holder.Content = null;
    }

    private bool NoticeFormOpen(Notice notice) => _noticeForm?.NoticeId == notice.Id;

    // The panel stays open while a month of the editor is open, and while the editor is open on the panel that has the keyboard.
    private bool NoticeFormHolds => _noticeForm is { } state && (state.Editor.PopupOpen || IsActive);

    // Esc closes a month of the editor first, then the editor, before it closes the panel.
    private bool NoticeFormEscape()
    {
        if (_noticeForm is not { } state) return false;
        if (state.Editor.PopupOpen) { state.Editor.ClosePopups(); return true; }
        CloseNoticeForm(); RenderNotices();
        return true;
    }

    // A press on the panel outside the editor while typing in it: the editor stays, the keyboard goes back. A press in the editor but
    // not in one of its boxes takes the keyboard from the box and leaves it with the panel, so the editor and the panel stay open.
    private void NoticeFormPressedAt(object? source)
    {
        if (_noticeForm is not { } state || !state.Editor.IsKeyboardFocusWithin || source is not DependencyObject pressed) return;
        bool inForm = false;
        for (var node = pressed; node is not null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is TextBoxBase) return;
            if (ReferenceEquals(node, state.Editor)) { inForm = true; break; }
        }
        if (inForm) { Keyboard.ClearFocus(); return; }
        AgendaEndTyping();
        Keyboard.ClearFocus();
    }
}
