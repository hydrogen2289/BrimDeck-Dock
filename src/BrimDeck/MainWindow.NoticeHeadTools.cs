using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// The tools at the right of the notices list's head: "未读", which lists only the unread notices; all read, which marks every
// notice the list covers as read; and the more button, whose menu holds what is used less often (pausing the reminders, the sync
// with Windows' notification center) and the clearing. What the list covers is what its family and search choose, whether only
// the unread ones show or not. The pause is also in the tray menu and the settings, and the head's count says until when it lasts.
public partial class MainWindow
{
    // The all read button of the head on screen, and what brings its state up to date (a row read in place leaves the head).
    private Action? _refreshAllRead;

    private StackPanel HeadTools(NoticeCenter center, bool sessionsHead)
    {
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(UnreadToggle());
        tools.Children.Add(AllReadButton(center, sessionsHead));
        tools.Children.Add(HeadMoreButton(center, sessionsHead));
        return tools;
    }

    // What the list covers under its family, its search and the state chosen under "Agent", the unread filter aside: the notices (a session's own among them, for
    // each session it lists), how many of its rows are unread (a session once), and what clearing it takes: every notice but one
    // still waited on, a reminder to come or a stopwatch running (NoticeHub.KeptByClearing), and the sessions that have ended.
    private sealed record NoticeScope(List<Notice> Notices, int Unread, List<Notice> Clearable, List<AgentSession> Ended, int Kept)
    {
        public int Cleared => Clearable.Count + Ended.Count;
    }

    private NoticeScope PageScope(NoticeCenter center)
    {
        var filter = NoticeFilter with { UnreadOnly = false };
        var terms = filter.Terms;
        var sessions = PageSessions();
        var chosen = new List<AgentSession>();
        if (filter.Family is NoticeFamily.All or NoticeFamily.Agents)
            foreach (var session in sessions.Values)
                if (ShownRank(session) && (terms.Count == 0 || NoticeSearch.Matches(SessionNotice(session), terms, filter.CodesHidden))) chosen.Add(session);
        var chosenKeys = chosen.Select(SessionNoticeKey).ToHashSet(StringComparer.Ordinal);
        var notices = new List<Notice>();
        var own = new List<Notice>();
        var unreadSessions = new HashSet<string>(StringComparer.Ordinal);
        int unread = 0;
        foreach (var notice in center.Hub.Notices)
        {
            bool fresh = !notice.Viewed || Fresh(notice);
            if (SessionOfHook(notice, sessions) is { } owner)
            {
                string key = SessionNoticeKey(owner);
                if (!chosenKeys.Contains(key)) continue;
                notices.Add(notice);
                if (fresh && unreadSessions.Add(key)) unread++;
                continue;
            }
            if (StatesChosen || !NoticePageFocus.Listed(notice, filter, _freshNotices, terms)) continue;
            notices.Add(notice); own.Add(notice);
            if (fresh) unread++;
        }
        var now = DateTimeOffset.UtcNow;
        var clearable = own.Where(notice => !NoticeHub.KeptByClearing(notice, now)).ToList();
        var ended = chosen.Where(session => session.State is AgentState.Done or AgentState.Idle or AgentState.Ended).ToList();
        return new(notices, unread, clearable, ended, own.Count - clearable.Count + chosen.Count - ended.Count);
    }

