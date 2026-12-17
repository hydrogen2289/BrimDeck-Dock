using System.Text.RegularExpressions;
using BrimDeck.Core;

// The rule of the collapsed row's line (src/BrimDeck/CompactText.cs): every word in the row is drawn through CompactText or
// CompactWords, which centre it on the row's midline by the ink of its kind, and every icon stands in a CompactMark. A text block, a
// formatted text drawn by hand or a helper that makes one stands where its line box puts it, up to a pixel off the line. The
// check of the drawn row (tests/BrimDeck.IslandChecks, "line") measures each part it knows; this keeps text from coming in past
// CompactText where it does not look, and a new part of the row from going unmeasured.
static class CompactTextRuleTests
{
    // The files of the collapsed row: Compact*.cs, MainWindow.Compact*.cs and the strips. CompactText and CompactLine are the line
    // itself; CompactStylePreview is a sketch of the row's shapes in the settings, at a few pixels' size.
    private static readonly string[] Exempt = ["CompactText.cs", "CompactLine.cs", "CompactStylePreview.cs"];
    // Classes of the row in files that hold more than the row.
    private static readonly Dictionary<string, string> Classes = new() { ["WeatherPanel.cs"] = "CompactWeatherBadge" };

    // What puts text in the row past CompactText.
    private const string Bypass = @"\bnew\s+(TextBlock|TextBox|Label|AccessText|Glyphs|FormattedText)\b|\.DrawText\s*\(|\bUI\.(Text|Line|Centered|Fixed|InkCentered)\s*\(|\bBaselineKept\s*\(|\bAgendaFields\.Words\s*\(";

    // Each part of the row and what the line check builds it with: a new part goes here and in the check's Parts.
    private static readonly Dictionary<CompactPart, string> Measured = new()
    {
        [CompactPart.Rings] = "new QuotaCarousel(",
        [CompactPart.Music] = "new MusicMarquee",
        [CompactPart.Monitor] = "new MonitorStrip(",
        [CompactPart.Equalizer] = "new MusicEqualizer",
        [CompactPart.Clock] = "new ClockFace(",
        [CompactPart.Transfer] = "CompactStacks.Tray(",
        [CompactPart.Devices] = "new DeviceStrip(",
        [CompactPart.Notices] = "CompactStacks.Row(",
        [CompactPart.Agents] = "(\"agents\"",
        [CompactPart.Agenda] = "AgendaStripView.Row(",
        [CompactPart.Weather] = "CompactWeatherBadge.Build(",
    };

    public static void Run(Action<string, bool> check)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BrimDeck.sln"))) root = root.Parent;
        if (root is null) { check("Collapsed row text: the source tree is found", false); return; }
        string source = Path.Combine(root.FullName, "src", "BrimDeck");

        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            bool row = name.StartsWith("Compact", StringComparison.Ordinal) || name.StartsWith("MainWindow.Compact", StringComparison.Ordinal) || name.Contains("Strip", StringComparison.Ordinal);
            if (Exempt.Contains(name) || !row && !Classes.ContainsKey(name)) continue;
            string text = File.ReadAllText(file);
            int from = 0, to = text.Length;
            if (!row)
            {
                var start = Regex.Match(text, $@"\bclass\s+{Classes[name]}\b");
                if (!start.Success) { found.Add($"{name}: class {Classes[name]} not found"); continue; }
                from = start.Index;
                var next = Regex.Match(text[(from + start.Length)..], @"\n(internal|public|sealed|static|file)\b[^\n]*\b(class|record|struct|enum)\s");
                to = next.Success ? from + start.Length + next.Index : text.Length;
            }
            foreach (Match match in Regex.Matches(text[from..to], Bypass))
            {
                int line = text[..(from + match.Index)].Count(ch => ch == '\n') + 1;
                found.Add($"{name}:{line} {match.Value.Trim()}");
            }
        }
        check("Collapsed row text: the row's words are drawn through CompactText or CompactWords, its icons set in CompactMark" + (found.Count > 0
            ? $" ({string.Join("; ", found)}: a text block or a text drawn by hand stands up to a pixel off the row's midline)" : ""), found.Count == 0);

        string lineCheck = File.ReadAllText(Path.Combine(root.FullName, "tests", "BrimDeck.IslandChecks", "CompactLineChecks.cs"));
        check("Collapsed row text: the ink tolerance is 0.52 of a device pixel",
            Regex.IsMatch(File.ReadAllText(Path.Combine(source, "CompactText.cs")), @"\bTolerance\s*=\s*0?\.52\s*;") &&
            lineCheck.Contains("Allowed = CompactText.Tolerance", StringComparison.Ordinal));
        var unknown = Enum.GetValues<CompactPart>().Where(part => !Measured.ContainsKey(part)).ToList();
        var missing = Measured.Where(part => !lineCheck.Contains(part.Value, StringComparison.Ordinal)).Select(part => part.Key).ToList();
        check("Collapsed row text: every part of the row is measured by the line check (tests/BrimDeck.IslandChecks, \"line\")" + (unknown.Count + missing.Count > 0
            ? $" ({string.Join(", ", unknown.Concat(missing))}: build it in CompactLineChecks.Parts and enter it in CompactTextRuleTests.Measured)" : ""),
            unknown.Count == 0 && missing.Count == 0);
    }
}
