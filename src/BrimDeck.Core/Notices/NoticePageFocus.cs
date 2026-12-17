namespace BrimDeck.Core.Notices;

// What the recent notices page lists: every kept notice, newest first, whatever its day; only the unseen ones under the "未读"
// filter, only one family under the source filter (NoticeFamilies). A search (Query) looks through them within the family and
// "未读"; CodesHidden: hidden codes are searched as the dots the row shows. The list shows PageRows rows at first and the next
// rows as it is scrolled to its end (MainWindow.Notices.cs ListColumn).
public readonly record struct NoticeListFilter(bool UnreadOnly, NoticeFamily Family = NoticeFamily.All, string Query = "", bool CodesHidden = false)
{
    public IReadOnlyList<string> Terms => NoticeSearch.Terms(Query);
}

// Which notice the recent notices page puts in front as it comes into view, and where its list starts.
// - The panel opened for a notice (the one showing on the island, a planner reminder): that notice, always listed, the list
//   shown down to its row; a filter that would hide it gives way.
// - Otherwise the notice picked last (in the list, or by opening the panel from the island) stays in front from one opening to
//   the next, while its row is among the list's first PageRows. One the unread filter, the source filter or the search would
//   hide, or one further down, gives way to the newest: the page opens on its first rows.
public static class NoticePageFocus
{
    // The rows the list shows as the page comes into view, and the rows each scroll to its end adds.
    public const int PageRows = 30;

    // terms: the filter's Terms, when the caller has them already (a list asks once, not once per notice).
    public static bool Listed(Notice notice, NoticeListFilter filter, IReadOnlySet<string> fresh, IReadOnlyList<string>? terms = null)
    {
        terms ??= filter.Terms;
        return (!filter.UnreadOnly || fresh.Contains(notice.Id)) && NoticeFamilies.In(notice, filter.Family)
            && (terms.Count == 0 || NoticeSearch.Matches(notice, terms, filter.CodesHidden));
    }

    // picked: the notice picked last; openedFor: the notice the panel is opening for; row: where a notice's row stands in the list
    // under the filter given (asked only for a picked notice the panel did not open for). Returns the picked notice to keep (null:
    // none, so the newest leads) and the filter the list takes.
    public static (string? Picked, NoticeListFilter Filter) Settle(IReadOnlyList<Notice> notices, string? picked, string? openedFor,
        NoticeListFilter filter, IReadOnlySet<string> fresh, Func<Notice, int> row)
    {
        if (picked is null || notices.FirstOrDefault(n => n.Id == picked) is not { } notice) return (null, filter);
        if (openedFor == picked)
            return (picked, filter with
            {
                UnreadOnly = filter.UnreadOnly && fresh.Contains(picked),
                Family = NoticeFamilies.In(notice, filter.Family) ? filter.Family : NoticeFamily.All,
                Query = NoticeSearch.Matches(notice, filter.Terms, filter.CodesHidden) ? filter.Query : ""
            });
        return Listed(notice, filter, fresh) && row(notice) is >= 0 and < PageRows ? (picked, filter) : (null, filter);
    }

    // The list's scroll offset as the page comes into view, for the selected row at rowTop: the top while the whole row shows
    // above the fade at the list's foot, else the row at the top of the view.
    public static double Offset(double rowTop, double rowHeight, double viewport, double foot)
        => rowTop + rowHeight <= viewport - foot ? 0 : Math.Max(0, rowTop);
}
