using BrimDeck.Core;

// Global hotkeys (HotkeyText) and keyboard resize/move shortcuts (KeyboardResize, KeyboardMove; merged from KeyboardResizeTests).
internal static class HotkeyTests
{
    // What one hotkey does when the others are saved as given (the rest unset).
    internal static (HotkeyStatus? Status, string Text) Plan(HotkeyKind kind, Func<string, bool> isKey, params (HotkeyKind Kind, string Text)[] saved)
        => HotkeyText.Plan(other => saved.FirstOrDefault(entry => entry.Kind == other).Text ?? "", isKey)[kind];

    internal static void Run(Action<string, bool> check)
    {
        static bool Key(string name) => name.Length > 0 && !name.All(char.IsDigit);

        check("Hotkey normalization enforces modifier order, bare F1-F24/HoldClickThrough rules, and rejects malformed text",
            HotkeyText.Normalize("Ctrl+Alt+K") == "Ctrl+Alt+K" && HotkeyText.Normalize("shift+control+D1") == "Ctrl+Shift+D1"
            && HotkeyText.Normalize("Win+Shift+Alt+Ctrl+Space") == "Ctrl+Alt+Shift+Win+Space" && HotkeyText.Normalize(" Ctrl + Alt + K ") == "Ctrl+Alt+K"
            && HotkeyText.Format(HotkeyModifiers.Win | HotkeyModifiers.Ctrl, "F5") == "Ctrl+Win+F5"
            && HotkeyText.Normalize("F1") == "F1" && HotkeyText.Normalize("F24") == "F24" && HotkeyText.Normalize("F25") == "" && HotkeyText.Normalize("F0") == "" && HotkeyText.Normalize("K") == ""
            && HotkeyText.Normalize("CapsLock", bareKeyOk: true) == "CapsLock" && HotkeyText.Normalize("K", bareKeyOk: true) == ""
            && HotkeyText.AllowsBareKey(HotkeyKind.HoldClickThrough) && !HotkeyText.AllowsBareKey(HotkeyKind.Hide)
            && Plan(HotkeyKind.HoldClickThrough, Key, (HotkeyKind.HoldClickThrough, "CapsLock")) == (null, "CapsLock")
            && Plan(HotkeyKind.Hide, Key, (HotkeyKind.Hide, "CapsLock")).Status == HotkeyStatus.Invalid
            && HotkeyText.Normalize("Ctrl+Ctrl+K") == "" && HotkeyText.Normalize("Ctrl+") == "" && HotkeyText.Normalize("K+Ctrl") == "" && HotkeyText.Normalize(null) == "");

        check("Unset vs invalid status and duplicate precedence: earlier valid hotkeys win, arrows yield to single combinations",
            HotkeyText.IsUnset("") && HotkeyText.IsUnset("  ") && !HotkeyText.IsUnset("Ctrl+K")
            && Plan(HotkeyKind.Hide, Key, (HotkeyKind.Hide, "")).Status == HotkeyStatus.Unset
            && Plan(HotkeyKind.Hide, Key, (HotkeyKind.Hide, "Ctrl+5")).Status == HotkeyStatus.Invalid
            && HotkeyText.Same("Ctrl+Alt+K", "alt+ctrl+k") && !HotkeyText.Same("", "")
            && Plan(HotkeyKind.Hide, Key, (HotkeyKind.Hide, "Ctrl+Alt+K"), (HotkeyKind.Expand, "alt+ctrl+K"), (HotkeyKind.Notices, "Ctrl+Alt+K")) == (null, "Ctrl+Alt+K")
            && Plan(HotkeyKind.Expand, Key, (HotkeyKind.Hide, "Ctrl+Alt+K"), (HotkeyKind.Expand, "alt+ctrl+K")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+K")
            && Plan(HotkeyKind.Notices, Key, (HotkeyKind.Hide, "Ctrl+Alt+K"), (HotkeyKind.Notices, "alt+ctrl+K")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+K")
            && Plan(HotkeyKind.Notices, Key, (HotkeyKind.Hide, "Ctrl+5"), (HotkeyKind.Expand, "Ctrl+"), (HotkeyKind.Notices, "Ctrl+Alt+N")) == (null, "Ctrl+Alt+N")
            && Plan(HotkeyKind.Move, Key, (HotkeyKind.Resize, "Ctrl+Alt+Arrows"), (HotkeyKind.Move, "Ctrl+Alt+Arrows")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+Arrows")
            && Plan(HotkeyKind.Resize, Key, (HotkeyKind.Refresh, "Ctrl+Alt+Right"), (HotkeyKind.Resize, "Ctrl+Alt+Arrows")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+Arrows")
            && Plan(HotkeyKind.ClickThrough, Key, (HotkeyKind.ClickThrough, "Ctrl+Alt+Arrows")).Status == HotkeyStatus.Invalid
            && HotkeyText.IsArrows(HotkeyKind.Move) && HotkeyText.IsArrows(HotkeyKind.Resize) && !HotkeyText.IsArrows(HotkeyKind.Page1));

        var all = new DeckSettings();
        foreach (var kind in Enum.GetValues<HotkeyKind>()) all.SetHotkey(kind, kind.ToString());
        check("Every hotkey setting defaults to unset, stores independently, and Line style restores last ShapeStyle",
            Enum.GetValues<HotkeyKind>().All(kind => all.Hotkey(kind) == kind.ToString() && new DeckSettings().Hotkey(kind) == "")
            && Normalized(new DeckSettings { Page10Hotkey = null!, MoveHotkey = null!, ResizeHotkey = null! }) is { Page10Hotkey: "", MoveHotkey: "", ResizeHotkey: "" }
            && Normalized(new DeckSettings { Style = CompactStyle.Capsule }).ShapeStyle == CompactStyle.Capsule
            && Normalized(new DeckSettings { Style = CompactStyle.Line, ShapeStyle = CompactStyle.Capsule }).ShapeStyle == CompactStyle.Capsule
            && Normalized(new DeckSettings { Style = CompactStyle.Line, ShapeStyle = CompactStyle.Line }).ShapeStyle == CompactStyle.Notch);

        // Arrow shortcuts: require Alt + another modifier (avoiding system arrow shortcuts), extras round-trip, and overlap detection.
        check("Arrow shortcuts require Alt plus another modifier, format extras cleanly, and expand to four arrow combinations",
            HotkeyText.TryParseArrows("alt+ctrl+arrows", out var mods) && mods == (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt)
            && HotkeyText.TryParseArrows("Alt+Shift+Arrows", out _) && HotkeyText.TryParseArrows("Alt+Win+Arrows", out _)
            && !HotkeyText.TryParseArrows("Arrows", out _) && !HotkeyText.TryParseArrows("Ctrl+Alt+Left", out _)
            && !HotkeyText.TryParseArrows("Alt+Arrows", out _) && !HotkeyText.TryParseArrows("Shift+Arrows", out _) && !HotkeyText.TryParseArrows("Ctrl+Shift+Arrows", out _)
            && HotkeyText.ArrowExtras("win+shift+alt+ctrl+arrows") == "Ctrl+Shift+Win" && HotkeyText.ArrowExtras("Ctrl+Shift+Arrows") == ""
            && HotkeyText.FromArrowExtras(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt) == "Ctrl+Alt+Arrows"
            && HotkeyText.FromArrowExtras(HotkeyModifiers.Alt) == "" && HotkeyText.FromArrowExtras(HotkeyModifiers.None) == ""
            && HotkeyText.ArrowExtras(HotkeyText.FromArrowExtras(HotkeyModifiers.Shift | HotkeyModifiers.Win)) == "Shift+Win"
            && HotkeyText.Combinations("Ctrl+Alt+Arrows").SequenceEqual(["Ctrl+Alt+Left", "Ctrl+Alt+Right", "Ctrl+Alt+Up", "Ctrl+Alt+Down"])
            && HotkeyText.Overlap("Ctrl+Alt+Arrows", "alt+ctrl+Down") && !HotkeyText.Overlap("Ctrl+Alt+Arrows", "Ctrl+Shift+Down"));

        check("Arrow resize shortcut yields to conflicting hide/expand arrows and ignores invalid shortcuts",
            Plan(HotkeyKind.Resize, Key, (HotkeyKind.Resize, "Ctrl+Alt+Arrows"), (HotkeyKind.Hide, "Ctrl+Alt+Up")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+Arrows")
            && Plan(HotkeyKind.Resize, Key, (HotkeyKind.Resize, "Ctrl+Alt+Arrows"), (HotkeyKind.Expand, "Ctrl+Alt+Left")) == (HotkeyStatus.Duplicate, "Ctrl+Alt+Arrows")
            && Plan(HotkeyKind.Resize, Key, (HotkeyKind.Resize, "Ctrl+Alt+Arrows"), (HotkeyKind.Hide, "Ctrl+Alt+5"), (HotkeyKind.Expand, "Ctrl+")) == (null, "Ctrl+Alt+Arrows"));

        // KeyboardResize steps, clamping and per-page size isolation.
        double width = 460, narrow = 460;
        for (int i = 0; i < 40; i++)
        {
            width = KeyboardResize.Next(width, KeyboardResize.Direction.Wider, 440, 1200);
            narrow = KeyboardResize.Next(narrow, KeyboardResize.Direction.Narrower, 440, 1200);
        }
        var settings = new DeckSettings();
        var usage = DeckPages.Size(settings, DeckPage.Usage);
        var monitor = DeckPages.Size(settings, DeckPage.Monitor);
        var (minWidth, maxWidth, minHeight, maxHeight) = DeckPages.Limits(settings, DeckPage.Music);
        var music = DeckPages.Size(settings, DeckPage.Music);
        DeckPages.SetSize(settings, DeckPage.Music,
            KeyboardResize.Next(music.Width, KeyboardResize.Direction.Wider, minWidth, maxWidth),
            KeyboardResize.Next(music.Height, KeyboardResize.Direction.Taller, minHeight, maxHeight));
        check("KeyboardResize maps directions, steps within page limits and changes only the active page",
            KeyboardResize.Of(0) == KeyboardResize.Direction.Narrower && KeyboardResize.Of(3) == KeyboardResize.Direction.Taller
            && KeyboardResize.Horizontal(KeyboardResize.Direction.Wider) && !KeyboardResize.Horizontal(KeyboardResize.Direction.Taller)
            && KeyboardResize.Next(460, KeyboardResize.Direction.Wider, 440, 1200) == 460 + KeyboardResize.Step
            && KeyboardResize.Next(300.4, KeyboardResize.Direction.Taller, 140, 400) == 324
            && width == 1200 && narrow == 440 && KeyboardResize.Next(500, KeyboardResize.Direction.Wider, 440, 300) == 440
            && DeckPages.Size(settings, DeckPage.Music) == (music.Width + KeyboardResize.Step, music.Height + KeyboardResize.Step)
            && DeckPages.Size(settings, DeckPage.Usage) == usage && DeckPages.Size(settings, DeckPage.Monitor) == monitor);

        check("KeyboardMove maps arrows along edge or freely for capsule and clamps within limits",
            KeyboardMove.Delta(0, CompactStyle.Notch, ScreenEdge.Top) == (-KeyboardMove.Step, 0) && KeyboardMove.Delta(3, CompactStyle.Notch, ScreenEdge.Top) == (0, 0)
            && KeyboardMove.Delta(3, CompactStyle.Line, ScreenEdge.Left) == (KeyboardMove.Step, 0) && KeyboardMove.Delta(1, CompactStyle.Line, ScreenEdge.Right) == (0, 0)
            && KeyboardMove.Delta(2, CompactStyle.Capsule, ScreenEdge.Top) == (0, -KeyboardMove.Step) && KeyboardMove.Delta(1, CompactStyle.Capsule, ScreenEdge.Top) == (KeyboardMove.Step, 0)
            && KeyboardMove.Next(0, KeyboardMove.Step, -300, 300) == KeyboardMove.Step && KeyboardMove.Next(290, KeyboardMove.Step, -300, 300) == 300
            && KeyboardMove.Next(4000, -KeyboardMove.Step, -300, 300) == 300 - KeyboardMove.Step
            && KeyboardMove.Next(double.NaN, KeyboardMove.Step, 0, 100) == 50 + KeyboardMove.Step && KeyboardMove.Next(5, KeyboardMove.Step, 20, 10) == 20);
    }

    private static DeckSettings Normalized(DeckSettings settings) { settings.Normalize(); return settings; }
}
