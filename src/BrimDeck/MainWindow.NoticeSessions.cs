using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The coding agents' sessions on the notices page. A session takes one row, which changes in place as the session moves on
// (working, waiting for the user, finished), in place of the notices its hooks send for each moment: those still show on the
// island, and the page hides them while their session is known. "Agent" lists the sessions, the most urgent first; "全部" puts
// each among the other notices by when it last changed. While the panel is open the rows keep their places; they are sorted
// again when the page comes into view.
//
// A session's row is a notice of the page's own, never in the hub (and never saved): its words and its revision follow the
// session, so the list and the focus are built again by the page's usual comparison of rows. The focus of a session shows its
// state, its name, and what it waits for (the approval's or the question's own notice, with its buttons), what it was asked, or
// what it said last; its clock button lists the session's turns in place of the notices.
public partial class MainWindow
{
    private const string SessionKeyPrefix = "agent-session:";
    // The page's notice of each session, by the notice's key, with what it was last drawn from.
    private readonly Dictionary<string, (Notice Notice, string Look)> _sessionNotices = new(StringComparer.Ordinal);
    // Where each session stands in the list while the panel is open: its rank (the most urgent first, for "Agent") and its time
    // (for "全部"), as they were when it was first listed.
    private readonly Dictionary<string, (int Rank, long Time)> _sessionPlaces = new(StringComparer.Ordinal);
    // The session whose turns the list shows in place of the notices, and the turn in the focus (0: the newest).
    private string? _turnsOf;
    private int _turnShown;
    private bool _sessionsSubscribed;

    private void SubscribeSessions()
    {
        if (_sessionsSubscribed || _app.Agents is null) return;
        _sessionsSubscribed = true;
        _app.Agents.Changed += NoticesChanged;
    }

    private void UnsubscribeSessions()
    {
        if (_sessionsSubscribed && _app.Agents is not null) _app.Agents.Changed -= NoticesChanged;
        _sessionsSubscribed = false;
        _sessionNotices.Clear();
        _sessionPlaces.Clear();
    }

    // The page comes into view, or the panel closed: the rows are placed afresh, and the turns give way to the list.
    private void ResetSessionPlaces()
    {
        _sessionPlaces.Clear();
        _turnsOf = null; _turnShown = 0;
    }

    private static bool IsSession(Notice notice) => notice.ReplaceKey is { } key && key.StartsWith(SessionKeyPrefix, StringComparison.Ordinal);

    private static string SessionNoticeKey(AgentSession session) => SessionKeyPrefix + session.Harness + ":" + session.Id;

    // The sessions the page knows of, by their notices' keys.
    private Dictionary<string, AgentSession> PageSessions()
    {
        var sessions = new Dictionary<string, AgentSession>(StringComparer.Ordinal);
        if (_app.Agents is { } agents && Settings.NoticesEnabled)
            foreach (var session in agents.All) sessions[SessionNoticeKey(session)] = session;
        foreach (var gone in _sessionNotices.Keys.Where(key => !sessions.ContainsKey(key)).ToList()) _sessionNotices.Remove(gone);
        return sessions;
    }

    private AgentSession? SessionOf(Notice notice) => IsSession(notice) && _app.Agents is { } agents ? agents.All.FirstOrDefault(s => SessionNoticeKey(s) == notice.ReplaceKey) : null;

    // The session a notice of an agent's hook belongs to (an approval, a question, a finished turn, a start), while the page knows
    // it; such a notice is not listed, its session's row stands for it. A test notice (an example sent from the settings) has none.
    private static AgentSession? SessionOfHook(Notice notice, Dictionary<string, AgentSession> sessions)
    {
        if (notice.Origin == NoticeOrigin.Test || sessions.Count == 0) return null;
        var owner = AgentKeys.Ask(notice.ReplaceKey) ?? AgentKeys.Done(notice.ReplaceKey) ?? AgentKeys.Started(notice.ReplaceKey);
        return owner is var (harness, id) && sessions.TryGetValue(SessionKeyPrefix + harness + ":" + id, out var session) ? session : null;
    }

