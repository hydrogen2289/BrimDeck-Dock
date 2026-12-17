using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BrimDeck.Core.Agenda;

// What a note takes from copied HTML (the clipboard's fragment, ClipboardHtml.Fragment): its words and its pictures, in order. The
// words are plain: spaces run together as a page shows them, and a line ends at <br> and between blocks (paragraphs, list items,
// table rows and the like). A picture is the address of an <img> (its src). Scripts, styles and comments are left out.
public static partial class NoteHtml
{
    // Words (lines joined by '\n') or a picture's address; one of the two.
    public sealed record Piece(string? Words, string? Picture);

    [GeneratedRegex(@"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>|<\s*(/?)\s*([a-zA-Z][a-zA-Z0-9]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|[^<]+|<",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    [GeneratedRegex(@"\bsrc\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>""']+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Source();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "li", "ul", "ol", "dl", "dt", "dd", "tr", "table", "thead", "tbody", "blockquote", "pre", "section", "article",
        "header", "footer", "aside", "nav", "main", "figure", "figcaption", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "address", "details", "summary"
    };

    public static IReadOnlyList<Piece> Pieces(string html)
    {
        var pieces = new List<Piece>();
        var words = new StringBuilder();
        // Whether the line being made has something in it yet (words or a picture).
        bool open = false;
        void Flush()
        {
            if (words.Length > 0) pieces.Add(new Piece(words.ToString(), null));
            words.Clear();
        }
        void End()
        {
            if (!open) return;
            words.Append('\n');
            open = false;
        }
        foreach (Match token in Tokens().Matches(html))
        {
            if (token.Groups[1].Success || token.Value.StartsWith("<!--", StringComparison.Ordinal)) continue;
            if (token.Groups[3].Success)
            {
                string name = token.Groups[3].Value;
                bool closing = token.Groups[2].Value == "/";
                if (name.Equals("br", StringComparison.OrdinalIgnoreCase)) { words.Append('\n'); open = false; }
                else if (Blocks.Contains(name)) End();
                else if (!closing && name.Equals("img", StringComparison.OrdinalIgnoreCase) && Source().Match(token.Groups[4].Value) is { Success: true } source)
                {
                    string address = WebUtility.HtmlDecode(source.Groups[1].Success ? source.Groups[1].Value : source.Groups[2].Success ? source.Groups[2].Value : source.Groups[3].Value).Trim();
                    if (address.Length == 0) continue;
                    Flush();
                    pieces.Add(new Piece(null, address));
                    open = true;
                }
                // td, th: cells of a row, apart by a space.
                else if (closing && (name.Equals("td", StringComparison.OrdinalIgnoreCase) || name.Equals("th", StringComparison.OrdinalIgnoreCase)) && open) words.Append(' ');
                continue;
            }
            if (token.Value == "<") { words.Append('<'); open = true; continue; }
            string text = Spaces().Replace(WebUtility.HtmlDecode(token.Value), " ");
            if (!open) text = text.TrimStart();
            if (text.Length == 0) continue;
            words.Append(text);
            open = true;
        }
        Flush();
        // Spaces at the ends of lines go, and blank lines and spaces at the start and end of the whole.
        var tidy = new List<Piece>();
        for (int i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].Words is not { } text) { tidy.Add(pieces[i]); continue; }
            text = Regex.Replace(text, @" +\n", "\n");
            if (i == 0) text = text.TrimStart(' ', '\n');
            if (i == pieces.Count - 1) text = text.TrimEnd(' ', '\n');
            if (text.Length > 0) tidy.Add(new Piece(text, null));
        }
        return tidy;
    }
}
