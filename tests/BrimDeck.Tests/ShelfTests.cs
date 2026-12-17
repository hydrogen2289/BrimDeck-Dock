using BrimDeck.Core;

// Clipboard & file shelf rules, data persistence, layout, settings normalization, auto-categorization rules, and drop helper IPC.
internal static class ShelfTests
{
    internal static void Run(Action<string, bool> check)
    {
        var failures = new List<string>();
        foreach (var theme in PanelThemes.BuiltIns)
        foreach (var look in new[] { DaylightLook.Day, DaylightLook.Dusk, DaylightLook.Night })
        {
            if (look == DaylightLook.Dusk && theme.File.Dusk is null || look == DaylightLook.Night && theme.File.Night is null)
                continue;
            var palette = PanelThemes.Resolve(theme, look);
            var surfaces = new List<ThemeColor> { palette.Surface };
            foreach (var stop in palette.Effects.SurfaceGradient) surfaces.Add(stop.Over(palette.Surface));
            foreach (var surface in surfaces)
            {
                var hover = palette["hover"].Over(surface);
                var pressed = palette["pressed"].Over(surface);
                var ratio = new[]
                {
                    ThemeColor.Contrast(palette["textSecondary"], surface),
                    ThemeColor.Contrast(palette["textTertiary"], surface),
                    ThemeColor.Contrast(palette["textPrimary"], hover),
                    ThemeColor.Contrast(palette["textSecondary"], hover),
                    ThemeColor.Contrast(palette["textPrimary"], pressed),
                    ThemeColor.Contrast(palette["textSecondary"], pressed)
                }.Min();
                if (ratio < PanelThemes.TextContrast - .001) failures.Add($"{theme.Id}/{look} {ratio:F2}");
            }
        }
        check("Shelf stacked sidebar text meets theme text contrast at rest and over hover/pressed fills: " + string.Join(", ", failures), failures.Count == 0);

        check("Shelf.Classify distinguishes links, hex/rgb colors, code, and plain text",
            Shelf.Classify("https://github.com/MoFeng2223/BrimDeck/pull/175") == ClipKind.Link
            && Shelf.Classify("see https://example.com") == ClipKind.Text && Shelf.Classify("ftp://example.com/file") != ClipKind.Link
            && Shelf.Classify("#0A84FF") == ClipKind.Color && Shelf.Classify("#fff") == ClipKind.Color
            && Shelf.Classify("rgb(10, 132, 255)") == ClipKind.Color && Shelf.Classify("#12345") != ClipKind.Color && Shelf.Classify("rgb(300, 0, 0)") != ClipKind.Color
            && Shelf.Classify("public static void Main()\n{\n    Console.WriteLine(1);\n}") == ClipKind.Code
            && Shelf.Classify("var total = items.Sum(item => item.Price);") == ClipKind.Code
            && Shelf.Classify("明天下午三点开会，请准时参加。\n地点在三楼会议室。") == ClipKind.Text);

        Shelf.TryColor("#0A84FF", out var blue);
        var forms = Shelf.ColorForms(blue);
        check("Shelf formats HEX/RGB/HSL colors and splits links dropping www",
            forms.Hex == "#0A84FF" && forms.Rgb == "rgb(10, 132, 255)" && forms.Hsl == "hsl(210, 100%, 52%)"
            && Shelf.SplitLink("https://www.example.com/a/b?c=1") == ("example.com", "/a/b?c=1")
            && Shelf.SplitLink("https://example.com/") == ("example.com", ""));

        check("Shelf.FirstLine trims outer blank lines and counts following lines",
            Shelf.FirstLine("\n  first\nsecond\n\nthird\n") == ("first", 3) && Shelf.FirstLine("one") == ("one", 0)
            && Shelf.FirstLine(" \r\n\tfirst\tcolumn  \r\n\r\n" + new string('x', 8192) + "\r\n\t") == ("first column", 2)
            && Shelf.FirstLine(" \r\n\t\r\n") == ("", 0));

        // Perf guard: truncate huge clipboard text before WPF layout while preserving ellipsis overrun and UTF-16 surrogate pairs.
        string longText = new('字', 10_000);
        string shown = Shelf.Shown(longText, 150, 12.5, 4);
        string emoji = string.Concat(Enumerable.Repeat("😀", 5_000));
        check("Shelf.Shown bounds long text proportionally to line count without splitting surrogate pairs, passing short/unbounded text whole",
            shown.Length < 600 && longText.StartsWith(shown, StringComparison.Ordinal)
            && shown.Length * 12.5 * .15 > 150 * 4 + 150 && Shelf.Shown(longText, 150, 12.5).Length < shown.Length
            && Shelf.Shown("short", 150, 12.5, 4) == "short"
            && Shelf.Shown(longText, 0, 12.5) == longText && Shelf.Shown(longText, double.PositiveInfinity, 12.5) == longText
            && !char.IsHighSurrogate(Shelf.Shown(emoji, 150, 12.5)[^1]));

        var data = new ShelfData();
        var category = new ShelfCategory { Name = "工作" };
        data.ClipCategories.Add(category);
        var now = DateTimeOffset.Now;
        var first = Shelf.Add(data, new ClipEntry { Text = "hello", Copied = now.AddMinutes(-5) });
        first.Categories.Add(category.Id);
        Shelf.Add(data, new ClipEntry { Text = "other", Copied = now.AddMinutes(-4) });
        var again = Shelf.Add(data, new ClipEntry { Text = "hello", Copied = now });
        bool dedupOk = ReferenceEquals(first, again) && data.Clips.Count == 2 && data.Clips[0] == first
            && first.Categories.SequenceEqual([category.Id]) && first.Copied == now;
        var other = data.Clips[1];
        Shelf.Recopied(data, other, now.AddMinutes(1));
        bool recopyOk = data.Clips[0] == other && other.Copied == now.AddMinutes(1) && data.Clips.Count == 2 && first.Categories.SequenceEqual([category.Id]);
        Shelf.Recopied(data, first, now);
        check("Shelf deduplicates re-copied text to top while preserving categories and handles Recopied", dedupOk && recopyOk);

        var history = new ShelfData();
        var kept = new ShelfCategory { Name = "保留" };
        var passing = new ShelfCategory { Name = "临时", Keep = false };
        history.ClipCategories.AddRange([kept, passing]);
        for (int i = 0; i < 5; i++) history.Clips.Add(new ClipEntry { Text = "t" + i, Copied = now });
        history.Clips.Add(new ClipEntry { Text = "phrase", Manual = true });
        history.Clips.Add(new ClipEntry { Text = "favorite", Categories = [ShelfData.Favorites] });
        history.Clips.Add(new ClipEntry { Text = "kept", Categories = [kept.Id] });
        history.Clips.Add(new ClipEntry { Text = "passing", Categories = [passing.Id] });
        history.Clips.Add(new ClipEntry { Text = "both", Categories = [passing.Id, kept.Id] });
        var made = Shelf.AddCategory(history, ShelfSide.Clipboard, "新", ["#111111"]);
        var reread = ShelfData.Deserialize(history.Serialize());
        check("Shelf exit cleanup drops transient history/categories while keeping phrases, favorites, kept categories, and legacy Keep default",
            Shelf.History(history).Select(c => c.Text).Order().SequenceEqual(["passing", "t0", "t1", "t2", "t3", "t4"])
            && !made.Keep && ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes("{\"ClipCategories\":[{\"Name\":\"a\"}]}")).OwnCategories(ShelfSide.Clipboard).Single().Keep
            && reread.ClipCategories.Single(c => c.Id == made.Id).Keep == false && reread.ClipCategories.Single(c => c.Id == kept.Id).Keep
            && reread.ClipCategories.Single(c => c.Id == passing.Id).Keep == false);

