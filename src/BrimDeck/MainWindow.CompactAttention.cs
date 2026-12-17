using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The collapsed row's notices (CompactPart.Notices): the unread notices (MainWindow.NoticeStrip.cs) and the coding agents'
// sessions (MainWindow.AgentStrip.cs, DeckSettings.NoticeStripAgents), in one place. Apart (the default) they are two groups side
// by side, the agents first, each with its own words; merged (DeckSettings.NoticeAgentsMerged) the sessions' and the
// applications' icons stack in one group, the one that most needs the user in front, with one word or number after it.
//
// The part is a fixed part, and a surface is never narrower than its fixed parts (CompactMusicLayout.RequiredWidth). With auto
// width the surface takes what it asks for. With a width of its own it keeps that width: the row shows the whole part gliding
// through a narrower window (CompactScroll, MainWindow.Music.cs), no narrower than its smallest form below. The column on a side
// edge has no room to glide in: there the part gives up what does not fit, one step at a time (level).
//   0: everything, the newest notice's words (DeckSettings.NoticeStripSummary) at most NoticeSummaryMost wide.
//   1: without the newest notice's words; the unread total shows again for a single notice.
//   2: the agents say nothing in words; their state stays in the front icon's ring and badge. The unread total stays.
//   3: one icon for each group (merged: the front icon), with the unread total.
public partial class MainWindow
{
    private const int AttentionLevels = 4;

    private FrameworkElement? CompactAttention(double scale, int level)
    {
        double summary = level == 0 ? NoticeSummaryMost * CompactMusicLayout.SafeScale(scale) : 0;
        if (Settings.NoticeAgentsMerged) return MergedAttention(scale, level, summary);
        var agents = AgentStrip(scale, words: level <= 1, single: level >= 3);
        var notices = NoticeStrip(scale, single: level >= 3, summary);
        if (agents is null || notices is null) return agents ?? notices;
        double s = CompactMusicLayout.SafeScale(scale), gap = CompactMusicLayout.Whole(8 * s);
        var both = new Grid { Width = agents.Width + gap + notices.Width, Height = Math.Max(agents.Height, notices.Height), Background = Brushes.Transparent };
        // The two groups share one midline (CompactLine): the agents' group is taller by its state rings.
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        agents.HorizontalAlignment = HorizontalAlignment.Left; agents.VerticalAlignment = VerticalAlignment.Top; agents.Margin = new Thickness(0, CompactLine.Top(both.Height, agents.Height, dpi), 0, 0);
        notices.HorizontalAlignment = HorizontalAlignment.Left; notices.VerticalAlignment = VerticalAlignment.Top; notices.Margin = new Thickness(agents.Width + gap, CompactLine.Top(both.Height, notices.Height, dpi), 0, 0);
        both.Children.Add(agents); both.Children.Add(notices);
        return both;
    }

