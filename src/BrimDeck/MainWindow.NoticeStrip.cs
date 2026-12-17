using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// The collapsed count of unread notices (CompactPart.Notices): the round icons of the applications the newest unread notices
// came from, stacked from left to right with the newest at the right on top (at most NoticeStripApps, however many applications
// there are; NoticeStripIcons off, a bell in a round plate), and one number, every unread notice (a coding agent's once for their
// session, UnreadCount). An unread call takes its
// application's place as a phone in the call's color. Nothing shows while every notice has been seen. A notice counts as seen
// once the notices page has shown it in the focus (MarkReadOnPage), as the page switch's dot does; a pointer on the count opens
// that page. With DeckSettings.NoticeStripSummary the newest unread notice follows the icons on one line, its sender and its words
// (NoticeSummary), and the number shows only for more than one.
public partial class MainWindow
{
    // At most this many applications' icons; the number counts every unread notice.
    private const int NoticeStripApps = 5;
    // How wide the newest notice's words may be at the row's scale 1.
    private const double NoticeSummaryMost = 220;
    private FrameworkElement? _compactNotices;
    // What the count was last built from (NoticeStripKey): a change of it builds the collapsed row again.
    private string _noticeStripShown = "";
    // The icons the collapsed row currently shows (cleared on each strip render), to rebuild when one arrives.
    private readonly HashSet<string> _noticeStripIcons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _agentStripIcons = new(StringComparer.Ordinal);

    // The unread notices' number and the newest of each application, newest first.
    private (int Count, List<Notice> Apps) NoticeStripContent(int? knownCount = null)
    {
        if (_app.Notices is not { } center || !Settings.ShowsNotices(EffectiveStyle)) return (0, []);
        var hub = center.Hub;
        int count = knownCount ?? UnreadCount(hub);
        if (count == 0) return (0, []);
        var apps = Settings.NoticeStripIcons
            // An unread call comes first, in front of the applications.
            ? hub.Notices.Where(notice => !notice.Viewed).DistinctBy(notice => notice.Call ? "call:" + notice.Id : notice.AppKey, StringComparer.Ordinal)
                .OrderByDescending(notice => notice.Call).Take(NoticeStripApps).ToList()
            : [];
        return (count, apps);
    }

    private string NoticeStripKey(int count, List<Notice> apps)
        => count + "|" + string.Join('|', apps.Select(notice => notice.AppKey + "/" + notice.IconRef + (notice.Call ? "/call" + notice.SourcePresent : "")))
            + (count > 0 && NewestUnread() is { } newest ? "|" + newest.Id + "/" + newest.Title + "/" + newest.Body + "/" + newest.SourcePresent + "/" + Settings.CodesHidden : "");

    // The notice whose words the row shows (DeckSettings.NoticeStripSummary): an unread call first, as with the icons, else the
    // newest unread notice. Null with the summary off.
    private Notice? NewestUnread()
    {
        if (!Settings.NoticeStripSummary || _app.Notices is not { } center) return null;
        var notices = center.Hub.Notices;
        return notices.FirstOrDefault(notice => !notice.Viewed && notice.Call) ?? notices.FirstOrDefault(notice => !notice.Viewed);
    }

    // The newest notice's words, at most most DIPs wide: its sender in the primary color, then its first line in the secondary one.
    // A title that only names the application is left out, since the icon names it; a call says whether it still rings. When
    // the words are too long the sender keeps at least 45 % of the room and both end in an ellipsis. Null when there is nothing to say.
    private CompactWords? NoticeSummary(Notice notice, double s, double most)
    {
        var (title, body) = NoticeText.Presented(notice, Settings.CodesHidden ? CodeMask.Dots : CodeMask.Off);
        string bodyColor = Look.Secondary;
        if (notice.Call)
        {
            body = notice.SourcePresent ? Loc.T("来电", "Calling") : Loc.T("未接来电", "Missed call");
            bodyColor = Look.Hex(notice.SourcePresent ? "success" : "danger");
        }
        if (body.Length > 0 && string.Equals(title.Trim(), notice.AppName.Trim(), StringComparison.OrdinalIgnoreCase)) title = "";
        if (title.Length == 0 && body.Length == 0) return null;
        double size = CompactMusicLayout.Half(11.5 * s);
        var words = new CompactWords(title, size, Look.Primary, FontWeights.SemiBold);
        words.Add(title.Length > 0 && body.Length > 0 ? "  " : "", size, Look.Primary);
        words.Add(body, size, bodyColor);
        if (words.WordsWidth > most)
        {
            words.TrimRun(0, Math.Max(most * .45, most - words.RunWidth(1) - words.RunWidth(2)));
            words.TrimRun(2, most - words.RunWidth(0) - words.RunWidth(1));
            // The words cut away entirely: no gap before nothing.
            if (words.RunWidth(2) == 0) words.TrimRun(1, 0);
        }
        return words;
    }