    // The page's notice of a session, the same object for as long as the session is known, its revision moved on with each change.
    private Notice SessionNotice(AgentSession session)
    {
        string key = SessionNoticeKey(session);
        var state = session.State;
        string look = string.Join('\u0001', session.Shown, session.Name, session.Project, state, session.UpdatedAt.UtcTicks, session.Since.UtcTicks, session.Prompt,
            session.Message, session.Turns.Count, session.Turns.Count > 0 ? session.Turns[^1].End : AgentTurnEnd.Running, session.Icon);
        if (_sessionNotices.TryGetValue(key, out var kept) && kept.Look == look) return kept.Notice;
        var notice = kept.Notice ?? new Notice { Id = key, ReplaceKey = key, InstanceKey = key, Origin = NoticeOrigin.Internal, Viewed = true, Category = NoticeCategory.Info };
        notice.AppKey = "cli:" + session.Name; notice.AppName = session.Name; notice.AppId = session.Harness;
        notice.Title = session.Shown; notice.Context = session.Project; notice.Body = "";
        notice.IconRef = session.Icon ?? AgentIcons.Ref(session.Harness);
        notice.CreatedAt = session.StartedAt; notice.ReceivedAt = notice.UpdatedAt = session.UpdatedAt;
        notice.Revision++;
        _sessionNotices[key] = (notice, look);
        return notice;
    }

    // The list's notices with the sessions among them: none while another family is chosen, only those with unread notices while
    // only unread notices are listed (Listed's _sessionsUnread); under "Agent" first, the most urgent first; under "全部" by when
    // each last changed. A search finds a session by its name, its tool and its folder.
    private List<Notice> WithSessions(List<Notice> heads, NoticeListFilter filter, IReadOnlyList<string> terms, Dictionary<string, AgentSession> sessions)
    {
        if (sessions.Count == 0 || filter.Family is not (NoticeFamily.All or NoticeFamily.Agents)) return heads;
        var listed = new List<(Notice Notice, int Rank, long Time)>();
        foreach (var (key, session) in sessions)
        {
            if (filter.UnreadOnly && !_sessionsUnread.GetValueOrDefault(key).Listed) continue;
            if (filter.Family == NoticeFamily.Agents && !ShownRank(session)) continue;
            var notice = SessionNotice(session);
            if (terms.Count > 0 && !NoticeSearch.Matches(notice, terms, filter.CodesHidden)) continue;
            if (!_sessionPlaces.TryGetValue(key, out var place)) _sessionPlaces[key] = place = (SessionRank(session), session.UpdatedAt.UtcTicks);
            listed.Add((notice, place.Rank, place.Time));
        }
        if (filter.Family == NoticeFamily.Agents)
            return [.. listed.OrderBy(s => s.Rank).ThenByDescending(s => s.Time).Select(s => s.Notice), .. StatesChosen ? [] : heads];
        // Both are newest first: the sessions go in among the notices by time.
        var merged = new List<Notice>(heads.Count + listed.Count);
        var queue = new Queue<(Notice Notice, int Rank, long Time)>(listed.OrderByDescending(s => s.Time));
        foreach (var head in heads)
        {
            while (queue.Count > 0 && queue.Peek().Time >= head.ReceivedAt.UtcTicks) merged.Add(queue.Dequeue().Notice);
            merged.Add(head);
        }
        while (queue.Count > 0) merged.Add(queue.Dequeue().Notice);
        return merged;
    }

    // The order of "Agent": waiting for the user, working, finished, idle, and history last (idle for a day: AgentSessions.
    // RecordAfter), which the head's counts leave out.
    private static int SessionRank(AgentSession session) => session.State switch
    {
        AgentState.Approval or AgentState.Question => 0, AgentState.Working => 1, AgentState.Done => 2, AgentState.Ended => 4, _ => 3
    };

    // The session's state in the words of the collapsed row (AgentStateName) and its color: waiting yellow, working blue,
    // finished green, the rest grey.
    private static (string Text, string Color) SessionWord(AgentSession session) => SessionWord(session.State);

    private static (string Text, string Color) SessionWord(AgentState state) => (AgentStateName(state), state switch
    {
        AgentState.Approval or AgentState.Question => WaitColor,
        AgentState.Working => WorkColor,
        AgentState.Done => CallColor,
        _ => UI.Tertiary
    });

    // A turn's state: the running one the session's, a finished one green, a stopped one grey, one whose end no report told grey.
    private static (string Text, string Color) TurnWord(AgentTurn turn, AgentSession session) => turn.End switch
    {
        AgentTurnEnd.Done => (AgentStateName(AgentState.Done), CallColor),
        AgentTurnEnd.Stopped => (Loc.T("已停止", "Stopped"), UI.Tertiary),
        AgentTurnEnd.Unknown => (Loc.T("结果未知", "Ending unknown"), UI.Tertiary),
        _ => SessionWord(session.State is AgentState.Done or AgentState.Idle or AgentState.Ended ? AgentState.Working : session.State)
    };

