using System.Text.Json;

namespace BrimDeck.Core;

// The clipboard page's "表情" and "符号": the emoji, kaomoji and symbols to type into the window the user is typing in.
// PickerData.json is made by scripts/picker-data/generate.py: the emoji from Unicode's emoji-test.txt, their names and keywords
// from Unicode CLDR, the symbols' groups, the names CLDR lacks and the kaomoji BrimDeck's own.
public enum PickerKind { Emoji, Kaomoji, Symbol }
public enum PickerPage { Emoji, Symbols }

public sealed record PickerItem(string Text, string NameZh, string NameEn, string[] Keywords, PickerKind Kind)
{
    // Shown when the pointer rests on it; a kaomoji has none.
    public string Name => Loc.T(NameZh.Length > 0 ? NameZh : NameEn, NameEn.Length > 0 ? NameEn : NameZh);
}

public sealed record PickerGroup(string Id, string NameZh, string NameEn, IReadOnlyList<PickerItem> Items)
{
    public string Name => Loc.T(NameZh, NameEn);
}

public static class PickerCatalog
{
    public const string KaomojiGroup = "kaomoji";
    // How many uses each page remembers, newest first (ShelfData.RecentEmoji, RecentSymbols).
    public const int RecentKept = 30;

    private sealed record Catalog(List<PickerGroup> Emoji, List<PickerItem> Kaomoji, List<PickerGroup> Symbols, Dictionary<string, PickerItem> OnEmoji, Dictionary<string, PickerItem> OnSymbols);
    private static readonly Lazy<Catalog> Data = new(Load);

    // Every emoji group, before the ones the computer cannot draw are left out (Groups).
    public static IReadOnlyList<PickerGroup> EmojiGroups => Data.Value.Emoji;
    public static IReadOnlyList<PickerItem> Kaomoji => Data.Value.Kaomoji;
    public static IReadOnlyList<PickerGroup> SymbolGroups => Data.Value.Symbols;
    // An item of a page by its text: what its recent list holds.
    public static PickerItem? Find(PickerPage page, string text) => (page == PickerPage.Emoji ? Data.Value.OnEmoji : Data.Value.OnSymbols).GetValueOrDefault(text);

    // The groups a page shows, in order. On the emoji page only what drawable says the system's emoji font draws as one picture,
    // and the kaomoji last; a group left with nothing is not shown.
    public static List<PickerGroup> Groups(PickerPage page, Func<string, bool> drawable)
    {
        if (page == PickerPage.Symbols) return [.. SymbolGroups];
        var groups = new List<PickerGroup>();
        foreach (var group in EmojiGroups)
        {
            var items = group.Items.Where(item => drawable(item.Text)).ToList();
            if (items.Count > 0) groups.Add(group with { Items = items });
        }
        groups.Add(new PickerGroup(KaomojiGroup, "颜文字", "Kaomoji", Kaomoji));
        return groups;
    }

    // What a search finds in the groups, best first: the whole name, a whole keyword, the start of the name, the start of a
    // keyword, then the name or a keyword holding it anywhere; in the order of the groups within each. Names and keywords in
    // Chinese and English are looked at alike, letters in any case.
    public static List<PickerItem> Search(IEnumerable<PickerGroup> groups, string query)
    {
        string q = query.Trim();
        if (q.Length == 0) return [];
        var found = new List<(int Rank, int Order, PickerItem Item)>();
        int order = 0;
        foreach (var item in groups.SelectMany(group => group.Items))
        {
            int rank = Rank(item, q);
            if (rank >= 0) found.Add((rank, order, item));
            order++;
        }
        return [.. found.OrderBy(f => f.Rank).ThenBy(f => f.Order).Select(f => f.Item)];
    }

    private static int Rank(PickerItem item, string q)
    {
        const StringComparison Any = StringComparison.OrdinalIgnoreCase;
        bool Name(Func<string, bool> test) => item.NameZh.Length > 0 && test(item.NameZh) || item.NameEn.Length > 0 && test(item.NameEn);
        bool Word(Func<string, bool> test) => item.Keywords.Any(test);
        if (Name(n => n.Equals(q, Any))) return 0;
        if (Word(k => k.Equals(q, Any))) return 1;
        if (Name(n => n.StartsWith(q, Any))) return 2;
        if (Word(k => k.StartsWith(q, Any))) return 3;
        if (Name(n => n.Contains(q, Any))) return 4;
        if (Word(k => k.Contains(q, Any))) return 5;
        return -1;
    }

    // A use: the text goes to the front of the page's recent list, from where it was if it was there; the oldest past RecentKept go.
    public static List<string> Used(IEnumerable<string> recent, string text) => [.. new[] { text }.Concat(recent.Where(t => t != text)).Take(RecentKept)];

    private static Catalog Load()
    {
        using var stream = typeof(PickerCatalog).Assembly.GetManifestResourceStream("BrimDeck.Core.Picker.PickerData.json")
            ?? throw new InvalidOperationException("PickerData.json is not embedded.");
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        static PickerItem Item(JsonElement e, PickerKind kind) =>
            new(e[0].GetString()!, e[1].GetString()!, e[2].GetString()!, [.. e[3].EnumerateArray().Select(k => k.GetString()!)], kind);
        List<PickerGroup> Groups(string name, PickerKind kind) => [.. root.GetProperty(name).EnumerateArray().Select(g => new PickerGroup(
            g.GetProperty("id").GetString()!, g.GetProperty("zh").GetString()!, g.GetProperty("en").GetString()!,
            [.. g.GetProperty("items").EnumerateArray().Select(e => Item(e, kind))]))];
        var emoji = Groups("emoji", PickerKind.Emoji);
        var kaomoji = root.GetProperty("kaomoji").EnumerateArray().Select(e => Item(e, PickerKind.Kaomoji)).ToList();
        var symbols = Groups("symbols", PickerKind.Symbol);
        var onEmoji = new Dictionary<string, PickerItem>(StringComparer.Ordinal);
        foreach (var item in emoji.SelectMany(g => g.Items).Concat(kaomoji)) onEmoji.TryAdd(item.Text, item);
        var onSymbols = new Dictionary<string, PickerItem>(StringComparer.Ordinal);
        foreach (var item in symbols.SelectMany(g => g.Items)) onSymbols.TryAdd(item.Text, item);
        return new Catalog(emoji, kaomoji, symbols, onEmoji, onSymbols);
    }
}