    // The number after the icons, or after the newest notice's words (summary, which it joins) when there is more than one.
    private CompactWords? NoticeNumber(int count, CompactWords? summary, double s)
    {
        string number = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        if (summary is null) return CompactStacks.Words(number, s, Look.Primary);
        if (count > 1) summary.Add("  " + number, CompactMusicLayout.Half(11.5 * s), Look.Primary, FontWeights.SemiBold);
        return summary;
    }

    // The words a screen reader says for the newest notice.
    private string NoticeSummaryTip(Notice? notice)
    {
        if (notice is null) return "";
        var (title, body) = NoticeText.Presented(notice, Settings.CodesHidden ? CodeMask.Spoken : CodeMask.Off);
        return Loc.T("。最新：", ". Newest: ") + title + (body.Length > 0 ? Loc.T("，", ", ") + body : "");
    }

    // A notice arrived, was seen or went: the collapsed row is built again when the count would show otherwise. While the panel is
    // open nothing is built; closing it builds the row (RefreshCompactCounts).
    private void NoticeStripChanged(int? knownCount = null)
    {
        UpdateLineDot();
        if (_expanded || _islandCovered || !Settings.ShowsNotices(EffectiveStyle)) return;
        var (count, apps) = NoticeStripContent(knownCount);
        if (NoticeStripKey(count, apps) != _noticeStripShown) RenderCompact();
    }

    // An icon arrived; the row shows it in place of the application's letter.
    private void NoticeStripIconLoaded(string iconRef)
    {
        if (!_expanded && (_compactNotices is not null && _noticeStripIcons.Contains(iconRef)
            || _compactAgents is not null && _agentStripIcons.Contains(iconRef)))
            RenderCompact();
    }

    // single: only the newest application's icon (CompactAttention's last step for a short surface). summary: how wide the newest
    // notice's words may be; 0 leaves them out.
    private FrameworkElement? NoticeStrip(double scale, bool single = false, double summary = 0)
    {
        _noticeStripIcons.Clear();
        var (count, apps) = NoticeStripContent();
        _noticeStripShown = NoticeStripKey(count, apps); _compactNotices = null;
        if (count == 0) return null;
        double s = CompactMusicLayout.SafeScale(scale), dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var marks = new List<FrameworkElement>();
        if (apps.Count == 0) marks.Add(CompactStacks.Bell(CompactStacks.Diameter(s), s, Look));
        // Oldest of those shown at the left, the newest at the right, on top.
        else foreach (var notice in (single ? apps.Take(1) : apps).Reverse()) marks.Add(NoticeStripIcon(notice, s));
        var stack = CompactStacks.Stack([.. marks.Select(mark => (mark, 0.0))], s);
        var newest = summary > 0 ? NewestUnread() : null;
        var number = NoticeNumber(count, newest is null ? null : NoticeSummary(newest, s, summary), s);
        var badge = CompactStacks.Row(stack, number, s, dpi);
        string tip = Loc.T($"{count} 条未读通知", Loc.Count(count, "unread notice", "unread notices")) + (apps.Count > 0 ? Loc.T("：", ": ") + string.Join(Loc.T("、", ", "), apps.Select(notice => notice.AppName)) : "")
            + NoticeSummaryTip(newest);
        AutomationProperties.SetName(badge, tip);
        _compactNotices = badge;
        return badge;
    }

    // The application's icon, round; without one yet, its first letter on a round plate in its color. A call shows a phone in a
    // ring (CompactStacks.Call): green while it rings, in the danger color once it has stopped unanswered here.
    private FrameworkElement NoticeStripIcon(Notice notice, double s)
    {
        double size = CompactStacks.Diameter(s);
        if (notice.Call)
        {
            return CompactStacks.Call(size, s, Look, notice.SourcePresent, animate: false);
        }
        if (QuotaNotices.IslandMark(notice, Settings, Look, size) is { } quota) return quota;
        if (notice.IconRef is { } iconRef) _noticeStripIcons.Add(iconRef);
        var image = _app.Notices.Icons.Get(notice.IconRef, out _);
        var accent = PanelTheme.Readable(_app.Notices.Icons.AccentFor(notice, Settings.NoticeRule(notice.AppKey)));
        return CompactStacks.Icon(image, size, s, Look, notice.AppName, accent, notice.IconRef);
    }

    // Opened while the pointer is on the count, the panel opens on the notices page.
    private bool PointerOnNotices() => PointerOnPart(_compactNotices);

    private static bool PointerOnPart(FrameworkElement? part)
    {
        if (part is not { IsVisible: true } || PresentationSource.FromVisual(part) is null) return false;
        var rect = new Rect(part.PointToScreen(new Point()), part.PointToScreen(new Point(part.ActualWidth, part.ActualHeight)));
        rect.Inflate(4, 6);
        return rect.Contains(WindowsHost.Cursor());
    }
}