    // A length of time in whole minutes: "不到 1 分钟", "9 分钟", "1 小时 5 分钟", and from a day on "3 天 4 小时".
    private static string Minutes(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return Loc.T("不到 1 分钟", "under a minute");
        if (span < TimeSpan.FromHours(1)) return Loc.T($"{(int)span.TotalMinutes} 分钟", $"{(int)span.TotalMinutes} min");
        if (span < TimeSpan.FromDays(1)) return Loc.T($"{(int)span.TotalHours} 小时 {span.Minutes} 分钟", $"{(int)span.TotalHours} h {span.Minutes} min");
        return Loc.T($"{(int)span.TotalDays} 天 {span.Hours} 小时", $"{(int)span.TotalDays} d {span.Hours} h");
    }

    // What the focus's status line says on the right: how long it has waited, worked, or took.
    private string SessionMeta(AgentSession session, DateTimeOffset now) => session.State switch
    {
        AgentState.Approval or AgentState.Question => Loc.T("已等待 ", "Waiting for ") + Minutes(now - session.UpdatedAt),
        AgentState.Working => Loc.T("已运行 ", "Running for ") + Minutes(now - session.Since),
        AgentState.Done or AgentState.Idle or AgentState.Ended when session.Turns.Count > 0 && session.Turns[^1] is { End: AgentTurnEnd.Done, EndedAt: { } ended } => Loc.T("用时 ", "Took ") + Minutes(ended - session.Turns[^1].StartedAt),
        _ => ""
    };


    private static string TurnTime(AgentTurn turn, DateTimeOffset now)
        => turn.EndedAt is { } ended ? Loc.T("用时 ", "took ") + Minutes(ended - turn.StartedAt) : Loc.T("已运行 ", "running for ") + Minutes(now - turn.StartedAt);

