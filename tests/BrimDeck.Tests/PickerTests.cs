using BrimDeck.Core;

// The clipboard page's "表情" and "符号": the data embedded, the search's order, the recent lists and how they are kept.
internal static class PickerTests
{
    internal static void Run(Action<string, bool> check)
    {
        var emoji = PickerCatalog.EmojiGroups;
        var symbols = PickerCatalog.SymbolGroups;
        check("Picker data holds the eight emoji groups, kaomoji and ten symbol groups",
            emoji.Select(g => g.Id).SequenceEqual(["smileys", "people", "nature", "food", "travel", "activities", "objects", "signs"])
            && PickerCatalog.Kaomoji.Count >= 40
            && symbols.Select(g => g.Id).SequenceEqual(["punctuation", "numbering", "math", "scripts", "arrows", "units", "shapes", "greek", "pinyin", "other"]));
        check("Picker emoji carry no skin tones and every emoji has a name in both languages",
            emoji.SelectMany(g => g.Items).All(i => !i.Text.EnumerateRunes().Any(r => r.Value is >= 0x1F3FB and <= 0x1F3FF))
            && emoji.SelectMany(g => g.Items).All(i => i.NameZh.Length > 0 && i.NameEn.Length > 0));
        check("Picker symbols each have a Chinese name, and no text repeats within a page",
            symbols.SelectMany(g => g.Items).All(i => i.NameZh.Length > 0)
            && symbols.SelectMany(g => g.Items).Select(i => i.Text).Distinct().Count() == symbols.Sum(g => g.Items.Count)
            && emoji.SelectMany(g => g.Items).Concat(PickerCatalog.Kaomoji).Select(i => i.Text).Distinct().Count() == emoji.Sum(g => g.Items.Count) + PickerCatalog.Kaomoji.Count);
        check("Picker items found by text on their own page only",
            PickerCatalog.Find(PickerPage.Emoji, "😂")?.NameZh == "笑哭了" && PickerCatalog.Find(PickerPage.Symbols, "℃")?.NameZh == "摄氏度"
            && PickerCatalog.Find(PickerPage.Symbols, "😂") is null && PickerCatalog.Find(PickerPage.Emoji, PickerCatalog.Kaomoji[0].Text)?.Kind == PickerKind.Kaomoji);

        var groups = PickerCatalog.Groups(PickerPage.Emoji, _ => true);
        check("Picker emoji page ends with kaomoji and leaves out what the font cannot draw",
            groups[^1].Id == PickerCatalog.KaomojiGroup && groups.Count == emoji.Count + 1
            && PickerCatalog.Groups(PickerPage.Emoji, text => text != "😂").SelectMany(g => g.Items).All(i => i.Text != "😂")
            && PickerCatalog.Groups(PickerPage.Emoji, _ => false).Select(g => g.Id).SequenceEqual([PickerCatalog.KaomojiGroup]));

        // Whole name, whole keyword, start of the name, start of a keyword, then anywhere.
        var item = (string text, string zh, string en, string[] keys) => new PickerItem(text, zh, en, keys, PickerKind.Symbol);
        var made = new[] { new PickerGroup("g", "", "", [item("a", "温度计", "", []), item("b", "气温", "", ["温度"]), item("c", "温度", "", []), item("d", "x", "", ["温度高"]), item("e", "y", "Hot", [])]) };
        check("Picker search ranks the whole name, a whole keyword, a name's start, a keyword's start, then any part",
            string.Concat(PickerCatalog.Search(made, "温度").Select(i => i.Text)) == "cbad"
            && string.Concat(PickerCatalog.Search(made, "HOT").Select(i => i.Text)) == "e"
            && PickerCatalog.Search(made, "  ").Count == 0);
        check("Picker search finds emoji by Chinese and English words and kaomoji by keyword",
            PickerCatalog.Search(groups, "笑哭了").FirstOrDefault()?.Text == "😂"
            && PickerCatalog.Search(groups, "heart").Count > 10
            && PickerCatalog.Search(groups, "开心").Any(i => i.Kind == PickerKind.Kaomoji)
            && PickerCatalog.Search(PickerCatalog.Groups(PickerPage.Symbols, _ => true), "摄氏度").FirstOrDefault()?.Text == "℃");

        var recent = PickerCatalog.Used(["a", "b", "c"], "c");
        var many = Enumerable.Range(0, 40).Aggregate(new List<string>(), (list, i) => PickerCatalog.Used(list, i.ToString()));
        check("Picker recent list moves a use to the front and keeps the newest thirty",
            recent.SequenceEqual(["c", "a", "b"]) && PickerCatalog.Used([], "x").SequenceEqual(["x"])
            && many.Count == PickerCatalog.RecentKept && many[0] == "39" && many[^1] == "10");

        var data = new ShelfData { RecentEmoji = ["😂", "👍"], RecentSymbols = ["℃"] };
        var back = ShelfData.Deserialize(data.Serialize());
        var old = ShelfData.Deserialize("{\"Clips\":[],\"Files\":[]}"u8.ToArray());
        var messy = ShelfData.Deserialize("{\"RecentEmoji\":[\"😂\",\"\",\"😂\",null]}"u8.ToArray());
        check("Picker recent lists are kept with the clipboard's data, and read from data saved before them",
            back.RecentEmoji.SequenceEqual(["😂", "👍"]) && back.RecentSymbols.SequenceEqual(["℃"])
            && old.RecentEmoji.Count == 0 && old.RecentSymbols.Count == 0 && messy.RecentEmoji.SequenceEqual(["😂"]));
        check("Picker pages are told from categories by their own ids",
            ShelfData.PickerPageOf(ShelfData.EmojiPage) == PickerPage.Emoji && ShelfData.PickerPageOf(ShelfData.SymbolPage) == PickerPage.Symbols
            && ShelfData.PickerPageOf(ShelfData.Favorites) is null && ShelfData.PickerPageOf(null) is null
            && new ShelfData().ClipCategories.All(c => ShelfData.PickerPageOf(c.Id) is null));
    }
}