    // One stack of the sessions and the applications, most urgent first: the sessions waiting for the user, an unread call, the
    // applications with unread notices (newest first), the working sessions, the finished ones. Its words: what the waiting
    // sessions wait for, then the unread total; without either, what the agents are doing.
    private FrameworkElement? MergedAttention(double scale, int level, double summary)
    {
        var sessions = AgentStripContent();
        var (count, apps) = NoticeStripContent();
        _agentStripShown = AgentStripKey(sessions); _noticeStripShown = NoticeStripKey(count, apps);
        _compactAgents = null; _compactNotices = null; _agentElapsed = null;
        var stack = AgentStacks.Of(sessions);
        if (stack is null && count == 0) { StopAgentClock(); return null; }
        double s = CompactMusicLayout.SafeScale(scale), dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var order = AgentStacks.Order(sessions);
        // Each session's icon in its own state's ring; the applications' icons plain.
        var items = new List<Func<(FrameworkElement, double)>>();
        void Session(AgentSession session) => items.Add(() => (CompactStacks.State(AgentIcon(session, s), session.State, s, Look, Animates), CompactStacks.RingPad(s)));
        foreach (var session in order.Where(AgentStacks.Waits)) Session(session);
        if (count > 0)
        {
            if (apps.Count == 0) items.Add(() => (CompactStacks.Bell(CompactStacks.Diameter(s), s, Look), 0));
            foreach (var notice in apps) items.Add(() => (NoticeStripIcon(notice, s), 0));
        }
        foreach (var session in order.Where(session => !AgentStacks.Waits(session))) Session(session);
        // Built front first, so that the front's icon is read before the others; laid out front last, at the right.
        var icons = items.Take(level >= 3 ? 1 : AgentStacks.MaxShown).Select(make => make()).Reverse().ToList();
        var stacked = CompactStacks.Stack(icons, s);
        // The words: a waiting session's (up to level 1), then the total; else the newest notice's words and the total; else, with
        // nothing unread, the agents' doing.
        CompactWords? words = null;
        void Say(string text, string color)
        {
            if (words is null) words = CompactStacks.Words(text, s, color);
            else words.Add(text, CompactMusicLayout.Half(11.5 * s), color, FontWeights.SemiBold);
        }
        string? reserve = null;
        bool waits = stack is { Label: AgentLabel.Approval or AgentLabel.Question or AgentLabel.Waiting };
        var newest = !waits && count > 0 && summary > 0 ? NewestUnread() : null;
        if (waits && level <= 1) Say(AgentWords(stack!), Look.Hex("caution"));
        if (newest is not null && NoticeSummary(newest, s, summary) is { } said) words = NoticeNumber(count, said, s);
        else if (count > 0) Say((words is not null ? "  " : "") + (count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture)), Look.Primary);
        else if (!waits && stack is not null && level <= 1)
        {
            Say(AgentWords(stack), Look.Secondary);
            if (stack.Label == AgentLabel.Elapsed)
            {
                // The clock sets the words' text (CompactWords.Text), its only run.
                _agentElapsed = words; _agentSince = stack.Front.Since;
                reserve = _agentElapsedPattern = AgentStacks.ElapsedPattern(DateTimeOffset.UtcNow - _agentSince);
            }
        }
        if (_agentElapsed is null) StopAgentClock(); else StartAgentClock();
        var badge = CompactStacks.Row(stacked, words, s, dpi, reserve);
        var lines = new List<string>();
        if (count > 0) lines.Add(Loc.T($"{count} 条未读通知", Loc.Count(count, "unread notice", "unread notices")) + (apps.Count > 0 ? Loc.T("：", ": ") + string.Join(Loc.T("、", ", "), apps.Select(notice => notice.AppName)) : "") + NoticeSummaryTip(newest));
        lines.AddRange(sessions.Select(session => session.Name + (session.Project.Length > 0 ? " · " + session.Project : "") + " · " + AgentStateName(session.State)));
        string tip = string.Join("\n", lines);
        AutomationProperties.SetName(badge, tip.Replace("\n", Loc.T("；", "; ")));
        _compactNotices = badge;
        return badge;
    }

    // What the agents are doing in words (AgentStack.Label).
    private static string AgentWords(AgentStack stack) => stack.Label switch
    {
        AgentLabel.Approval => Loc.T("待批准", "Approval"),
        AgentLabel.Question => Loc.T("待回答", "Question"),
        AgentLabel.Waiting => Loc.T($"{stack.Count} 个待处理", $"{stack.Count} waiting"),
        AgentLabel.Working => Loc.T($"{stack.Count} 个运行中", $"{stack.Count} working"),
        AgentLabel.Elapsed => AgentStacks.Elapsed(DateTimeOffset.UtcNow - stack.Front.Since),
        _ => Loc.T("已完成", "Done")
    };

    // What each part that can narrow gives up on a surface with a width of its own that is short by lack: a share in proportion
    // to its whole width, none below its least; what one cannot give, the others share again in the same proportion. Each part
    // gives all it can when that is not enough (the surface is then as narrow as it can be, MainWindow.Music.cs's leastFace).
    private static double[] ShrinkShares(double lack, IReadOnlyList<(double Whole, double Least)> parts)
    {
        var gives = new double[parts.Count];
        var open = Enumerable.Range(0, parts.Count).Where(i => parts[i].Whole - parts[i].Least > 0).ToList();
        double left = Math.Max(0, lack);
        while (left > 1e-9 && open.Count > 0)
        {
            double whole = open.Sum(i => parts[i].Whole);
            // The parts whose share is more than they can give give all they can, and the rest is shared again.
            var full = open.Where(i => left * parts[i].Whole / whole >= parts[i].Whole - parts[i].Least - gives[i]).ToList();
            if (full.Count == 0)
            {
                foreach (int i in open) gives[i] += left * parts[i].Whole / whole;
                break;
            }
            foreach (int i in full) { left -= parts[i].Whole - parts[i].Least - gives[i]; gives[i] = parts[i].Whole - parts[i].Least; open.Remove(i); }
        }
        return gives;
    }

    // The contents (key) whose glide has run its laps: built again with the same contents, the part rests at its start.
    private readonly HashSet<string> _scrollsDone = new(StringComparer.Ordinal);

    // A part shown in a window narrower than its whole width, gliding through it (CompactScroll).
    private CompactScroll Scrolled(FrameworkElement part, double whole, double height, double window, double scale, string key)
    {
        // Only the latest contents of each part are remembered.
        string kind = key[..(key.IndexOf('|') + 1)];
        _scrollsDone.RemoveWhere(done => done.StartsWith(kind, StringComparison.Ordinal) && done != key);
        var scroll = new CompactScroll(part, whole, height, window, MusicMarquee.Edge * CompactMusicLayout.SafeScale(scale), Animates, _scrollsDone.Contains(key));
        scroll.Finished += () => _scrollsDone.Add(key);
        return scroll;
    }

    // The content width the surface has at the width it was given, before its content asks for more.
    private double GivenContentWidth()
        => CompactContentWidth(CollapsedGeometry.Resolve(Settings, EffectiveStyle, MonitorBoundsDip, WorkDip, _pixelsPerDip, null, 0, _scale));
}