    private static string Clock(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        return local.ToString(local.Date == now.ToLocalTime().Date ? "HH:mm" : "MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    // The session's approval or question that the hub holds, while it waits.
    private static Notice? AskOf(AgentSession session, NoticeCenter center)
        => AgentStacks.Waits(session) ? center.Hub.Notices.FirstOrDefault(n => AgentKeys.Ask(n.ReplaceKey) is var (harness, id) && harness == session.Harness && id == session.Id) : null;

    // The session's turns, the newest first.
    private static List<AgentTurn> TurnsOf(AgentSession session) => [.. session.Turns.Reverse()];

    // ----- The focus of a session -----

    private FrameworkElement SessionColumn(Notice notice, AgentSession session, NoticeCenter center, DateTimeOffset now, bool allWords)
    {
        var turns = TurnsOf(session);
        bool past = _turnsOf == SessionNoticeKey(session) && _turnShown > 0 && _turnShown < turns.Count;
        // Waiting for the user, its approval or its question with their buttons, under the session's name.
        if (!past && AskOf(session, center) is { } ask) return FocusColumn(ask, center, now, allWords, session);

        _focusScroll = null;
        _focusWords.Clear();
        var column = new Grid { Margin = new Thickness(0, 4, 20, 0), ClipToBounds = false };
        var glow = new Border { Height = 300, Margin = new Thickness(-60, -64, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        PaintGlow(glow, notice);
        _focusGlow = (glow, notice);
        column.Children.Add(glow);
        var stack = new DockPanel { LastChildFill = true };
        column.Children.Add(stack);

        var turn = past ? turns[_turnShown] : null;
        var (status, color) = turn is not null ? TurnWord(turn, session) : SessionWord(session);
        string aside = turn is not null ? Loc.T($"{Clock(turn.StartedAt, now)} 开始 · ", $"Started {Clock(turn.StartedAt, now)} · ") + TurnTime(turn, now) : SessionMeta(session, now);
        stack.Children.Add(StatusLine(status, color, aside));
        stack.Children.Add(SessionHero(notice, session, center, null));

        var buttons = SessionButtons(session, center);
        DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom); stack.Children.Add(buttons);

        // What the turn is about, the same for the current turn and an earlier one: its prompt, and once it finished or was stopped,
        // what it said last. A prompt no hook told and the transcript did not give (the turn began before BrimDeck saw the
        // session) is left out.
        var words = new StackPanel { Margin = new Thickness(0, 0, 0, WordsFadeHeight) };
        void Words(string label, string text, double gap = 0)
        {
            var head = UI.Fixed(label, 11.5, 16, UI.Tertiary); head.Margin = new Thickness(0, gap, 0, 4); words.Children.Add(head);
            words.Children.Add(SelectableWords(text, 13, 21, UI.Primary, line: false));
        }
        var shown = turn ?? (turns.Count > 0 ? turns[0] : null);
        // The current turn's prompt: the session's last words from its tool may be what it asks ("需要你选择"), not the prompt.
        string prompt = shown?.Prompt is { Length: > 0 } asked ? asked : turn is null ? session.Prompt : "";
        bool ended = turn is not null ? turn.End != AgentTurnEnd.Running : session.State is AgentState.Done or AgentState.Idle or AgentState.Ended;
        string reply = shown?.Reply is { Length: > 0 } said ? said : turn is null && ended ? session.Message : "";
        if (turn is null && session.State == AgentState.Started && prompt.Length == 0)
            words.Children.Add(SelectableWords(Loc.T("会话已开始，尚未收到指令。", "The session started; no prompt yet."), 13, 21, UI.Primary, line: false));
        if (prompt.Length > 0) Words(Loc.T("指令", "Prompt"), prompt);
        if (ended)
        {
            bool stopped = shown?.End == AgentTurnEnd.Stopped;
            string label = stopped ? Loc.T("停止前的回复", "Last reply before it stopped") : Loc.T("回复", "Reply");
            Words(label, reply.Length > 0 ? reply : stopped ? Loc.T("这一轮在回复前被停止。", "The turn was stopped before any reply.")
                : shown?.End == AgentTurnEnd.Unknown ? Loc.T("这一轮没有报告结束，结果未知。", "The turn never reported its end.") : Loc.T("这一轮没有回复。", "No reply in this turn."), prompt.Length > 0 ? 12 : 0);
        }
        var scroll = new ScrollViewer { Content = words, Margin = new Thickness(0, 14, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false, PanningMode = PanningMode.VerticalOnly, Background = Brushes.Transparent };
        _focusScroll = PassWheel(scroll);
        NoticeFade.Foot(scroll, WordsFadeHeight);
        stack.Children.Add(scroll);
        return column;
    }

    // A dot and words beside it on one line, both centred in its height: the words by their letters as drawn (AgendaDraw.Label),
    // since the panel font's Chinese sits about 1 DIP low in its line box, which left the dot above the words' middle.
    internal static StackPanel DotWords(string text, double size, double height, string dot, string color, double gap, FontWeight? weight = null)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        line.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = UI.Brush(dot), Margin = new Thickness(0, 0, gap, 0), VerticalAlignment = VerticalAlignment.Center });
        var words = AgendaDraw.Label(text, size, color, weight);
        var box = new Border { Height = height, Child = words, VerticalAlignment = VerticalAlignment.Center };
        words.FitHeight(box, height, text);
        line.Children.Add(box);
        return line;
    }

    // The status line of the focus: a dot and the state in its color, and on the right what goes with it.
    private static DockPanel StatusLine(string status, string color, string aside)
    {
        var meta = new DockPanel { Height = 20 };
        DockPanel.SetDock(meta, System.Windows.Controls.Dock.Top);
        meta.Children.Add(DotWords(status, 12, 20, color, color, 6, FontWeights.SemiBold));
        var asideText = UI.Fixed(aside, 11.5, 20, UI.Tertiary); asideText.HorizontalAlignment = HorizontalAlignment.Right;
        meta.Children.Add(asideText);
        return meta;
    }

    // The tool's icon as the cover, the tool and the folder, the session's name, and (for an approval or a question) what it asks.
    private Grid SessionHero(Notice notice, AgentSession session, NoticeCenter center, string? asks)
    {
        var hero = new Grid { Margin = new Thickness(0, 12, 0, 0), Background = Brushes.Transparent };
        DockPanel.SetDock(hero, System.Windows.Controls.Dock.Top);
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hero.ColumnDefinitions.Add(new ColumnDefinition());
        var cover = new Viewbox { Width = 56, Height = 56, Stretch = Stretch.Uniform, Child = NoticePlate(notice, 56), VerticalAlignment = VerticalAlignment.Center };
        hero.Children.Add(cover);
        var who = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(who, 1); hero.Children.Add(who);
        who.Children.Add(TrimmedLine(SelectableWords(session.Name + (session.Project.Length > 0 ? " · " + session.Project : ""), 12, 17, UI.Secondary, line: true)));
        var title = SelectableWords(session.Shown, 19, 25, UI.Primary, line: true, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 2, 0, 0);
        who.Children.Add(TrimmedLine(title));
        if (asks is { Length: > 0 }) { var line = SelectableWords(asks, 12, 17, UI.Tertiary, line: true); line.Margin = new Thickness(0, 2, 0, 0); who.Children.Add(TrimmedLine(line)); }
        hero.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool narrow = e.NewSize.Width < HeroNarrow;
            cover.Width = cover.Height = narrow ? 40 : 56;
            who.Margin = new Thickness(narrow ? 10 : 14, 0, 0, 0);
        };
        return hero;
    }

