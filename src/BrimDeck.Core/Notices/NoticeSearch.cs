namespace BrimDeck.Core.Notices;

// A run of a text the search found, by character.
public readonly record struct TextMark(int Start, int Length);

// A row of the notices page while a search is typed: its title and its one-line preview, each with the runs to mark.
public sealed record NoticeHit(string Title, IReadOnlyList<TextMark> TitleMarks, string Preview, IReadOnlyList<TextMark> PreviewMarks);

// The notices page's search. Terms are the query's words; a notice matches when each term is found, without regard to case, in
// its title, its body, its application's name or its context line. The words are those the row shows: a verification code the
// settings hide is searched as its dots (NoticeCodes.Words), so a search can neither find it nor bring it into view.
public static class NoticeSearch
{
    // How many characters of the text before a match a preview keeps when it starts at the match ("…欢迎使用 TRAE").
    private const int Lead = 6;
    public const string Ellipsis = "…", Separator = " · ";

    public static IReadOnlyList<string> Terms(string? query)
        => (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // The words of a notice as its row shows them: its title and body with hidden codes as dots, its application, its context.
    public static (string Title, string Body, string App, string Context) Words(Notice notice, bool codesHidden)
    {
        var words = NoticeCodes.Words(notice, codesHidden);
        return (words.Title, words.Body, notice.AppName, notice.Context);
    }

    public static bool Matches(Notice notice, IReadOnlyList<string> terms, bool codesHidden)
    {
        if (terms.Count == 0) return true;
        var (title, body, app, context) = Words(notice, codesHidden);
        return Matches(title, body, app, context, terms);
    }

    public static bool Matches(string title, string body, string app, string context, IReadOnlyList<string> terms)
        => terms.All(term => Has(title, term) || Has(body, term) || Has(app, term) || Has(context, term));

    private static bool Has(string text, string term) => text.Contains(term, StringComparison.OrdinalIgnoreCase);

    // Every place a term stands in the text, overlapping places joined, in order.
    public static IReadOnlyList<TextMark> Marks(string text, IReadOnlyList<string> terms)
    {
        var found = new List<(int Start, int End)>();
        foreach (var term in terms)
            for (int at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
                found.Add((at, at + term.Length));
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        var marks = new List<TextMark>();
        int start = -1, end = -1;
        foreach (var (s, e) in found)
        {
            if (s <= end) { end = Math.Max(end, e); continue; }
            if (start >= 0) marks.Add(new TextMark(start, end - start));
            (start, end) = (s, e);
        }
        if (start >= 0) marks.Add(new TextMark(start, end - start));
        return marks;
    }

    // The body as one line, its lines and runs of white space each one space; the row's own preview is its first line.
    public static string Flat(string body) => string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // What a row shows for the search. title, body: as the row shows them (codes hidden as asked); app: the application's name;
    // context: the notice's context line. fits tells whether a text fits on the preview's line.
    // - The title is the row's title (the application's name when the notice has none), with what matched marked.
    // - The preview is the body's first line, as without a search, when no match lies beyond what that line shows. A match further
    //   on starts the preview a little before it, after "…" (the whole body, as one line, when it fits from its start).
    // - Terms found only in the application's name or the context line put that name in front of the preview, then " · ".
    // A body-less notice's preview is the application's name, as without a search. max: the most characters of the preview.
    public static NoticeHit Hit(string title, string body, string app, string context, IReadOnlyList<string> terms, Func<string, bool> fits, int max = 160)
    {
        string shownTitle = title.Length > 0 ? title : app;
        string text;
        if (body.Length == 0) text = app;
        else
        {
            string first = NoticeText.Summary(body), flat = Flat(body);
            var marks = Marks(flat, terms);
            if (marks.Count == 0) text = first;
            else
            {
                var mark = marks[0];
                int end = mark.Start + mark.Length;
                if (end <= first.Length && fits(first[..end])) text = first;
                else if (fits(flat[..end])) text = flat;
                else text = Ellipsis + flat[Start(flat, mark.Start)..];
            }
        }
        var names = new List<string>();
        if (body.Length > 0 || app.Length == 0)
        {
            var unseen = terms.Where(term => !Has(shownTitle, term) && !Has(body, term)).ToList();
            if (unseen.Any(term => Has(app, term))) names.Add(app);
            if (context.Length > 0 && !string.Equals(context, app, StringComparison.Ordinal) && unseen.Any(term => Has(context, term))) names.Add(context);
        }
        string preview = names.Count > 0 ? string.Join(Separator, names) + Separator + text : text;
        if (preview.Length > max) preview = preview[..(char.IsHighSurrogate(preview[max - 1]) ? max - 1 : max)];
        return new NoticeHit(shownTitle, Marks(shownTitle, terms), preview, Marks(preview, terms));
    }

    // Where a preview that starts at a match begins: a few characters before it, never inside a word of letters or digits, nor
    // halfway through a character, on a space or on a punctuation mark ("…。欢迎使用" read as a slip).
    private static int Start(string flat, int match)
    {
        int start = Math.Max(0, match - Lead);
        while (start > 0 && start < match && Word(flat[start - 1]) && Word(flat[start])) start++;
        while (start < match && (char.IsWhiteSpace(flat[start]) || char.IsLowSurrogate(flat[start]) || char.IsPunctuation(flat[start]))) start++;
        return start;
    }

    private static bool Word(char c) => char.IsAsciiLetterOrDigit(c);

    // The fill behind what a search found: the accent, as strong as it can be up to 42% while the primary text on it keeps 4.5:1
    // on the surface and on a row's hover, selected and pressed fills; never fainter than 14%.
    public static ThemeColor MarkFill(PanelPalette palette)
    {
        var accent = palette["accent"].WithAlpha(255);
        var text = palette["textPrimary"];
        var grounds = palette.SurfaceStops.Concat(new[] { "hover", "fillSelected", "pressed" }.Select(key => palette[key].Over(palette.Surface))).ToList();
        for (int alpha = MarkAlpha; alpha > MarkFloor; alpha -= 4)
        {
            var fill = accent.WithAlpha((byte)alpha);
            if (grounds.All(ground => ThemeColor.Contrast(text, fill.Over(ground)) >= PanelThemes.TextContrast - .005)) return fill;
        }
        return accent.WithAlpha(MarkFloor);
    }

    public const byte MarkAlpha = 107, MarkFloor = 36;
}
