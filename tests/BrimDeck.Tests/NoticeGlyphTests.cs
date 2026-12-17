using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Notice glyphs/badges, chat conversation grouping, theme/high-contrast glyph & glow readability, and IslandLiquid animation bounds.
internal static class NoticeGlyphTests
{
    internal static void Run(Action<string, bool> check)
    {
        check("Notice glyphs: all glyphs have screen-reader names, kind overrides category, and source badges map non-native origins",
            NoticeGlyphs.All.All(glyph => NoticeGlyphs.Name(glyph) is { Length: > 0 } name && name != glyph.ToString() || glyph == NoticeGlyph.Linux)
            && NoticeGlyphs.Kind("clipboard") == NoticeGlyph.Clipboard
            && NoticeGlyphs.Kind("frobnicate") is null && NoticeGlyphs.Kind(null) is null
            && NoticeGlyphs.Status(NoticeCategory.Message, "alarm") == NoticeGlyph.Alarm
            && NoticeGlyphs.Status(NoticeCategory.Error, "unknown-kind") == NoticeGlyph.Error
            && NoticeGlyphs.Source(NoticeOrigin.Wsl, NoticeKeys.Wsl("Ubuntu", "notify-send")) == NoticeGlyph.Linux
            && NoticeGlyphs.Source(NoticeOrigin.Cli, NoticeKeys.Cli(null, "build")) == NoticeGlyph.Terminal
            && NoticeGlyphs.Source(NoticeOrigin.Windows, NoticeKeys.Windows("Microsoft.YourPhone_8wekyb3d8bbwe!App")) == NoticeGlyph.Phone
            && NoticeGlyphs.Source(NoticeOrigin.Windows, NoticeKeys.Windows("Chrome._crx_abcdefghijklmnop")) == NoticeGlyph.Browser
            && NoticeGlyphs.Source(NoticeOrigin.Windows, NoticeKeys.Windows("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App")) is null);

        // Regression 13ac6c2e: only chat apps group same-title notices into one conversation; mail and other apps stay apart.
        Notice Made(string key, string name, string title) => new() { AppKey = key, AppName = name, Origin = NoticeOrigin.Windows, Title = title };
        bool Together(Notice a, Notice b) => NoticeConversations.Key(a) == NoticeConversations.Key(b);
        string qq = NoticeKeys.Windows("QQ"), wechat = WeChatRows.AppKey, outlook = NoticeKeys.Windows("Microsoft.Office.OUTLOOK.EXE.15");
        string mailAccount = NoticeKeys.Internal("mail:" + Guid.NewGuid().ToString("N"));
        check("Conversations: chat apps group by title while mail and non-chat apps stay separate",
            Together(Made(qq, "QQ", "小组"), Made(qq, "QQ", "小组")) && Together(Made(wechat, "微信", "小周"), Made(wechat, "微信", "小周"))
            && !Together(Made(qq, "QQ", "小组"), Made(qq, "QQ", "小周")) && !Together(Made(qq, "QQ", ""), Made(qq, "QQ", ""))
            && !Together(Made(outlook, "Outlook", "Luohuidong"), Made(outlook, "Outlook", "Luohuidong"))
            && !Together(Made(mailAccount, "someone@qq.com", "Luohuidong"), Made(mailAccount, "someone@qq.com", "Luohuidong"))
            && !Together(Made(NoticeKeys.Windows("Claude"), "Claude", "BrimDeck"), Made(NoticeKeys.Windows("Claude"), "Claude", "BrimDeck")));
        // The plain "有新消息" of a taskbar flash is titled with the application's name, not a chat's: each stands alone.
        Notice Flash(int group) => new() { AppKey = wechat, AppName = "微信", Origin = NoticeOrigin.Windows, Title = "微信", Body = "有新消息", InstanceKey = $"flash:wechat:1:{group}" };
        check("Conversations: taskbar flash notices are not grouped by their application-name title",
            !Together(Flash(1), Flash(2)) && !Together(Flash(1), Made(wechat, "微信", "微信")));

        var custom = PanelThemes.Build("glyph-test", PanelThemes.Parse("""
            {"base":"light","colors":{"surface":"#F4F1EA","danger":"#FFB3B3","accent":"#C8E6FF","fill":"#0F000000"},
             "apps":{"warning":"#FFE680"},"effects":{"surfaceGradient":["#FFFFFF","#E9F2FF"]}}
            """));
        var palettes = PanelThemes.BuiltIns.Select(PanelThemes.Resolve).Append(custom).ToList();
        var weak = new List<string>();
        foreach (var palette in palettes)
        {
            var colors = NoticeGlyphColors.FromPalette(palette);
            foreach (var tone in Enum.GetValues<NoticeGlyphTone>())
            {
                var color = colors.Tone(tone);
                if (!color.IsOpaque || color.MinimumContrast(colors.Backdrops) < NoticeGlyphColors.Minimum - .01) weak.Add(palette.Id + ":" + tone);
                if (ThemeColor.Contrast(colors.BadgeInk, color) < NoticeGlyphColors.Minimum - .01) weak.Add(palette.Id + ":ink-" + tone);
            }
            foreach (var preset in AppPresets.Palette.Append("#FFFFFF").Append("#000000").Append("#FFE000"))
                if (colors.OnPlate(ThemeColor.Parse(preset)).MinimumContrast(colors.Backdrops) < NoticeGlyphColors.Minimum - .01) weak.Add(palette.Id + ":app" + preset);
        }
        check("Notice glyph colors keep 3:1 across built-in and custom themes (" + string.Join(", ", weak.Take(6)) + ")", weak.Count == 0);

        (string Window, string Text, string Control, string Highlight, string HighlightText)[] schemes =
        [
            ("#000000", "#FFFFFF", "#000000", "#1AEBFF", "#000000"),
            ("#FFFFFF", "#000000", "#FFFFFF", "#37006E", "#FFFFFF"),
            ("#000000", "#FFFFFF", "#000000", "#101010", "#FFFFFF"),
        ];
        bool systemOnly = true, systemReads = true;
        foreach (var s in schemes)
        {
            var colors = NoticeGlyphColors.FromSystem(ThemeColor.Parse(s.Window), ThemeColor.Parse(s.Text), ThemeColor.Parse(s.Control), ThemeColor.Parse(s.Highlight), ThemeColor.Parse(s.HighlightText));
            var allowed = new[] { s.Window, s.Text, s.Control, s.Highlight, s.HighlightText }.Select(ThemeColor.Parse).ToHashSet();
            foreach (var tone in Enum.GetValues<NoticeGlyphTone>())
            {
                var color = colors.Tone(tone);
                systemOnly &= allowed.Contains(color) && allowed.Contains(colors.BadgeInk);
                systemReads &= color.MinimumContrast(colors.Backdrops) >= NoticeGlyphColors.Minimum && ThemeColor.Contrast(colors.BadgeInk, color) >= NoticeGlyphColors.Minimum;
            }
            systemOnly &= allowed.Contains(colors.OnPlate(ThemeColor.Parse("#FF8800"))) && colors.HighContrast;
        }
        check("High contrast notice glyphs use system colors only and keep 3:1 contrast", systemOnly && systemReads);

        // Merged from NoticeGlowTests.cs (regression b235ccdd): text stays >= 4.5:1 over detail glow in Dark and Light themes.
        bool glowReadable = new[] { PanelThemes.Dark, PanelThemes.Light }.All(theme =>
        {
            var palette = PanelThemes.Resolve(PanelThemes.BuiltIn(theme)!);
            var color = palette["accent"];
            var glow = color.WithAlpha(NoticeGlow.Center(color, palette));
            var backgrounds = palette.SurfaceStops.Select(stop => glow.Over(stop)).ToList();
            return palette["textSecondary"].MinimumContrast(backgrounds) >= PanelThemes.TextContrast - .001
                && palette["textTertiary"].MinimumContrast(backgrounds) >= PanelThemes.TextContrast - .001;
        });
        check("Notice glow: secondary and tertiary text stay readable (>= 4.5:1) over Dark and Light glow", glowReadable);

        // On a light surface no glow differs from it by more than LightDifference, a blue one makes it no bluer than LightBlue and is
        // held well below the others; on a dark one nothing is held.
        var lightPalette = PanelThemes.Resolve(PanelThemes.BuiltIn(PanelThemes.Light)!);
        var lightSurface = lightPalette.SurfaceStops[0].Over(ThemeColor.Black);
        var blue = lightPalette.Readable(ThemeColor.Parse("#3B82F6"));
        byte blueCenter = NoticeGlow.Center(blue, lightPalette);
        bool blueHeld = blueCenter < NoticeGlow.Faint && NoticeGlow.Bluer(blue.WithAlpha(blueCenter).Over(lightSurface), lightSurface) <= NoticeGlow.LightBlue + .0005;
        bool othersHeld = new[] { "#E5484D", "#2EAD5B", "#F5B400", "#888888" }.All(text =>
        {
            var color = lightPalette.Readable(ThemeColor.Parse(text));
            byte center = NoticeGlow.Center(color, lightPalette);
            return center > blueCenter + 6 && ThemeColor.Difference(color.WithAlpha(center).Over(lightSurface), lightSurface) <= NoticeGlow.LightDifference + .001;
        });
        var darkPalette = PanelThemes.Resolve(PanelThemes.BuiltIn(PanelThemes.Dark)!);
        bool darkKept = NoticeGlow.Center(darkPalette.Readable(ThemeColor.Parse("#3B82F6")), darkPalette) >= NoticeGlow.Faint
            && NoticeGlow.Share(ThemeColor.Parse("#1C1C1E")) == 0;
        check("Notice glow: held on a light surface, blue the most; a dark surface keeps its strength", blueHeld && othersHeld && darkKept);

        // Merged from IslandLiquidTests.cs: ripple reaches middle of long forms, settles cleanly, respects liquid:false, and sheds no drops after settle.
        bool ripplesOk = new[] { IslandForm.Capsule, IslandForm.Notch }.All(form =>
        {
            var model = new IslandLiquid(form, 1340, 32);
            var middle = model.Outline.MinBy(point => Math.Abs(point.S - model.OutlineLength / 2));
            bool moves = Enumerable.Range(1, 60).Any(i => model.EdgeOut(middle.S, model.Settled * i / 60) > 0);
            return moves && model.Outline.All(point => model.EdgeOut(point.S, model.Settled) == 0);
        });
        var still = new IslandLiquid(IslandForm.Capsule, 196, 32, liquid: false);
        var line = new IslandLiquid(IslandForm.Line, 56, 4);
        var circles = new List<IslandLiquid.Circle>();
        var necks = new List<IslandLiquid.Neck>();
        line.LineDrops(line.Settled, circles, necks);
        check("IslandLiquid: ripples reach center and settle on Capsule/Notch, stay still when disabled, and shed no drops after settling on Line",
            ripplesOk && still.Settled == 0 && still.Outline.All(p => still.EdgeOut(p.S, .3) == 0) && circles.Count == 0 && necks.Count == 0);

        // The capsule and the notch move symmetrically about the island's vertical middle line (the user's 1.4.0 video, 2026-12-07):
        // the outline itself, how far each point stands out, and the beads in mirrored pairs. Widths up to twice RelayMost (200),
        // between twice and three times it (swells coming in) and beyond (the swells alone carry the motion).
        var lopsided = new List<string>();
        bool moved = true, beaded = true;
        foreach (var form in new[] { IslandForm.Notch, IslandForm.Capsule })
            foreach (double width in new[] { 120.0, 196, 380, 500, 700, 1340 })
            {
                var model = new IslandLiquid(form, width, 32);
                var outline = model.Outline;
                int count = outline.Count;
                for (int i = 0; i < count; i++)
                {
                    var (a, b) = (outline[i], outline[count - 1 - i]);
                    if (Math.Abs(a.X + b.X - width) > 1e-9 || Math.Abs(a.Y - b.Y) > 1e-9 || Math.Abs(a.Nx + b.Nx) > 1e-9 || Math.Abs(a.Ny - b.Ny) > 1e-9
                        || Math.Abs(a.S + b.S - model.OutlineLength) > 1e-6) { lopsided.Add($"{form} {width} outline {i}"); break; }
                }
                var edge = new double[count];
                var beads = new List<IslandLiquid.Circle>();
                bool anyEdge = false, anyBead = false;
                for (int k = 1; k < 80; k++)
                {
                    double t = model.Settled * k / 80;
                    model.EdgeOuts(t, edge);
                    for (int i = 0; i < count; i++)
                    {
                        anyEdge |= edge[i] > .5;
                        if (Math.Abs(edge[i] - edge[count - 1 - i]) > 1e-6) { lopsided.Add($"{form} {width} edge t={t:F3} at {i}"); break; }
                    }
                    model.Beads(t, beads);
                    anyBead |= beads.Count > 0;
                    if (beads.Count % 2 != 0 || beads.Any(b => !beads.Any(m => Math.Abs(m.X - (width - b.X)) < 1e-6 && Math.Abs(m.Y - b.Y) < 1e-6 && Math.Abs(m.R - b.R) < 1e-9)))
                        lopsided.Add($"{form} {width} beads t={t:F3}");
                }
                moved &= anyEdge; beaded &= anyBead;
            }
        check("IslandLiquid: Notch and Capsule ripples, swells and beads mirror each other about the vertical middle (" + string.Join(", ", lopsided.Take(4)) + ")",
            lopsided.Count == 0 && moved && beaded);
    }
}
