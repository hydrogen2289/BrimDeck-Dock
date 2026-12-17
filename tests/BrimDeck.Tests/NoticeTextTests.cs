using System.Diagnostics;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// User-visible text, Unicode control characters and protocol clipping.
internal static class NoticeTextTests
{
    private const string Coder = "\U0001F469\u200D\U0001F4BB";
    private const string Grin = "\U0001F600";

    internal static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Cleaning(check);
            CombiningMarks(check);
            ClipCleans(check);
        }
        finally { Loc.Use(language); }
    }

    private static void Cleaning(Action<string, bool> check)
    {
        const string England = "\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F";
        check("Text: RTL direction, safe marks/ZWNJ/LRM/RLM preserved, and bidi overrides/isolates/stray tags/Hangul fillers stripped",
            NoticeText.RightToLeft("123 - مرحبا") && !NoticeText.RightToLeft("Hello مرحبا") && !NoticeText.RightToLeft("12345 !?")
            && NoticeText.Clean("می\u200Cخواهم") == "می\u200Cخواهم" && NoticeText.Clean("a\u200Eb\u200Fc\u061Cd") == "a\u200Eb\u200Fc\u061Cd"
            && NoticeText.Clean("a\u202Ab\u202Bc\u202Cd\u202De\u202Ef\u2066g\u2067h\u2068i\u2069j") == "abcdefghij"
            && NoticeText.Clean(England) == England && NoticeText.Clean("tag\U000E0041\U000E007F") == "tag"
            && NoticeText.Clean("a\u3164b\uFFA0c\u115Fd\u1160e") == "abcde"
            && NoticeIntake.FromPipe(new NoticeMessage { AppName = "\u3164" }).AppName == "brim-notify");

        var titled = NoticeIntake.FromPipe(new NoticeMessage { Title = "Outlook\n已付款", AppName = "pay\nme" });
        var run = new NoticeInput { Origin = NoticeOrigin.Cli, AppKey = "cli:x", AppName = "x", InstanceKey = "r", ExitCode = 0, Command = "ma\u200Bke\u202E\nall" };
        var actions = NoticeIntake.FromAgent(new NoticeMessage { Origin = "dbus", AppName = "app", NativeId = "1", Actions = [new() { Key = "ok", Label = "O\u202Ek\nyes" }, new() { Key = "go", Label = "\u200B" }] }, "Ubuntu", agentIsServer: true);
        check("Text: single-line control normalization applies to titles, names, run commands, and WSL action labels",
            NoticeText.Clean("a\nb\r\nc\td\u0085e\u000Bf", singleLine: true) == "a b c d e f" && NoticeText.Clean("a\nb") == "a\nb"
            && NoticeHub.Words(titled).Title == "Outlook 已付款" && titled.AppName == "pay me"
            && NoticeHub.Words(run).Title == "make all 已完成"
            && actions.Actions.Select(a => a.Label).SequenceEqual(["Ok yes", "go"]));
    }

    private static void CombiningMarks(Action<string, bool> check)
    {
        const string Four = "́́́́";
        string zalgo = "e" + new string('\u0301', 12) + "x";
        string stacked = "a" + string.Concat(Enumerable.Repeat(Four + "​", 5));
        check("Marks: caps combining marks (even across removed characters) while preserving Vietnamese/Devanagari/keycap",
            NoticeText.Clean(zalgo) == "e" + new string('\u0301', NoticeProtocol.MaxMarks) + "x"
            && NoticeText.Clean(stacked) == "a" + Four && NoticeProtocol.Clip(stacked, 100) == "a" + Four
            && NoticeText.Clean("Tiếng Việt ở đây") == "Tiếng Việt ở đây" && NoticeText.Clean("1\uFE0F\u20E3 ❤\uFE0F") == "1\uFE0F\u20E3 ❤\uFE0F"
            && NoticeText.Clean("नमस्ते") == "नमस्ते");

        const string Flag = "\U0001F3F4";
        string Tags(int count) => string.Concat(Enumerable.Repeat("\U000E0061", count));
        var watch = Stopwatch.StartNew();
        var many = NoticeText.Clean(Flag + Tags(1990));
        check("Marks: caps subdivision flag tags at MaxFlagTags in linear time",
            NoticeText.Clean(Flag + Tags(20) + "z") == Flag + Tags(NoticeProtocol.MaxFlagTags) + "z"
            && many == Flag + Tags(NoticeProtocol.MaxFlagTags) && watch.ElapsedMilliseconds < 500);
    }

    private static void ClipCleans(Action<string, bool> check)
    {
        string mixed = "t\u200Bi\u2066t\u2069l\u2028e " + Coder;
        var message = new NoticeMessage { Title = "Bu\u200Bild\u202E", Body = "line\u2028next", AppName = "m\uFEFFake" };
        check("Clip: matches Clean, preserves emoji ZWJ/RLM, avoids splitting surrogate pairs, and runs during Validate",
            NoticeProtocol.Clip("a\u200Bb\u2066c\u2069\uFEFFd\u202Ee\u200Ff\U000E0041g", 100) == "abcde\u200Ffg"
            && NoticeProtocol.Clip("x\u2028y\u2029z", 100) == "x\ny\nz" && NoticeProtocol.Clip(Coder, 100) == Coder
            && NoticeProtocol.Clip("\u200B\u200Babc", 2) == "ab" && NoticeProtocol.Clip("a\U000E0041" + Grin, 2) == "a" && NoticeProtocol.Clip("a" + Grin, 3) == "a" + Grin
            && NoticeProtocol.Clip(mixed, 1000) == NoticeText.Clean(mixed)
            && NoticeProtocol.Validate(message) is null && message is { Title: "Build", Body: "line\nnext", AppName: "make" });
    }
}
