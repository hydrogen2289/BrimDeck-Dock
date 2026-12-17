using BrimDeck.Core;

internal static class DockTests
{
    internal static void Run(Action<string, bool> check)
    {
        DockWindowInfo Window(nint handle, string process, string exe, string appId, bool foreground = false) =>
            new(handle, process + " window", process, exe, appId, foreground, false);

        // Pinned first in saved order, running applications after them grouped by AppUserModelID, and a pinned
        // application recognised by its executable even though its windows group under an id.
        var pinned = new[]
        {
            new DockPinnedApp(@"C:\Apps\Editor\editor.exe", Name: "Editor"),
            new DockPinnedApp(@"shell:AppsFolder\Contoso.App_1!App", Name: "Contoso"),
            new DockPinnedApp(@"C:\Apps\Idle\idle.exe", Name: "Idle")
        };
        var windows = new[]
        {
            Window(1, "browser", @"C:\Apps\Browser\browser.exe", "Browser.App", foreground: true),
            Window(2, "editor", @"C:\Apps\Editor\editor.exe", "Editor.App"),
            Window(3, "browser", @"C:\Apps\Browser\browser.exe", "Browser.App"),
            Window(4, "Contoso", @"C:\Program Files\WindowsApps\Contoso\app.exe", "Contoso.App_1!App"),
            Window(5, "notes", @"C:\Apps\Notes\notes.exe", "")
        };
        var items = DockModel.Build(pinned, windows);
        check("Dock shows pinned applications first, in their saved order",
            items.Take(3).Select(item => item.Name).SequenceEqual(["Editor", "Contoso", "Idle"]));
        check("A pinned application claims its running windows by executable and by id",
            items[0].Windows.Count == 1 && items[1].Windows.Count == 1 && !items[2].IsRunning);
        check("Running applications follow, grouped, the foreground one marked",
            items.Count == 5 && items[3].Windows.Count == 2 && items[3].IsForeground && items[4].Name == "notes");

        // A shortcut pin resolved to an executable and an id claims the windows of either.
        var shortcut = new[] { new DockPinnedApp(@"C:\Pins\Editor.lnk", @"C:\Apps\Editor\editor.exe", "Editor.App", "Editor") };
        check("A resolved shortcut pin claims its application",
            DockModel.Build(shortcut, windows)[0].Windows.Count == 1);

        // Unpinned applications keep their places across refreshes instead of following the Z-order.
        var reordered = DockModel.Build([], [windows[4], windows[0]], ["run:id:browser.app", "run:exe:c:\\apps\\notes\\notes.exe"]);
        check("Running applications keep their order while they run",
            reordered.Select(item => item.Name).SequenceEqual(["browser", "notes"]));
        var joined = DockModel.Build([], [windows[4], windows[0]], ["run:exe:c:\\apps\\notes\\notes.exe"]);
        check("A newly running application joins at the end",
            joined.Select(item => item.Name).SequenceEqual(["notes", "browser"]));

        check("Pinning stores the executable, or the id when there is none",
            DockModel.PinTargetFor(items[3]) == @"C:\Apps\Browser\browser.exe"
            && DockModel.PinTargetFor(new DockItem("k", "", "App", "", "Contoso.App_1!App", false, [])) == @"shell:AppsFolder\Contoso.App_1!App"
            && DockModel.PinTargetFor(new DockItem("k", "", "App", "", "", false, [])) == "");

        // Magnification: the peak under the pointer, half of it one cell away, nothing at the reach or beyond.
        check("Magnification peaks under the pointer and falls away over two cells",
            Math.Abs(DockModel.Magnify(0) - 1.35) < 1e-9
            && Math.Abs(DockModel.Magnify(1) - 1.175) < 1e-9
            && DockModel.Magnify(2) == 1 && DockModel.Magnify(-3) == 1 && DockModel.Magnify(double.NaN) == 1);

        check("Dock width is the cells plus the end padding",
            DockModel.Width([36, 36, 64]) == 2 * DockMetrics.EndPadding + 136 && DockModel.Width([]) == 2 * DockMetrics.EndPadding);
        // PixelPerch's dock measures: the buttons and icons keep their fixed size at any thickness (BUTTON_W 36,
        // ICON 20, SEARCH_ICON 19, TRAY_W 30, MIC_ICON 15, LANG_LEN 48, BATTERY_LEN 62, CLOCK_LEN 74, DESKTOP_W 22,
        // DIVIDER 13); only the thickness makes the row taller.
        check("Dock buttons and icons keep PixelPerch's fixed measures",
            DockMetrics.Cell(48) == 36 && DockMetrics.Cell(60) == 36 && DockMetrics.Icon(36) == 20
            && DockMetrics.ButtonWidth == 36 && DockMetrics.IconSize == 20 && DockMetrics.SearchIconSize == 19
            && DockMetrics.StatusIconSize == 15 && DockMetrics.TrayIconSize == 16 && DockMetrics.BatteryIconSize == 16
            && DockMetrics.DividerWidth == 13 && DockMetrics.LangWidth == 48 && DockMetrics.BatteryWidth == 62
            && DockMetrics.ClockWidth == 74 && DockMetrics.TailWidth == 30 && DockMetrics.SpeedWidth == 46 && DockMetrics.DesktopWidth == 22
            && DockMetrics.HighlightSize == 28 && DockMetrics.HighlightRadius == 7 && DockMetrics.TwoLineHighlight == 34
            && DockMetrics.LogoSize == 16 && DockMetrics.LogoGap == 1.5 && DockMetrics.LogoRadius == 1.5
            && DockMetrics.ClockTextSize == 12 && DockMetrics.SpeedTextSize == 11
            && DockMetrics.FitThickness(500) == DockMetrics.ThicknessMax
            && DockMetrics.FitThickness(double.NaN) == DockMetrics.ThicknessDefault);
        check("Dock glass is half solid by default and never below PixelPerch's 20%",
            new DeckSettings().DockTransparency == 50
            && Math.Abs(DockMetrics.GlassOpacity(0) - 1) < 1e-9 && Math.Abs(DockMetrics.GlassOpacity(50) - 0.5) < 1e-9
            && Math.Abs(DockMetrics.GlassOpacity(80) - 0.2) < 1e-9 && Math.Abs(DockMetrics.GlassOpacity(100) - 0.2) < 1e-9
            && Math.Abs(DockMetrics.GlassOpacity(150) - 0.2) < 1e-9 && Math.Abs(DockMetrics.GlassOpacity(-20) - 1) < 1e-9);
        check("Dock pills sit in the bottom gap of the 28 DIP highlight",
            Math.Abs(DockMetrics.PillInset(48, 36) - 3.5) < 1e-9 && Math.Abs(DockMetrics.PillInset(60, 36) - 6.5) < 1e-9
            && Math.Abs(DockMetrics.PillInset(32, 36) - 0.5) < 1e-9 && Math.Abs(DockMetrics.PillInset(48, 30) - 4.0) < 1e-9);
        check("The battery glyph takes PixelPerch's ten steps, its bolt while charging and E83F/EA93 when full",
            DockMetrics.BatteryGlyph(100, false) == '\uE83F' && DockMetrics.BatteryGlyph(94, false) == (char)0xE859
            && DockMetrics.BatteryGlyph(4, false) == '\uE850' && DockMetrics.BatteryGlyph(5, false) == '\uE851'
            && DockMetrics.BatteryGlyph(75, false) == (char)0xE858 && DockMetrics.BatteryGlyph(60, true) == (char)0xE860
            && DockMetrics.BatteryGlyph(85, true) == '\uE83E' && DockMetrics.BatteryGlyph(100, true) == '\uEA93');

        check("Reordering pinned applications moves one entry and clamps",
            DockModel.Reorder(["a", "b", "c"], 0, 2).SequenceEqual(["b", "c", "a"])
            && DockModel.Reorder(["a", "b", "c"], 2, -5).SequenceEqual(["c", "a", "b"])
            && DockModel.Reorder(["a", "b"], 9, 0).SequenceEqual(["a", "b"]));

        check("Pinned targets are trimmed, deduplicated and capped",
            DockModel.NormalizePinned([" a.exe ", "A.EXE", "", null!, "b.exe"]).SequenceEqual(["a.exe", "b.exe"]));

        // Settings: the dock is off by default, unknown numbers and sizes are normalized, and a copy owns its pins.
        var settings = new DeckSettings();
        check("The dock is off by default", !settings.DockEnabled && settings.DockShape == DockShape.Notch
            && settings.DockAutoHide == DockAutoHide.Off && settings.DockThickness == DockMetrics.ThicknessDefault);
        settings = new DeckSettings
        {
            DockShape = (DockShape)9, DockAutoHide = (DockAutoHide)9, DockThickness = 500,
            DockPinnedApps = [@"C:\a.exe", @"c:\A.EXE", " "]
        };
        settings.Normalize();
        check("Unknown dock choices and sizes are normalized",
            settings.DockShape == DockShape.Notch && settings.DockAutoHide == DockAutoHide.Off
            && settings.DockThickness == DockMetrics.ThicknessMax && settings.DockPinnedApps.Count == 1);
        var copy = settings.Copy(); copy.DockPinnedApps.Clear();
        check("A settings copy has its own pinned list", settings.DockPinnedApps.Count == 1);
        check("Dock settings belong to the whole app, not to a profile",
            Profiles.GlobalKeys.Contains(nameof(DeckSettings.DockEnabled))
            && Profiles.GlobalKeys.Contains(nameof(DeckSettings.DockPinnedApps)));

        // Status buttons (PixelPerch's bar): defaults, the wheel's step, speed formatting, the speaker's waves and
        // the language label.
        var fresh = new DeckSettings();
        check("Status buttons: language, network, sound and battery on, show-desktop strip and wheel-anywhere off",
            fresh.DockShowLang && fresh.DockShowNet && fresh.DockShowSound && fresh.DockShowBattery
            && !fresh.DockShowDesktop && !fresh.DockWheelVolume);
        check("Status button settings belong to the whole app too",
            new[] { nameof(DeckSettings.DockShowLang), nameof(DeckSettings.DockShowNet), nameof(DeckSettings.DockShowSound),
                nameof(DeckSettings.DockShowBattery), nameof(DeckSettings.DockShowDesktop), nameof(DeckSettings.DockWheelVolume) }
                .All(key => Profiles.GlobalKeys.Contains(key)));
        check("One wheel notch turns the volume two percent, clamped to 0..1",
            Math.Abs(DockStatusModel.VolumeAfterWheel(0.5f, 120) - 0.52f) < 1e-6 && Math.Abs(DockStatusModel.VolumeAfterWheel(0.5f, -120) - 0.48f) < 1e-6
            && DockStatusModel.VolumeAfterWheel(0.99f, 120) == 1f && DockStatusModel.VolumeAfterWheel(0.01f, -120) == 0f
            && Math.Abs(DockStatusModel.VolumeAfterWheel(0.5f, -240) - 0.46f) < 1e-6);
        check("A rate is bytes over seconds, and nothing for a reset counter or no time",
            DockStatusModel.PerSecond(1000, 3000, 2) == 1000 && DockStatusModel.PerSecond(3000, 1000, 2) == 0
            && DockStatusModel.PerSecond(0, 1000, 0) == 0 && DockStatusModel.PerSecond(0, 1000, -1) == 0);
        check("Short rates read as K, M or G with one decimal under 100",
            DockStatusModel.ShortRate(0) == "0K" && DockStatusModel.ShortRate(100_000) == "800K"
            && DockStatusModel.ShortRate(1_550_000) == "12.4M" && DockStatusModel.ShortRate(25_000_000) == "200M"
            && DockStatusModel.ShortRate(12_500_000) == "100M" && DockStatusModel.ShortRate(200_000_000) == "1.6G");
        check("Full rates read as Kbps, Mbps or Gbps",
            DockStatusModel.Rate(12_500) == "100 Kbps" && DockStatusModel.Rate(1_550_000) == "12.4 Mbps"
            && DockStatusModel.Rate(2_500_000_000) == "20.0 Gbps");
        var lines = DockStatusModel.SpeedLines(1_550_000, 100_000);
        check("The speed readout is two lines, down then up", lines.Down == "\u2193 12.4M" && lines.Up == "\u2191 800K");
        check("The speed tip gives both full rates", DockStatusModel.SpeedTip(1_550_000, 100_000) == "\u2193 12.4 Mbps   \u2191 800 Kbps");
        check("The speaker's waves follow the level and vanish when muted",
            DockStatusModel.Waves(0f, false) == 0 && DockStatusModel.Waves(0.2f, false) == 1 && DockStatusModel.Waves(0.5f, false) == 2
            && DockStatusModel.Waves(0.9f, false) == 3 && DockStatusModel.Waves(0.34f, false) == 2 && DockStatusModel.Waves(0.67f, false) == 3
            && DockStatusModel.Waves(0.9f, true) == 0);
        var label = DockStatusModel.LanguageLabel("zho", "cn");
        check("A keyboard language is its three letters over its region's two, upper-cased",
            label == ("ZHO", "CN") && DockStatusModel.LanguageLabel(" eng ", null) == ("ENG", "")
            && DockStatusModel.LanguageLabel("", "US") is null && DockStatusModel.LanguageLabel(null, null) is null);
    }
}