    // "未读": words on the head as its icon buttons are drawn, no fill until the pointer is on it; on, it keeps the selected fill
    // and the primary words, as the chosen page of the page switch does. Its words are centred by their ink at the scale in use,
    // in a face the line's height, or one device pixel taller where that centres them (InkCentredText.FitHeight; NoticeHead).
    private Button UnreadToggle()
    {
        bool on = NoticeUnread;
        string name = Loc.T("未读", "Unread");
        string? rest = on ? Look.FillSelected : null;
        var words = AgendaDraw.Label(name, 11, on ? Look.Primary : Look.Secondary);
        words.HorizontalAlignment = HorizontalAlignment.Center;
        // A height to start from: FitHeight changes one it is given and leaves an unset (NaN) height alone.
        var face = new Border { CornerRadius = new CornerRadius(6), Background = rest is null ? Brushes.Transparent : UI.Brush(rest), Padding = new Thickness(8, 0, 8, 0), Height = NoticeLines.HeadLine, Child = words };
        words.FitHeight(face, NoticeLines.HeadLine, name);
        var button = new Button { Content = face, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 2, 0), FocusVisualStyle = (Style)Application.Current.FindResource("PanelKeyboardFocus"), Template = NoticeButtonTemplate };
        Feel(button, (over, down) =>
        {
            face.Background = down ? UI.Brush(Look.Hex("pressed")) : rest is not null ? UI.Brush(rest) : over ? UI.Brush(Look.Hex("hover")) : Brushes.Transparent;
            words.Text.Foreground = UI.Brush(on || over ? Look.Primary : Look.Secondary);
        });
        button.Click += (_, _) => { if (on) { NoticeUnread = false; RenderNotices(); } else ShowUnreadOnly(); };
        AutomationProperties.SetName(button, name);
        if (on) AutomationProperties.SetItemStatus(button, Loc.T("已打开", "On"));
        return button;
    }

    // Two checks (Lucide's check-check, on its 24 unit box): every notice the list covers read at once. Dimmed while none is unread.
    private static readonly Geometry AllReadMark = FrozenGeometry("M 18,6 L 7,17 L 2,12 M 22,10 L 14.5,17.5 L 13,16");

    private Button AllReadButton(NoticeCenter center, bool sessions)
    {
        var mark = new Path { Data = AllReadMark, Stroke = UI.Brush(Look.Secondary), StrokeThickness = 2.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        var icon = new Viewbox { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = new Canvas { Width = 24, Height = 24, Children = { mark } } };
        var (button, _) = HeadButton(icon, () => false);
        ToolTipService.SetShowOnDisabled(button, true);
        void Refresh()
        {
            int count = PageScope(center).Unread;
            string name = count == 0 ? (sessions ? Loc.T("没有未读的会话", "No unread sessions") : Loc.T("没有未读的通知", "No unread notices"))
                : sessions ? Loc.T($"全部标为已读（{count} 个）", $"Mark all as read ({count})") : Loc.T($"全部标为已读（{count} 条）", $"Mark all as read ({count})");
            button.IsEnabled = count > 0;
            button.Opacity = count > 0 ? 1 : .4;
            button.Cursor = count > 0 ? Cursors.Hand : null;
            button.ToolTip = name;
            AutomationProperties.SetName(button, name);
        }
        Refresh();
        _refreshAllRead = Refresh;
        button.Click += (_, _) => MarkScopeRead(center);
        return button;
    }

    // Every notice the list covers is read for good, as one shown in the focus is (MarkReadOnPage): the dots go, and so do the
    // collapsed count and the page switch's dot. The unread list then leaves them out, as it does when chosen again.
    private void MarkScopeRead(NoticeCenter center)
    {
        var ids = new List<string>();
        foreach (var notice in PageScope(center).Notices)
        {
            if (_freshNotices.Contains(notice.Id)) _readOnPage[notice.Id] = notice.ReceivedAt;
            if (!notice.Viewed) ids.Add(notice.Id);
        }
        center.Hub.MarkViewed(ids);
        if (NoticeUnread) ShowUnreadOnly(); else RenderNotices();
    }

    private Button HeadMoreButton(NoticeCenter center, bool sessions)
    {
        string name = Loc.T("更多操作", "More");
        var glyph = new BrowserLabel { Text = "", FontFamily = NoticeIconFont, FontSize = 12, Foreground = UI.Brush(UI.Secondary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Button? self = null;
        bool Open() => self is not null && _shelfMenu is { IsOpen: true } open && ReferenceEquals(open.PlacementTarget, self);
        var (button, face) = HeadButton(glyph, Open);
        self = button;
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) =>
        {
            if (Open()) { CloseMenu(); return; }
            var menu = HeadMenu(center, sessions);
            menu.Opened += (_, _) => face.Background = UI.Brush(Look.Hex("pressed"));
            menu.Closed += (_, _) => face.Background = button.IsMouseOver ? UI.Brush(Look.Hex("hover")) : Brushes.Transparent;
            OpenMenu(menu, button, alignRight: true);
        };
        return button;
    }

    // The menu of the more button. Its rows are built for the list as it is when it opens.
    internal ContextMenu HeadMenu(NoticeCenter center, bool sessions)
    {
        var menu = NewMenu();
        menu.Items.Add(center.Paused
            ? Item(Loc.T("恢复提醒", "Resume reminders"), () => { center.Pause(null); RenderNotices(); }, HeadMenuIcons.Resume)
            : Item(Loc.T("暂停提醒 1 小时", "Pause reminders for 1 hour"), () => { center.Pause(TimeSpan.FromHours(1)); RenderNotices(); }, HeadMenuIcons.Pause));
        if (center.WindowsState != NoticeSourceState.Off && !sessions)
            menu.Items.Add(Item(Loc.T("同步 Windows 通知", "Sync Windows notifications"), () => _ = SyncWindowsNotices(), HeadMenuIcons.Sync));
        menu.Items.Add(Separator());
        var scope = PageScope(center);
        int cleared = scope.Cleared;
        string count = SessionsOnly(sessions, scope) ? Loc.T($"{cleared} 个", cleared.ToString()) : Loc.T($"{cleared} 条", cleared.ToString());
        menu.Items.Add(Item(ClearLabel(sessions, scope), () => ClearScope(center), MenuIcons.Delete, hint: count, danger: true, enabled: cleared > 0));
        return menu;
    }

    // "Agent" lists sessions, counted as "个", and may list agents' notices of no session known after them, counted as "条" as
    // every other notice is.
    private static bool SessionsOnly(bool sessions, NoticeScope scope) => sessions && scope.Clearable.Count == 0;

    // What the clearing names: what the search found, or the family's notices; under "Agent" the sessions that have ended, or
    // the family's notices when agents' notices of no session are among what goes.
    private string ClearLabel(bool sessions, NoticeScope scope)
    {
        if (NoticeFilter.Terms.Count > 0) return Loc.T("清除找到的通知", "Clear the notices found");
        if (SessionsOnly(sessions, scope)) return Loc.T("清除已结束的会话", "Clear ended sessions");
        return _noticeFamily switch
        {
            NoticeFamily.Apps => Loc.T("清除应用通知", "Clear app notices"),
            NoticeFamily.Agents => Loc.T("清除 Agent 通知", "Clear agent notices"),
            NoticeFamily.Mail => Loc.T("清除邮件", "Clear mail"),
            _ => Loc.T("清除全部通知", "Clear all notices")
        };
    }

    // Deletes what the list covers but what still waits (NoticeScope), from BrimDeck's own records only: no source is told
    // (NoticeCenter.Delete). An ended session goes as its delete button takes it (ForgetSession); its next report brings it back.
    // The count's place then says how many went and how many stayed, for as long as a sync's result.
    private void ClearScope(NoticeCenter center)
    {
        var scope = PageScope(center);
        if (scope.Cleared == 0) return;
        var gone = new List<Notice>(scope.Clearable);
        foreach (var session in scope.Ended)
        {
            center.CloseAsk(AgentKeys.For(session.Harness, session.Id));
            gone.AddRange(SessionHookNotices(session, center.Hub.Notices));
        }
        center.Delete(gone.DistinctBy(notice => notice.Id).ToList());
        foreach (var session in scope.Ended) _app.Agents?.Forget(session);
        _noticeFocus = null; _turnsOf = null; _turnShown = 0;
        int cleared = scope.Cleared, kept = scope.Kept;
        bool sessions = SessionsOnly(_noticeFamily == NoticeFamily.Agents, scope);
        string said = sessions
            ? kept > 0 ? Loc.T($"已清除 {cleared} 个 · 保留 {kept} 个进行中", $"Cleared {cleared} · kept {kept} in progress") : Loc.T($"已清除 {cleared} 个", $"Cleared {cleared}")
            : kept > 0 ? Loc.T($"已清除 {cleared} 条 · 保留 {kept} 条待处理", $"Cleared {cleared} · kept {kept} pending") : Loc.T($"已清除 {cleared} 条", $"Cleared {cleared}");
        ShowNoticeSync(said);
        HoldNoticeSaid();
    }

    // A 24 by 20 button of the head as the others are drawn: no fill until the pointer is on it. held: whether it shows pressed
    // (its menu is open).
    private (Button Button, Border Face) HeadButton(UIElement content, Func<bool> held)
    {
        var face = new Border { CornerRadius = new CornerRadius(6), Width = 24, Height = NoticeLines.HeadLine, Background = Brushes.Transparent, Child = content };
        var button = new Button { Content = face, Cursor = Cursors.Hand, FocusVisualStyle = (Style)Application.Current.FindResource("PanelKeyboardFocus"), Template = NoticeButtonTemplate };
        Feel(button, (over, down) => face.Background = down || held() ? UI.Brush(Look.Hex("pressed")) : over ? UI.Brush(Look.Hex("hover")) : Brushes.Transparent);
        return (button, face);
    }

    // The menu's icons, drawn as its others are: 14 DIP lines on a 16 grid (MenuIcons). Lucide's moon, play and refresh-cw.
    private static class HeadMenuIcons
    {
        public const string Pause = "M 8,2 A 4,4 0 0 0 14,8 A 6,6 0 1 1 8,2 Z";
        public const string Resume = "M 5,3 V 13 L 13,8 Z";
        public const string Sync = "M 2,8 A 6,6 0 0 1 8,2 A 6.5,6.5 0 0 1 12.5,3.8 L 14,5.3 M 14,2 V 5.3 H 10.7 M 14,8 A 6,6 0 0 1 8,14 A 6.5,6.5 0 0 1 3.5,12.2 L 2,10.7 M 5.3,10.7 H 2 V 14";
    }
}