        var aging = new ShelfData();
        aging.ClipCategories.AddRange([kept, passing]);
        var noon = new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 13, 12, 0, 0)));
        aging.Clips.Add(new ClipEntry { Text = "23 hours", Copied = noon.AddHours(-23) });
        aging.Clips.Add(new ClipEntry { Text = "25 hours", Copied = noon.AddHours(-25) });
        aging.Clips.Add(new ClipEntry { Text = "6 days", Copied = noon.AddDays(-6) });
        aging.Clips.Add(new ClipEntry { Text = "8 days", Copied = noon.AddDays(-8) });
        aging.Clips.Add(new ClipEntry { Text = "31 days", Copied = noon.AddDays(-31) });
        aging.Clips.Add(new ClipEntry { Text = "old passing", Copied = noon.AddDays(-40), Categories = [passing.Id] });
        aging.Clips.Add(new ClipEntry { Text = "old kept", Copied = noon.AddDays(-40), Categories = [kept.Id] });
        aging.Clips.Add(new ClipEntry { Text = "old favorite", Copied = noon.AddDays(-40), Categories = [ShelfData.Favorites] });
        aging.Clips.Add(new ClipEntry { Text = "old phrase", Copied = noon.AddDays(-40), Manual = true });
        string Gone(HistoryLength length) => string.Join(",", Shelf.Expired(aging, length, noon).Select(c => c.Text));
        var unknownLen = new DeckSettings { ClipboardKeepFor = (HistoryLength)9 };
        unknownLen.Normalize();
        check("Shelf history expiration respects 1/7/30-day windows, preserves kept entries, and defaults unknown retention to 30 days",
            Gone(HistoryLength.Day) == "25 hours,6 days,8 days,31 days,old passing" && Gone(HistoryLength.Week) == "8 days,31 days,old passing"
            && Gone(HistoryLength.Month) == "31 days,old passing"
            && !new DeckSettings().ClipboardKeepHistory && new DeckSettings().ClipboardKeepFor == HistoryLength.Month && unknownLen.ClipboardKeepFor == HistoryLength.Month);

        // Rich content migration out of JSON entries into external files.
        var withRich = ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes(
            "{\"Clips\":[{\"Text\":\"web\",\"Html\":\"<b>web</b>\",\"Rtf\":\"\"},{\"Text\":\"word\",\"Html\":\"\",\"Rtf\":\"{\\\\rtf1 word}\"},{\"Text\":\"empty\",\"Html\":\"\",\"Rtf\":\"\"},{\"Text\":\"plain\"}]}"));
        var taken = Shelf.TakeRich(withRich);
        string resaved = System.Text.Encoding.UTF8.GetString(withRich.Serialize());
        check("Shelf.TakeRich extracts legacy inline HTML/RTF once and omits them on re-save",
            taken.Select(t => (t.Clip.Text, t.Html, t.Rtf)).SequenceEqual([("web", "<b>web</b>", ""), ("word", "", "{\\rtf1 word}")])
            && !resaved.Contains("\"Html\"") && !resaved.Contains("\"Rtf\"") && Shelf.TakeRich(withRich).Count == 0 && withRich.Clips.Count == 4);

        // File transfer shelf operations & categories.
        var shelf = new ShelfData();
        Shelf.AddFiles(shelf, [@"C:\a.txt", @"C:\b.txt"], null, now);
        Shelf.AddFiles(shelf, [@"c:\A.TXT"], category.Id, now.AddMinutes(1));
        bool fileDedup = shelf.Files.Count == 2 && shelf.Files[0].Path == @"C:\a.txt" && shelf.Files[0].Categories.SequenceEqual([category.Id])
            && shelf.Files[1].Path == @"C:\b.txt" && shelf.Files[0].Name == "a.txt"
            && Shelf.ClearableFiles(shelf, null).Count == 2 && Shelf.ClearableFiles(shelf, category.Id).Single().Path == @"C:\a.txt";
        var archive = new ShelfCategory { Name = "归档" };
        Shelf.AddFiles(shelf, [@"C:\b.txt"], archive.Id, now.AddMinutes(2));
        Shelf.AddFiles(shelf, [@"C:\b.txt"], category.Id, now.AddMinutes(3));
        bool multiFileCat = shelf.Files[0].Path == @"C:\b.txt" && shelf.Files[0].Categories.SequenceEqual([archive.Id, category.Id]);
        var cleared = Shelf.ClearFiles(shelf, category.Id);
        bool bStayedInArchive = shelf.Files.Single(f => f.Path == @"C:\b.txt").Categories.SequenceEqual([archive.Id]);
        shelf.FileCategories.Add(category); shelf.FileCategories.Add(archive);
        Shelf.DeleteCategory(shelf, ShelfSide.Files, archive.Id);
        check("Shelf files deduplicate case-insensitively, support multiple categories, and clear/delete categories cleanly",
            fileDedup && multiFileCat && cleared.Single().Path == @"C:\a.txt" && bStayedInArchive
            && shelf.Files.Single(f => f.Path == @"C:\a.txt").Categories.Count == 0
            && shelf.FileCategories.Single() == category && shelf.Files.All(file => file.Categories.Count == 0));

        // Serialization, missing-category pruning, Favorites ("常用") migration, multi-category clearing, and legacy Category compat.
        data.Clips.Add(new ClipEntry { Kind = ClipKind.Image, PixelWidth = 10, PixelHeight = 5, Copied = now });
        data.Clips.Add(new ClipEntry { Text = "lost", Categories = [Guid.NewGuid()] });
        var read = ShelfData.Deserialize(data.Serialize());
        check("ShelfData round-trips clips/images/categories and drops orphaned category ids",
            read.Clips.Count == data.Clips.Count && read.Clips[0].Categories.SequenceEqual([category.Id])
            && read.Clips.Single(c => c.Text == "lost").Categories.Count == 0
            && read.Clips.Any(c => c.Kind == ClipKind.Image && c.PixelWidth == 10)
            && read.OwnCategories(ShelfSide.Clipboard).Single().Name == "工作");

        var old = ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes(
            "{\"Clips\":[{\"Text\":\"hi\",\"Manual\":true},{\"Text\":\"copied\"}],\"ClipCategories\":[{\"Id\":\"" + category.Id + "\",\"Name\":\"工作\"}]}"));
        bool favMigrated = old.ClipCategories.Count == 2 && old.ClipCategories[0].Id == ShelfData.Favorites && old.ClipCategories[1].Id == category.Id
            && old.Clips.Single(c => c.Text == "hi").Categories.SequenceEqual([ShelfData.Favorites])
            && old.Clips.Single(c => c.Text == "copied").Categories.Count == 0;
        Shelf.DeleteCategory(old, ShelfSide.Clipboard, ShelfData.Favorites);
        var phrase = Shelf.AddPhrase(old, "new phrase", now);
        var second = Shelf.AddCategory(old, ShelfSide.Clipboard, "代码", ["#111111", "#222222"]);
        Shelf.Reorder(old, ShelfSide.Clipboard, [second.Id, category.Id]);
        check("Shelf Favorites migrates legacy phrases, cannot be deleted, stays first on reorder, and new categories take next color",
            favMigrated && old.ClipCategories[0].Id == ShelfData.Favorites && old.Clips[0] == phrase && phrase.Manual
            && phrase.Categories.SequenceEqual([ShelfData.Favorites]) && old.Kept(phrase)
            && second.Color == "#222222" && old.ClipCategories.Select(c => c.Id).SequenceEqual([ShelfData.Favorites, second.Id, category.Id]));

        old.Clips.Add(new ClipEntry { Text = "filed", Categories = [second.Id] });
        bool clearAllScope = Shelf.Clearable(old, null).Select(c => c.Text).Order().SequenceEqual(["copied", "filed"])
            && Shelf.Clearable(old, second.Id).Single().Text == "filed" && Shelf.Clearable(old, ShelfData.Favorites).Count == 0;
        var both = Shelf.Add(old, new ClipEntry { Text = "both", Copied = now });
        Shelf.SetCategory([both.Categories], second.Id, add: true);
        Shelf.SetCategory([both.Categories], category.Id, add: true);
        Shelf.SetCategory([both.Categories], category.Id, add: true);
        Shelf.SetCategory([both.Categories, phrase.Categories], second.Id, add: true);
        bool multiClipCat = both.Categories.SequenceEqual([second.Id, category.Id]) && phrase.Categories.SequenceEqual([ShelfData.Favorites, second.Id])
            && !Shelf.Clearable(old, null).Contains(phrase) && !Shelf.Clearable(old, null).Contains(both) && Shelf.Clearable(old, null).Any(c => c.Text == "filed");
        var gone = Shelf.Clear(old, second.Id);
        bool bothKeptCategory = both.Categories.SequenceEqual([category.Id]);
        Shelf.SetCategory([both.Categories], category.Id, add: false);
        check("Shelf multi-category clearing preserves favorites/kept/shared entries and returns uncategorized entries to history",
            clearAllScope && multiClipCat && gone.Single().Text == "filed" && bothKeptCategory
            && phrase.Categories.SequenceEqual([ShelfData.Favorites]) && both.Categories.Count == 0 && !old.Kept(both));

        both.Categories.AddRange([category.Id, second.Id]);
        var json = System.Text.Encoding.UTF8.GetString(old.Serialize());
        var again2 = ShelfData.Deserialize(old.Serialize());
        var legacy = ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes(
            "{\"Clips\":[{\"Text\":\"one\",\"Category\":\"" + category.Id + "\"}],\"Files\":[{\"Path\":\"C:\\\\a.txt\",\"Category\":\"" + category.Id + "\"}],"
            + "\"ClipCategories\":[{\"Id\":\"" + category.Id + "\",\"Name\":\"工作\"}],\"FileCategories\":[{\"Id\":\"" + category.Id + "\",\"Name\":\"工作\"}]}"));
        check("ShelfData maintains forward/backward compatibility between single Category and Categories list",
            json.Contains("\"Category\":\"" + category.Id + "\"") && again2.Clips.Single(c => c.Text == "both").Categories.SequenceEqual([category.Id, second.Id])
            && legacy.Clips.Single().Categories.SequenceEqual([category.Id]) && legacy.Files.Single().Categories.SequenceEqual([category.Id]) && legacy.Kept(legacy.Clips.Single()));

        Rules(check, now);
        HelperLines(check);

        check("Shelf formats file sizes and performs case-insensitive search with match spans",
            Shelf.Size(512) == "512 B" && Shelf.Size(1536) == "1.5 KB" && Shelf.Size(25 * 1024 * 1024) == "25 MB" && Shelf.Size(3L * 1024 * 1024 * 1024) == "3 GB"
            && Shelf.Matches("Hello World", "world") && !Shelf.Matches("Hello", " ") && Shelf.MatchesIn("abcABC", "bc").SequenceEqual([(1, 2), (4, 2)]));
        Notes(check, now);

        var split = ShelfLayout.For(620, 220);
        var shared = ShelfLayout.For(620, 220, 40, stacked: true);
        var clipboardOnly = ShelfLayout.For(620, 220, 40, shown: ShelfShown.Clipboard);
        check("ShelfLayout sizes split, stacked, and single-column views",
            split.ClipColumn > 0 && split.FileColumn > 0 && shared.Stacked && shared.FileColumn == shared.ClipColumn
            && clipboardOnly.FileColumn == 0 && clipboardOnly.ClipColumn > split.ClipColumn);

        static double NameUnits(string text) => text.Length;
        var wholeName = Shelf.TileName("report.pdf", 20, 2, NameUnits);
        var twoLines = Shelf.TileName("quarterly-report-final.pdf", 12, 2, NameUnits);
        var oneLine = Shelf.TileName("quarterly-report-final.pdf", 12, 1, NameUnits);
        var pushedName = Shelf.TileName("abcdefghijkl.docx", 12, 2, NameUnits);
        var bareName = Shelf.TileName("README-for-everyone", 10, 2, NameUnits);
        check("Shelf.TileName and SplitName truncate stems while keeping extensions whole",
            wholeName == new Shelf.TileLines("report", "", ".pdf", false) && !wholeName.Cut
            && twoLines == new Shelf.TileLines("quarterly-re", "port-fi…", ".pdf", true) && twoLines.Cut
            && oneLine == new Shelf.TileLines("quarter…", "", ".pdf", false) && oneLine.Cut
            && pushedName == new Shelf.TileLines("abcdefghijkl", "", ".docx", true) && !pushedName.Cut
            && bareName == new Shelf.TileLines("README-for", "-everyone", "", true)
            && Shelf.TileName("Release notes 1.3.0.docx", 16, 2, NameUnits) == new Shelf.TileLines("Release notes", "1.3.0", ".docx", true)
            && Shelf.TileName("第三季度华东区销售数据汇总.xlsx", 8, 2, NameUnits) == new Shelf.TileLines("第三季度华东区销", "售数…", ".xlsx", true)
            && Shelf.SplitName(".gitignore") == (".gitignore", "") && Shelf.SplitName("a.tar.gz") == ("a.tar", ".gz") && Shelf.SplitName("notes") == ("notes", ""));

        // Settings normalization, migration defaults, and exclusion matching.
        var badEnums = new DeckSettings { ShelfClipView = (ClipView)9, ShelfFileView = (FileView)9, TransferDragOut = (TransferDragOut)7,
            ShelfArrangement = (ShelfArrangement)9, ShelfShown = (ShelfShown)9, ShelfFileShare = 97.34 };
        badEnums.Normalize();
        var nanShare = new DeckSettings { ShelfFileShare = double.NaN }; nanShare.Normalize();
        var emptySettings = System.Text.Json.JsonSerializer.Deserialize<DeckSettings>("{}")!;
        check("Shelf settings normalize invalid enums/shares, ignore legacy TransferRightDragOut, and keep ClipboardClickCopyOnly global",
            badEnums is { ShelfClipView: ClipView.Single, ShelfFileView: FileView.Two, TransferDragOut: TransferDragOut.Copy,
                ShelfArrangement: ShelfArrangement.Split, ShelfShown: ShelfShown.Both, ShelfFileShare: 80 }
            && nanShare.ShelfFileShare == 40
            && emptySettings is { ShelfClipView: ClipView.Single, ShelfFileView: FileView.Two, TransferDragOut: TransferDragOut.Copy,
                ClipboardClickCopyOnly: false, TransferRemoveAfterCopyDrop: false, ShelfShown: ShelfShown.Both }
            && System.Text.Json.JsonSerializer.Deserialize<DeckSettings>("{\"TransferDragOut\":1,\"TransferRightDragOut\":1}")!.TransferDragOut == TransferDragOut.Move
            && !Profiles.IsProfileKey(nameof(DeckSettings.ClipboardClickCopyOnly)));

        var sized = new DeckSettings();
        DeckPages.SetSize(sized, DeckPage.Clipboard, 2000, 100);
        sized.ClipboardPage = false; sized.NotchTransfer = true;
        check("Shelf page visibility, stacked/transfer flags, clamped page sizing, and legacy page-order migration hold",
            DeckPages.Size(sized, DeckPage.Clipboard) == (1200, 140) && sized.MonitorWidth == MonitorSizes.Default.Width
            && !sized.ShowsTransfer(CompactStyle.Notch) && new DeckSettings { CapsuleTransfer = true }.ShowsTransfer(CompactStyle.Capsule)
            && !new DeckSettings().ShowsTransfer(CompactStyle.Line)
            && new DeckSettings { ShelfArrangement = ShelfArrangement.Stacked }.ShelfStacked()
            && !new DeckSettings { ShelfArrangement = ShelfArrangement.Stacked, ShelfShown = ShelfShown.Clipboard }.ShelfStacked()
            && !new DeckSettings { ShelfShown = ShelfShown.Clipboard, CapsuleTransfer = true }.ShowsTransfer(CompactStyle.Capsule)
            && new DeckSettings { ShelfShown = ShelfShown.Files, CapsuleTransfer = true }.ShowsTransfer(CompactStyle.Capsule)
            && DeckPages.Normalize([DeckPage.Monitor, DeckPage.Usage, DeckPage.Music]).SequenceEqual([DeckPage.Monitor, DeckPage.Usage, DeckPage.Music, DeckPage.Clipboard, DeckPage.Devices, DeckPage.Weather, DeckPage.Notices, DeckPage.Agenda]));

        var normalized = new DeckSettings { ClipboardExcluded = ["KeePass.exe", " keepass ", "", "1Password", @" C:\Apps\Bitwarden.exe ", "bitwarden", @"D:\.exe"], ClipboardWidth = double.NaN };
        normalized.Normalize();
        check("ClipboardExcluded normalizes process names/paths, resets NaN width, and matches case-insensitively",
            normalized.ClipboardExcluded.SequenceEqual(["KeePass", "1Password", @"C:\Apps\Bitwarden.exe"]) && normalized.ClipboardWidth == ShelfSizes.Default.Width
            && ClipboardExclusions.Excludes(normalized.ClipboardExcluded, "bitwarden") && ClipboardExclusions.Excludes(normalized.ClipboardExcluded, "KEEPASS")
            && !ClipboardExclusions.Excludes(normalized.ClipboardExcluded, "Bitwarden.exe") && !ClipboardExclusions.Excludes(normalized.ClipboardExcluded, ""));

        // The Snipping Tool's second write of a screenshot, 0.3 s after the first: the top picture is the one to compare with.
        var snipped = new DateTimeOffset(2026, 12, 9, 23, 45, 59, TimeSpan.FromHours(8));
        var shots = new ShelfData();
        var shot = Shelf.Add(shots, new ClipEntry { Kind = ClipKind.Image, PixelWidth = 373, PixelHeight = 379, Copied = snipped });
        check("A picture of the same size at the top, copied moments before, is the one a repeated write is compared with",
            Shelf.RecentPicture(shots, 373, 379, snipped.AddMilliseconds(200)) == shot
            && Shelf.RecentPicture(shots, 373, 380, snipped.AddMilliseconds(200)) is null
            && Shelf.RecentPicture(shots, 373, 379, snipped + Shelf.PictureRepeat + TimeSpan.FromSeconds(1)) is null);
        Shelf.Add(shots, new ClipEntry { Kind = Shelf.Classify("文字"), Text = "文字", Copied = snipped.AddMilliseconds(100) });
        check("A picture under a newer copy is not compared with", Shelf.RecentPicture(shots, 373, 379, snipped.AddMilliseconds(200)) is null);
    }

    // An entry's note: kept to one short line, saved only when there is one, read back by older and newer histories alike, kept
    // when the same text is copied again, and found by the search (a picture by its note alone).
    private static void Notes(Action<string, bool> check, DateTimeOffset now)
    {
        string longNote = new string('a', Shelf.MaxNote - 1) + "😀";
        check("Shelf.CleanNote keeps one trimmed line of at most MaxNote characters, never half an emoji",
            Shelf.CleanNote(null) == "" && Shelf.CleanNote("  \r\n ") == "" && Shelf.CleanNote(" A 家\r\n密钥\t2 ") == "A 家 密钥 2"
            && Shelf.CleanNote(longNote) == new string('a', Shelf.MaxNote - 1) && Shelf.CleanNote(new string('b', 300)).Length == Shelf.MaxNote);

        var data = new ShelfData();
        var key = Shelf.Add(data, new ClipEntry { Text = "sk-or-v1-123", Copied = now.AddMinutes(-3) });
        key.Note = "OpenRouter";
        var plain = Shelf.Add(data, new ClipEntry { Text = "sk-ant-456", Copied = now.AddMinutes(-2) });
        var picture = Shelf.Add(data, new ClipEntry { Kind = ClipKind.Image, PixelWidth = 10, PixelHeight = 10, Copied = now.AddMinutes(-1) });
        picture.Note = "logo";
        string json = System.Text.Encoding.UTF8.GetString(data.Serialize());
        var read = ShelfData.Deserialize(data.Serialize());
        var old = ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes("{\"Clips\":[{\"Text\":\"x\",\"Kind\":\"Text\"}]}"));
        check("A note is saved only when there is one and is read back; a history without notes reads as none",
            json.Split("\"Note\"").Length == 3 && read.Clips.Single(c => c.Id == key.Id).Note == "OpenRouter" && read.Clips.Single(c => c.Id == plain.Id).Note == ""
            && read.Clips.Single(c => c.Id == picture.Id).Note == "logo" && old.Clips.Single().Note == ""
            && ShelfData.Deserialize(System.Text.Encoding.UTF8.GetBytes("{\"Clips\":[{\"Text\":\"x\",\"Note\":\" a\\nb \"}]}")).Clips.Single().Note == "a b");

        var again = Shelf.Add(data, new ClipEntry { Text = "sk-or-v1-123", Copied = now });
        check("Copying a noted text again keeps its note",
            ReferenceEquals(again, key) && again.Note == "OpenRouter" && data.Clips[0] == key);

        check("The search finds an entry by its note, a picture only by its note",
            Shelf.Matches(key, "openrouter") && Shelf.Matches(key, "v1-1") && !Shelf.Matches(plain, "openrouter")
            && Shelf.Matches(picture, "LOGO") && !Shelf.Matches(picture, "") && !Shelf.Matches(new ClipEntry { Kind = ClipKind.Image, Text = "hidden" }, "hidden"));
    }

    private static void HelperLines(Action<string, bool> check)
    {
        string[] paths = [@"C:\Users\某某\Desktop\序号", @"D:\a b\c.txt"];
        var line = HelperLine.Make("drop", ["1", "-20", "300", .. paths]);
        bool Refused(string field) { try { HelperLine.Make("drop", field); return false; } catch (ArgumentException) { return true; } }
        check("HelperLine round-trips commands and Unicode/spaced paths and rejects tab/newline injection",
            HelperLine.Parse(line) is ["drop", "1", "-20", "300", var first, var second] && first == paths[0] && second == paths[1]
            && HelperLine.Make("hide") == "hide" && HelperLine.Parse("hide") is ["hide"]
            && Refused("a\tb") && Refused("a\nb") && Refused("a\rb"));
        check("HelperLine packs and unpacks signed screen coordinates via POINTL",
            HelperLine.Split(HelperLine.Point(-1920, 1080)) == (-1920, 1080)
            && HelperLine.Split(HelperLine.Point(2560, -40)) == (2560, -40)
            && HelperLine.Point(10, 20) == (20L << 32 | 10));
    }

    // Categories' rules (ShelfRules): what goes in by itself.
    private static void Rules(Action<string, bool> check, DateTimeOffset now)
    {
        RuleCondition Kinds(params ClipKind[] kinds) => new() { Field = RuleField.Kind, Values = [.. kinds.Select(k => k.ToString())] };
        RuleCondition Contents(params ContentKind[] kinds) => new() { Field = RuleField.Kind, Values = [.. kinds.Select(k => k.ToString())] };
        RuleCondition Text(RuleTest test, string value) => new() { Field = RuleField.Text, Test = test, Value = value };
        ClipEntry Clip(string text, string source = "") => new() { Kind = Shelf.Classify(text), Text = text, Source = source, Copied = now };
        var picture = new ClipEntry { Kind = ClipKind.Image, PixelWidth = 4, PixelHeight = 4, Source = "Snipaste" };

        ContentKind Of(string text) => ClipContent.Of(Clip(text));
        bool All(ContentKind kind, params string[] texts) => texts.All(text => Of(text) == kind);
        check("ClipContent classifies emoji and symbol clusters with count and plain-text boundaries",
            All(ContentKind.Emoji, "😀", "👍🏽", "🇨🇳", "1️⃣", "👨‍👩‍👧", "❤️", "😀 👍 🎉", "🎉→", "  🐱\r\n")
            && All(ContentKind.Text, "好的👍", "😀 hello", string.Concat(Enumerable.Repeat("😀", 51)))
            && All(ContentKind.Symbol, "→", "★ ☆ ✓", "℃", "①②③", "±", "≤ ≥ ≠", "©", "❤", "¥ €", "§", "┻━┻")
            && All(ContentKind.Text, "+", "-", "...", "#", "1", "12", "abc", "", "   ", string.Concat(Enumerable.Repeat("★", 33))));

        check("ClipContent classifies LaTeX, MathML, and Unicode formulas while rejecting paths, prose, settings, and code",
            All(ContentKind.Formula, @"\frac{a}{b}", @"$x^2 + y^2 = r^2$", @"$$\int_0^1 x\,dx$$", @"\[ E = mc^2 \]", @"\(a+b\)",
                "\\begin{align}\na &= b \\\\\nc &= d\n\\end{align}", @"\sum_{i=1}^{n} i", @"\alpha + \beta",
                "<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>x</mi></math>",
                "E = mc²", "a² + b² = c²", "x = (−b ± √(b²−4ac)) / 2a", "x ≥ 0", "Area = πr²", "sin²θ + cos²θ = 1", "∑xᵢ = n")
            && All(ContentKind.Text, "PORT=8080", "y = 2x + 1", "1 + 1 = 2", @"D:\pi\sum_x\a.txt", "设置 → 显示 = 开", "温度 ≥ 30℃",
                "The total price ≥ the budget", "$5 and $10", "$HOME", @"C:\Users\alpha\frac", "hello\\nworld")
            && Of("var a = b ≥ c;") == ContentKind.Code && Of("if (a == b) { x = π; }") != ContentKind.Formula);

        var emojiRule = new ShelfRule { Conditions = [Contents(ContentKind.Emoji)] };
        var textRule = new ShelfRule { Conditions = [Kinds(ClipKind.Text)] };
        check("ClipContent preserves Link/Color/Code/Image kinds and excludes emoji/symbol/formula from plain Text rules",
            Of("https://example.com") == ContentKind.Link && Of("#0A84FF") == ContentKind.Color
            && Of("var total = items.Sum(item => item.Price);") == ContentKind.Code && ClipContent.Of(picture) == ContentKind.Image
            && ShelfRules.Matches(emojiRule, Clip("😀")) && !ShelfRules.Matches(emojiRule, Clip("好的👍"))
            && !ShelfRules.Matches(textRule, Clip("😀")) && !ShelfRules.Matches(textRule, Clip("→")) && !ShelfRules.Matches(textRule, Clip("E = mc²"))
            && ShelfRules.Matches(textRule, Clip("好的👍"))
            && ShelfRules.Matches(new ShelfRule { Conditions = [Contents(ContentKind.Symbol, ContentKind.Formula)] }, Clip(@"\frac{1}{2}")));

        var linksAndPictures = new ShelfRule { Conditions = [Kinds(ClipKind.Link, ClipKind.Image)] };
        var repo = new ShelfRule { Match = RuleMatch.All, Conditions = [Kinds(ClipKind.Link),
            new() { Field = RuleField.Site, Value = "github.com" }, new() { Field = RuleField.Source, Value = "chrome, msedge.exe" }] };
        check("ShelfRules evaluates kind OR, Match.All, site subdomains, and source process names",
            ShelfRules.Matches(linksAndPictures, picture) && ShelfRules.Matches(linksAndPictures, Clip("https://example.com/a")) && !ShelfRules.Matches(linksAndPictures, Clip("hello"))
            && ShelfRules.Matches(repo, Clip("https://gist.github.com/x", "msedge")) && !ShelfRules.Matches(repo, Clip("https://github.com/x", "firefox"))
            && !ShelfRules.Matches(repo, Clip("https://notgithub.com/x", "chrome")) && ShelfRules.Matches(repo, Clip("https://www.github.com/x", "CHROME")));

        var any = new ShelfRule { Conditions = [Text(RuleTest.Contains, "合同"), new() { Field = RuleField.Source, Value = "OUTLOOK" }] };
        var blank = new ShelfRule { Match = RuleMatch.All, Conditions = [Text(RuleTest.Contains, "  "), Kinds(), Kinds(ClipKind.Code)] };
        check("ShelfRules evaluates Match.Any, case-insensitive text predicates, skips blank conditions, and detects inactive rules",
            ShelfRules.Matches(any, Clip("这份合同请查收")) && ShelfRules.Matches(any, Clip("hi", "outlook")) && !ShelfRules.Matches(any, Clip("hi", "chrome"))
            && ShelfRules.Matches(new ShelfRule { Conditions = [Text(RuleTest.StartsWith, "TODO")] }, Clip("  todo: write"))
            && ShelfRules.Matches(new ShelfRule { Conditions = [Text(RuleTest.EndsWith, ".md")] }, Clip("README.MD"))
            && !ShelfRules.Matches(new ShelfRule { Conditions = [Text(RuleTest.Contains, "a")] }, picture)
            && ShelfRules.Matches(blank, Clip("var total = items.Sum(item => item.Price);"))
            && !ShelfRules.Active(new ShelfRule { Conditions = [Text(RuleTest.Contains, ""), Kinds()] }, ShelfSide.Clipboard)
            && !ShelfRules.Active(null, ShelfSide.Clipboard));

        var code = new ShelfRule { Conditions = [Text(RuleTest.Regex, @"^\d{4,8}$")] };
        var broken = new ShelfRule { Conditions = [Text(RuleTest.Regex, @"^(\d{4,8}$"), Kinds(ClipKind.Text)] };
        var slow = new ShelfRule { Conditions = [Text(RuleTest.Regex, @"^(a+)+$")] };
        check("ShelfRules matches valid regex, reports and disables broken regex, and times out ReDoS patterns",
            ShelfRules.Matches(code, Clip("204816")) && !ShelfRules.Matches(code, Clip("12"))
            && ShelfRules.Problem(broken, ShelfSide.Clipboard) is { Length: > 0 } && !ShelfRules.Matches(broken, Clip("hello"))
            && ShelfRules.Problem(code, ShelfSide.Clipboard) is null
            && !ShelfRules.Matches(slow, Clip(new string('a', 40) + "!")));

        bool Is(string text, TextFormat format) => ShelfRules.IsFormat(text, format);
        check("ShelfRules built-in TextFormat checks match whole text only",
            Is("name@example.com", TextFormat.Email) && !Is("write to name@example.com", TextFormat.Email)
            && Is("138 0013 8000", TextFormat.Phone) && Is("+8613800138000", TextFormat.Phone) && !Is("12800138000", TextFormat.Phone)
            && Is(@"D:\Projects\BrimDeck", TextFormat.Path) && Is(@"\\server\share\a.txt", TextFormat.Path) && !Is("D:Projects", TextFormat.Path)
            && Is("192.168.1.10:8080", TextFormat.IpAddress) && Is("::1", TextFormat.IpAddress) && !Is("300.1.1.1", TextFormat.IpAddress) && !Is("1", TextFormat.IpAddress)
            && Is("1,280.50", TextFormat.Number) && Is("-42", TextFormat.Number) && !Is("12,34", TextFormat.Number)
            && Is("5e43f0f", TextFormat.Commit) && !Is("5e43f0", TextFormat.Commit) && !Is("hello12", TextFormat.Commit));

        var design = new ShelfRule { Conditions = [new() { Field = RuleField.Extension, Value = ".psd, FIG" }, new() { Field = RuleField.Folder, Value = @"D:\Design\" }] };
        var installers = new ShelfRule { Conditions = [new() { Field = RuleField.FileType, Values = [nameof(FileKind.Installer), nameof(FileKind.Pdf)] }] };
        var named = new ShelfRule { Conditions = [new() { Field = RuleField.FileName, Test = RuleTest.Contains, Value = "发票" }] };
        check("ShelfRules matches files by extension, folder, FileType, and FileName while isolating clipboard vs file conditions",
            ShelfRules.Matches(design, @"C:\a\b.PSD") && ShelfRules.Matches(design, @"C:\x.fig") && ShelfRules.Matches(design, @"D:\Design\sub\c.txt")
            && !ShelfRules.Matches(design, @"D:\Design") && !ShelfRules.Matches(design, @"D:\Designs\c.txt")
            && ShelfRules.Matches(installers, @"C:\Downloads\setup.MSI") && ShelfRules.Matches(installers, @"C:\a.pdf") && !ShelfRules.Matches(installers, @"C:\a.zip")
            && ShelfRules.Matches(named, @"C:\票据\三月发票.pdf") && !ShelfRules.Matches(named, @"C:\发票\a.pdf")
            && !ShelfRules.Matches(linksAndPictures, @"C:\a.png") && !ShelfRules.Matches(installers, picture));

        var data = new ShelfData();
        var media = new ShelfCategory { Name = "链接与图片", Rule = linksAndPictures };
        var web = new ShelfCategory { Name = "网页", Rule = new ShelfRule { Conditions = [Kinds(ClipKind.Link)] } };
        var plain = new ShelfCategory { Name = "手动" };
        data.ClipCategories.AddRange([media, web, plain]);
        var link = Shelf.Add(data, Clip("https://example.com"));
        link.Categories.Add(plain.Id);
        ShelfRules.Apply(data, link);
        bool appliedAll = link.Categories.SequenceEqual([plain.Id, media.Id, web.Id]);
        var phrase = Shelf.AddPhrase(data, "https://example.org", now);
        ShelfRules.Apply(data, phrase);
        var hand = Shelf.Add(data, Clip("plain words"));
        hand.Categories.Add(media.Id);
        link.Categories.Remove(web.Id);
        var later = Shelf.Add(data, Clip("https://example.net"));
        var files = new ShelfData();
        var pdfs = new ShelfCategory { Name = "PDF", Rule = installers };
        files.FileCategories.Add(pdfs);
        foreach (var file in Shelf.AddFiles(files, [@"C:\a.pdf", @"C:\b.txt"], null, now)) ShelfRules.Apply(files, file);
        check("ShelfRules.Apply and Outside categorize clips and files while preserving manual categories and skipping phrases",
            appliedAll && phrase.Categories.SequenceEqual([ShelfData.Favorites])
            && data.Clips.Count(c => c.Categories.Contains(media.Id)) == 2
            && ShelfRules.Outside(data, web).SequenceEqual([later, link]) && ShelfRules.Outside(data, plain).Count == 0
            && files.Files.Single(f => f.Path == @"C:\a.pdf").Categories.SequenceEqual([pdfs.Id])
            && files.Files.Single(f => f.Path == @"C:\b.txt").Categories.Count == 0);

        var read = ShelfData.Deserialize(data.Serialize());
        var readRule = read.OwnCategories(ShelfSide.Clipboard).First().Rule!;
        check("Shelf rules round-trip through ShelfData serialization",
            readRule.Conditions.Single().Values.SequenceEqual(["Link", "Image"]) && read.OwnCategories(ShelfSide.Clipboard).Last().Rule is null);
    }
}