    // The buttons of a session that does not wait, as every session's focus has them: delete first, as every notice's, then its turns.
    private NoticeButtons SessionButtons(AgentSession session, NoticeCenter center)
    {
        var row = new NoticeButtons { Margin = new Thickness(0, 12, 0, 0) };
        row.Children.Add(SessionDeleteButton(session, center));
        row.Children.Add(TurnsButton(session));
        return row;
    }

    // Delete, the same in every state of a session: it takes the session off the list with the notices of its moments (an
    // approval or a question it waits on is handed back to the tool, which asks in its own window). Its next report brings it back.
    private Button SessionDeleteButton(AgentSession session, NoticeCenter center)
    {
        string name = Loc.T("从列表中删除这个会话", "Delete this session from the list");
        var delete = GlyphPill("", name, () => ForgetSession(session, center));
        delete.Margin = new Thickness(0);
        return delete;
    }

    // The clock: lists the session's turns in place of the notices, or the notices again.
    private Button TurnsButton(AgentSession session)
    {
        string key = SessionNoticeKey(session);
        bool on = _turnsOf == key;
        string name = on ? Loc.T("返回列表", "Back to the list") : Loc.T("查看各轮记录", "Show the turns");
        var button = PillButton("", name, () => { _turnsOf = on ? null : key; _turnShown = 0; RenderNotices(); }, fill: on ? UI.FillSelected : null);
        var face = (Border)button.Content;
        face.Child = new BrowserLabel { Text = "", FontFamily = NoticeIconFont, FontSize = 13, Foreground = UI.Brush(UI.Primary), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        face.Padding = new Thickness(0); button.Width = 32; button.ToolTip = name;
        if (on) AutomationProperties.SetItemStatus(button, Loc.T("已打开", "On"));
        return button;
    }

    // Takes the session off the page with the notices of its moments that the hub keeps; an approval or a question it waits on is
    // deleted too, which hands it back to the tool.
    private void ForgetSession(AgentSession session, NoticeCenter center)
    {
        // A hook that waits for the answer hears that it was dismissed, and the tool asks in its own window.
        center.CloseAsk(AgentKeys.For(session.Harness, session.Id));
        center.Delete(SessionHookNotices(session, center.Hub.Notices).ToList());
        _app.Agents?.Forget(session);
        _noticeFocus = null; _turnsOf = null; _turnShown = 0;
        RenderNotices();
    }

    // The notices of a session's moments that the hub keeps (its approvals, questions, starts and finished turns).
    private static IEnumerable<Notice> SessionHookNotices(AgentSession session, IEnumerable<Notice> notices)
        => notices.Where(notice => (AgentKeys.Done(notice.ReplaceKey) ?? AgentKeys.Started(notice.ReplaceKey) ?? AgentKeys.Ask(notice.ReplaceKey)) is var (harness, id)
            && harness == session.Harness && id == session.Id);

    // ----- The list's head and the turns -----

    // The state chosen in the head of "Agent" (a SessionRank from 0 to 3), or none. "Agent" then lists only the sessions in it, not
    // the agents' notices of no session; it lasts in memory, as "未读" does.
    private int? _sessionRank;

    private bool StatesChosen => _noticeFamily == NoticeFamily.Agents && _sessionRank is not null;

    private bool ShownRank(AgentSession session) => _sessionRank is not { } rank || SessionRank(session) == rank;

    // The states counted in the head, in their order (SessionRank) and colors.
    private static (string Text, string Color) RankWord(int rank) => rank switch
    {
        0 => (Loc.T("待处理", "waiting"), WaitColor),
        1 => (AgentStateName(AgentState.Working), WorkColor),
        2 => (AgentStateName(AgentState.Done), CallColor),
        _ => (AgentStateName(AgentState.Idle), UI.Tertiary)
    };

    // What the list says when a chosen state has no session to list.
    private static string NoSessionsIn(int rank, bool unread)
    {
        string text = RankWord(rank).Text;
        return unread ? Loc.T($"没有未读的{text}会话", $"No unread {text.ToLowerInvariant()} sessions") : Loc.T($"没有{text}的会话", $"No {text.ToLowerInvariant()} sessions");
    }

    // Under the head of "Agent": how many sessions are in each state, in the states' colors; only states that have any, and the
    // one chosen. A click on a state lists only its sessions, a click on it again all of them; the chosen one keeps the selected
    // fill, as "未读" does. The words keep their place: each state's fill reaches 4 beyond them on each side.
    private FrameworkElement SessionSummary(IEnumerable<AgentSession> sessions)
    {
        var line = new WrapPanel { Margin = new Thickness(-4, 2, 0, 0) };
        DockPanel.SetDock(line, System.Windows.Controls.Dock.Top);
        var all = sessions.ToList();
        var spoken = new List<string>();
        for (int rank = 0; rank <= 3; rank++)
        {
            int count = all.Count(s => SessionRank(s) == rank);
            bool on = _sessionRank == rank;
            if (count == 0 && !on) continue;
            var (text, color) = RankWord(rank);
            string words = $"{count} {text}";
            var item = DotWords(words, 11, 16, color, on ? Look.Primary : UI.Secondary, 4);
            var face = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 1, 4, 1), Background = on ? UI.Brush(Look.FillSelected) : Brushes.Transparent, Child = item };
            var button = new Button { Content = face, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 2, 0), FocusVisualStyle = (Style)Application.Current.FindResource("PanelKeyboardFocus"), Template = NoticeButtonTemplate };
            Feel(button, (over, down) => face.Background = down ? UI.Brush(Look.Hex("pressed")) : on ? UI.Brush(Look.FillSelected) : over ? UI.Brush(Look.Hex("hover")) : Brushes.Transparent);
            int chosen = rank;
            button.Click += (_, _) => { _shownFilter = null; ChangeNoticeList(() => _sessionRank = on ? null : chosen); };
            if (rank == 3)
                button.ToolTip = Loc.T("已完成超过 10 分钟、运行中超过 30 分钟无响应，以及已停止或尚未收到指令的会话。超过 24 小时无响应后不再计入。",
                    "Finished over 10 minutes ago, silent for 30 minutes while working, stopped, or not prompted yet. After 24 hours of silence it is no longer counted.");
            AutomationProperties.SetName(button, words);
            if (on) AutomationProperties.SetItemStatus(button, Loc.T("已选中", "Selected"));
            line.Children.Add(button);
            spoken.Add(words);
        }
        AutomationProperties.SetName(line, string.Join(", ", spoken));
        return line;
    }

    // The session's turns in place of the notices: back to the list, how many turns and their time together, then a row a turn,
    // the newest first, with its prompt, when it started, how it ended and how long it took. A row puts its turn in the focus.
    private FrameworkElement TurnsColumn(AgentSession session, DateTimeOffset now)
    {
        var column = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        // The hairline on its left can be dragged (NoticeListDivider).
        var border = new Border { BorderBrush = UI.Brush(UI.Hairline), BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(ListPadding, 0, 0, 0), Child = new Grid { Children = { column, NoticeListDivider() } } };
        var turns = TurnsOf(session);
        var head = new DroppingLine { Height = 22 };
        DockPanel.SetDock(head, System.Windows.Controls.Dock.Top); column.Children.Add(head);
        string backName = Loc.T("返回会话列表", "Back to the sessions");
        var back = IconToggle("", backName, () => { _turnsOf = null; _turnShown = 0; RenderNotices(); });
        back.Margin = new Thickness(-6, 0, 2, 0);
        head.Children.Add(back);
        head.Children.Add(UI.Fixed(Loc.T($"{turns.Count} 轮", Loc.Count(turns.Count, "turn", "turns")), 15, 20, UI.Primary, FontWeights.SemiBold));
        var total = TimeSpan.FromTicks(turns.Sum(t => ((t.EndedAt ?? now) - t.StartedAt).Ticks));
        var sum = UI.Fixed(Loc.T("合计 ", "") + Minutes(total) + Loc.T("", " in all"), 11.5, 20, UI.Tertiary);
        sum.Margin = new Thickness(8, 0, 0, 0);
        head.Children.Add(sum);
        // The total counts each turn from its start to its end; the time between turns is left out. After it, how long ago the
        // session's first turn began, which may be days; left out where the column is too narrow for it whole.
        var first = turns.Count > 0 && turns[^1].StartedAt < session.StartedAt ? turns[^1].StartedAt : session.StartedAt;
        head.Children.Add(UI.Fixed(Loc.T(" · 距第一轮开始 ", " · started ") + Minutes(now - first) + Loc.T("", " ago"), 11.5, 20, UI.Tertiary));

        var list = new StackPanel { Margin = new Thickness(0, 0, 0, FadeHeight) };
        for (int i = 0; i < turns.Count; i++) list.Children.Add(TurnRow(turns[i], session, i, now));
        if (turns.Count == 0)
        {
            var none = UI.Fixed(Loc.T("还没有记录到完整的一轮", "No turn recorded yet"), 12, 18, UI.Tertiary);
            none.Margin = new Thickness(8, 6, 0, 0); list.Children.Add(none);
        }
        var scroll = new ScrollViewer { Content = list, Margin = new Thickness(-8, NoticeListGap, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, PanningMode = PanningMode.VerticalOnly };
        _pageScroll = PassWheel(scroll);
        NoticeFade.Rows(scroll, list, FadeHeight);
        column.Children.Add(scroll);
        return border;
    }

    private FrameworkElement TurnRow(AgentTurn turn, AgentSession session, int index, DateTimeOffset now)
    {
        bool selected = index == _turnShown;
        var row = new Border { CornerRadius = new CornerRadius(PanelTheme.Corner(10)), Padding = new Thickness(8, 7, 8, 7), Cursor = Cursors.Hand };
        var texts = new NoticeRowTexts();
        row.Child = texts;
        var prompt = UI.Fixed(turn.Prompt.Length > 0 ? turn.Prompt : Loc.T("（没有收到指令）", "(no prompt received)"), 12.5, NoticeLines.RowTitleLine, UI.Primary, FontWeights.SemiBold);
        prompt.TextTrimming = TextTrimming.CharacterEllipsis;
        texts.Children.Add(prompt);
        var when = UI.Fixed(Clock(turn.StartedAt, now), 11, NoticeLines.RowTitleLine, UI.Tertiary);
        texts.Children.Add(when);
        var (word, color) = TurnWord(turn, session);
        var second = new BrowserLabel { FontFamily = UI.PanelFont, FontSize = 12, LineHeight = NoticeLines.RowPreviewLine, Foreground = UI.Brush(UI.Secondary), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        second.Inlines.Add(new System.Windows.Documents.Run(word) { Foreground = UI.Brush(color) });
        second.Inlines.Add(new System.Windows.Documents.Run(" · " + TurnTime(turn, now)));
        texts.Children.Add(second);
        bool over = false, down = false;
        void Paint()
        {
            string? fill = down ? "pressed" : selected ? "fillSelected" : over ? "hover" : null;
            row.Background = UI.Brush(fill is null ? "Transparent" : PanelTheme.Hex(fill));
            when.Foreground = UI.Brush(fill is null ? UI.Tertiary : UI.Secondary);
            BrowserLabel.RefreshBackground(texts);
        }
        Paint();
        void Pick() { if (_turnShown == index) return; _turnShown = index; RenderNotices(); }
        row.MouseEnter += (_, _) => { over = true; Paint(); };
        row.MouseLeave += (_, _) => { over = false; down = false; Paint(); };
        row.PreviewMouseLeftButtonDown += (_, _) => { down = true; Paint(); };
        row.MouseLeftButtonUp += (_, e) => { down = false; Paint(); Pick(); e.Handled = true; };
        row.Focusable = true;
        row.FocusVisualStyle = (Style)Application.Current.FindResource("PanelRowKeyboardFocus");
        row.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space && e.OriginalSource == row) { Pick(); e.Handled = true; } };
        AutomationProperties.SetName(row, turn.Prompt + ", " + word + ", " + TurnTime(turn, now));
        return row;
    }
}
