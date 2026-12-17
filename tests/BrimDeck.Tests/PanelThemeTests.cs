using System.Text.Json;
using BrimDeck.Core;

internal static class PanelThemeTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        PanelPalette BuiltIn(string id) => PanelThemes.Resolve(PanelThemes.BuiltIn(id)!);
        PanelThemeInfo ByFile(IReadOnlyList<PanelThemeInfo> themes, string name) => themes.Single(theme => theme.Path!.EndsWith(name, StringComparison.Ordinal));
        string Folder(string name, params (string File, string Json)[] files)
        {
            var folder = Path.Combine(root, name);
            foreach (var (file, json) in files)
            {
                var path = Path.Combine(folder, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, json);
            }
            Directory.CreateDirectory(folder);
            return folder;
        }
        ThemeColor S(string hex) => ThemeColor.Parse(hex);

        // ThemeColor parsing, WCAG contrast, translucency and contrast adjustment.
        check("Theme colors parse RGB/ARGB forms, reject invalid/inner-whitespace values, and format opaque colors short",
            S("#9EEBEBF5") == new ThemeColor(0x9E, 0xEB, 0xEB, 0xF5) && S("1d1d1f").ToString() == "#1D1D1F"
            && S("#80FF0000").ToString() == "#80FF0000" && !ThemeColor.TryParse("#12345", out _)
            && !ThemeColor.TryParse("red", out _) && !ThemeColor.TryParse("#  FFFF", out _) && ThemeColor.TryParse(" #00FFFF ", out _));
        var gradient = new[] { S("#0A0613"), S("#1C0B30") };
        check("WCAG contrast accounts for translucent compositing and EnsureContrast holds against single and gradient surfaces",
            Math.Abs(ThemeColor.Contrast(ThemeColor.White, ThemeColor.Black) - 21) < .01
            && Math.Abs(ThemeColor.Contrast(S("#777777"), ThemeColor.White) - 4.48) < .01
            && Math.Abs(ThemeColor.Contrast(S("#80FFFFFF"), ThemeColor.Black) - ThemeColor.Contrast(S("#808080"), ThemeColor.Black)) < .05
            && ThemeColor.Contrast(S("#3A538D").EnsureContrast(ThemeColor.Black, 3), ThemeColor.Black) >= 3
            && S("#5A4A80").EnsureContrast(gradient, 4.5).MinimumContrast(gradient) >= 4.5);

        // Built-in theme metadata & system/fallback lookup.
        check("Built-in themes match file ids, have open licenses, and system/unknown lookup resolves dark/light",
            PanelThemes.BuiltIns.All(theme => PanelThemes.NormalizeId(theme.File.Id) == theme.Id && theme.File.License is "MIT" or "Apache-2.0")
            && PanelThemes.Find("system", true, []).Id == "dark" && PanelThemes.Find("SYSTEM", false, []).Id == "light"
            && PanelThemes.Find("gone", false, []).Id == "dark");

        // Per-theme saved choices & CarryAppChoices across app list reset.
        {
            var kept = new DeckSettings();
            var column = kept.Apps[0];
            column.ThemeColor = "#123456"; column.WarningColor = "#654321"; kept.ClockStyle = ClockStyle.Serif; kept.ClockColor = ClockColor.Cyan;
            PanelThemes.SwitchTheme(kept, "dark", BuiltIn("dark"), "dracula", BuiltIn("dracula"));
            bool firstSwitchClean = column.ThemeColor == "" && column.WarningColor == "" && kept.PanelTheme == "dracula";
            column.ThemeColor = "#ABCDEF"; kept.ClockStyle = ClockStyle.Neon;
            PanelThemes.SwitchTheme(kept, "dracula", BuiltIn("dracula"), "dark", BuiltIn("dark"));
            bool restoredDark = column.ThemeColor == "#123456" && column.WarningColor == "#654321" && kept.ClockStyle == ClockStyle.Serif && kept.ClockColor == ClockColor.Cyan;
            kept.Apps.Add(new AppEntry { ThemeColor = "#111111" });
            PanelThemes.SwitchTheme(kept, "dark", BuiltIn("dark"), "Dracula", BuiltIn("dracula"));
            bool restoredDracula = column.ThemeColor == "#ABCDEF" && kept.ClockStyle == ClockStyle.Neon && kept.Apps[^1].ThemeColor == "";
            var copy = kept.Copy(); copy.ThemeChoices["dark"].Apps.Clear();
            bool copyIsolated = kept.ThemeChoices["dark"].Apps.Count > 0;
            PanelThemes.ForgetTheme(kept, "DARK");
            check("Switching themes preserves per-theme colors and clock choices, isolates copies and forgets deleted themes",
                firstSwitchClean && restoredDark && restoredDracula && copyIsolated && !kept.ThemeChoices.ContainsKey("dark"));

            var reset = new DeckSettings();
            reset.Apps[0].ThemeColor = "#123456";
            PanelThemes.SwitchTheme(reset, "dark", BuiltIn("dark"), "dracula", BuiltIn("dracula"));
            reset.Apps[0].ThemeColor = "#ABCDEF";
            var previous = reset.Apps; reset.Apps = new DeckSettings().Apps;
            PanelThemes.CarryAppChoices(reset, previous);
            bool resetNewIds = reset.Apps[0].InstanceId != previous[0].InstanceId && reset.Apps[0].ThemeColor == "";
            PanelThemes.SwitchTheme(reset, "dracula", BuiltIn("dracula"), "dark", BuiltIn("dark"));
            check("Restoring the app list carries other themes' saved colors and drops unlisted apps",
                resetNewIds && reset.Apps[0].ThemeColor == "#123456"
                && reset.ThemeChoices["dracula"].Apps.Keys.All(key => reset.Apps.Any(app => app.InstanceId.ToString("N") == key)));
        }

        // Renaming theme files safely without touching nested keys, comments or strings.
        {
            const string original = """
                { // my theme
                  "id": "mine", "name": "我的主题", "nameEn": "My theme",
                  "clock": { "gradients": [ { "name": "Neon", "stops": [] } ] },
                  /* "name": "not this" */ "description": "a \"name\" inside" }
                """;
            var renamed = PanelThemes.Renamed(original, "夜航");
            var file = Path.Combine(root, "rename-theme.json"); File.WriteAllText(file, original);
            PanelThemes.RenameFile(file, "  Blue  ");
            check("Renaming updates top-level names, preserves comments/nested names/id, adds missing name and trims file writes",
                renamed.Contains("\"name\": \"夜航\"") && renamed.Contains("\"nameEn\": \"夜航\"") && !renamed.Contains("My theme")
                && renamed.Contains("\"name\": \"Neon\"") && renamed.Contains("/* \"name\": \"not this\" */") && renamed.Contains("a \\\"name\\\" inside")
                && renamed.Contains("\"id\": \"mine\"") && renamed.StartsWith("{ // my theme")
                && PanelThemes.Renamed("""{ "id": "x" }""", "Named").Contains("\"name\": \"Named\"")
                && File.ReadAllText(file).Contains("\"name\": \"Blue\""));
        }

        // Loading user theme folders, inheritance, clamping, error reporting and id conflict precedence.
        var folder = Folder("themes",
            ("sparse.json", """
                { // comments and trailing commas are fine
                  "id": "Sparse Theme", "name": "稀疏", "base": "dracula",
                  "colors": { "textTertiary": "#30303A", },
                  "apps": { "claude": "#202020" },
                }
                """),
            ("neon/theme.json", """{ "name": "Neon", "base": "light", "effects": { "scanlines": 5, "rimWidth": -2 } }"""),
            ("broken.json", "{ not json"),
            ("clash.json", """{ "id": "dracula" }"""),
            ("badcolor.json", """{ "id": "bad", "colors": { "textPrimary": "white" } }"""),
            ("badkey.json", """{ "id": "badkey", "colors": { "background": "#FFFFFF" } }"""),
            ("badbase.json", """{ "id": "badbase", "base": "nothing" }"""));
        var user = PanelThemes.LoadFolder(folder);
        var sparse = user.Single(theme => theme.Id == "sparse-theme");
        var sparsePalette = PanelThemes.Resolve(sparse);
        var neon = PanelThemes.Resolve(user.Single(theme => theme.Id == "neon"));
        check("User themes load files and folders, inherit base, clamp effects and adjust unreadable colors",
            user.Count == 7 && PanelThemes.Find("sparse-theme", true, user) == sparse
            && sparsePalette.Surface.ToString() == "#21222C" && sparsePalette["accent"].ToString() == "#BD93F9"
            && sparsePalette["textTertiary"].MinimumContrast([.. sparsePalette.SurfaceStops, sparsePalette["popup"].Over(sparsePalette.Surface)]) >= 3 && sparsePalette.Adjustments.Any(a => a.Key == "textTertiary")
            && sparsePalette.AppDefault(ProviderId.Claude)!.Value.MinimumContrast(sparsePalette.SurfaceStops) >= 3 && sparsePalette.Adjustments.Any(a => a.Key == "claude")
            && neon.Effects.Scanlines == .12 && neon.Effects.RimWidth == 0 && !neon.IsDark);

        check("Broken, built-in-clashing, null-valued and bad-clock files are unusable with distinct ids and error messages",
            user.Count(theme => !theme.Usable) == 5 && user.Where(theme => !theme.Usable).All(theme => theme.Error!.Length > 0 && theme.Id.StartsWith("file:", StringComparison.Ordinal))
            && ByFile(user, "clash.json") is { Usable: false } && PanelThemes.Find("dracula", true, user).BuiltIn
            && user.Select(theme => theme.Id).Distinct().Count() == user.Count
            && PanelThemes.LoadFolder(Folder("nulls",
                ("id.json", """{ "id": null }"""), ("color.json", """{ "id": "c", "colors": { "surface": null } }"""),
                ("stop.json", """{ "id": "g", "effects": { "surfaceGradient": [null, "#000000"] } }"""),
                ("style.json", """{ "id": "style", "clock": { "style": "sundial" } }"""),
                ("presets.json", """{ "id": "presets", "clock": { "gradients": [ { "name": "x", "stops": ["#000000"] } ] } }""")))
                .All(theme => !theme.Usable && theme.Error is { Length: > 0 } && theme.DisplayName.Length > 0));

        var claimed = PanelThemes.LoadFolder(Folder("claims",
            ("a-copy.json", """{ "id": "shared", "colors": { "surface": "nope" } }"""),
            ("b.json", """{ "id": "shared", "colors": { "surface": "#102030" } }"""),
            ("c.json", """{ "id": "shared" }""")));
        var copied = PanelThemes.LoadFolder(Folder("copies",
            ("my-theme.json", """{ "id": "my-theme", "colors": { "surface": "#101010" } }"""),
            ("my-theme - Copy.json", """{ "id": "my-theme", "colors": { "surface": "#202020" } }""")));
        var halfSaved = PanelThemes.LoadFolder(Folder("halfsaved",
            ("my-theme.json", """{ "id": "my-theme", "colors": { "surface": """),
            ("my-theme - Copy.json", """{ "id": "my-theme", "colors": { "surface": "#202020" } }""")));
        check("Id claims prefer usable files, keep the id on the id-named file over Explorer copies, even while half-saved",
            claimed.Single(theme => theme.Id == "shared").Path!.EndsWith("b.json", StringComparison.Ordinal) && claimed.Count(theme => !theme.Usable) == 2
            && copied.Single(theme => theme.Usable).Path!.EndsWith("my-theme.json", StringComparison.Ordinal) && copied.Single(theme => !theme.Usable).Error!.Length > 0
            && halfSaved.All(theme => !theme.Usable));

        // Templates, exact reproduction of built-ins (including night look) and rounded clock style.
        var templates = Folder("templates");
        var created = PanelThemes.CreateFromTemplate(templates);
        var second = PanelThemes.CreateFromTemplate(templates);
        var made = PanelThemes.LoadFolder(templates);
        File.Move(created, Path.Combine(templates, "renamed.json"));
        var third = PanelThemes.CreateFromTemplate(templates);
        check("CreateFromTemplate makes unique usable themes and never reuses an id carried by a renamed file",
            Path.GetFileName(created) == "my-theme.json" && Path.GetFileName(second) == "my-theme-2.json"
            && made.Any(theme => theme.Id == "my-theme" && theme.Usable) && made.Any(theme => theme.Id == "my-theme-2" && theme.Usable)
            && PanelThemes.LoadFolder(templates).Single(theme => theme.Path == third) is { Usable: true } fresh && fresh.Id != "my-theme");

        bool reproduced = true;
        foreach (var theme in PanelThemes.BuiltIns)
        {
            var original = PanelThemes.Resolve(theme);
            var copy = PanelThemes.Build("copy", PanelThemes.Parse(PanelThemes.FillTemplate("copy", original, theme.Id)));
            reproduced &= original.Colors.All(pair => copy[pair.Key] == pair.Value) && copy.Adjustments.Count == 0
                && original.Effects.SurfaceGradient.SequenceEqual(copy.Effects.SurfaceGradient) && original.Effects.RimGradient.SequenceEqual(copy.Effects.RimGradient)
                && original.Effects with { SurfaceGradient = [], RimGradient = [] } == copy.Effects with { SurfaceGradient = [], RimGradient = [] }
                && Enum.GetValues<ProviderId>().All(id => original.AppDefault(id) == copy.AppDefault(id))
                && original.Clock is { } clock && copy.Clock is { } copyClock && clock.Style == copyClock.Style && clock.Color == copyClock.Color
                && ClockColors.Swatches.All(color => original.ClockPreset(color) == copy.ClockPreset(color))
                && original.ClockGradients.Select(g => g.Name + g.NameEn + string.Join(",", g.Stops)).SequenceEqual(copy.ClockGradients.Select(g => g.Name + g.NameEn + string.Join(",", g.Stops)))
                && original.HasOwnSwatches == copy.HasOwnSwatches && original.Swatches.SequenceEqual(copy.Swatches);
        }
        var holidayTheme = PanelThemes.BuiltIn(PanelThemes.IslandHoliday)!;
        var holidayCopy = PanelThemes.Parse(PanelThemes.FillTemplate("copy", PanelThemes.Resolve(holidayTheme), PanelThemes.IslandHoliday, holidayTheme.File));
        var holidayCopyNight = PanelThemes.Build("copy", holidayCopy, night: true);
        var holidayNight = PanelThemes.Resolve(holidayTheme, true);
        check("FillTemplate reproduces every built-in theme and preserves night look and hours",
            reproduced && holidayCopy.Night is not null && holidayCopy.Daylight is { Day: "06:30", Night: "18:30" } && holidayCopyNight.IsNight && holidayCopyNight.Adjustments.Count == 0
            && holidayNight.Colors.All(pair => holidayCopyNight[pair.Key] == pair.Value) && holidayNight.Apps.All(pair => holidayCopyNight.Apps[pair.Key] == pair.Value)
            && holidayNight.Effects.SurfaceGradient.SequenceEqual(holidayCopyNight.Effects.SurfaceGradient) && holidayNight.Effects.RimGradient.SequenceEqual(holidayCopyNight.Effects.RimGradient)
            && PanelThemes.Build("copy", holidayCopy).Colors.All(pair => PanelThemes.Resolve(holidayTheme)[pair.Key] == pair.Value));

        var roundedFile = PanelThemes.LoadFolder(Folder("rounded", ("rounded.json", """{ "formatVersion": 1, "id": "rounded", "base": "night-owl", "clock": { "style": "Rounded" } }"""))).Single();
        var rounded = PanelThemes.Build("rounded", new PanelThemeFile { Base = "night-owl", Clock = new PanelThemeClock { Style = "rounded" } });
        var roundedSettings = new DeckSettings(); PanelThemes.ApplyClock(rounded, roundedSettings);
        check("Rounded clock style preserves enum order, loads from theme files and round-trips through FillTemplate",
            (int)ClockStyle.Rounded == 10 && (int)ClockStyle.Pixel == 9 && roundedFile.Error is null && roundedSettings.ClockStyle == ClockStyle.Rounded
            && PanelThemes.Parse(PanelThemes.FillTemplate("copy", rounded, "night-owl")).Clock is { Style: "rounded" });

        // High contrast, karaoke fading, notice/state contrast (merged from NoticeThemeFitTests) and warning/critical levels.
        var hcBlack = PanelThemes.HighContrast(S("#000000"), S("#FFFFFF"), S("#3FF23F"), S("#1AEBFF"), S("#000000"));
        var hcWhite = PanelThemes.HighContrast(S("#FFFFFF"), S("#000000"), S("#600000"), S("#37006E"), S("#FFFFFF"));
        var faintHc = PanelThemes.HighContrast(S("#000000"), S("#FFFFFF"), S("#404040"), S("#1AEBFF"), S("#000000"));
        check("High contrast uses system colors with no overlay, maps states to window text and adjusts faint gray text",
            hcBlack.IsDark && !hcWhite.IsDark && hcBlack.Adjustments.Count == 0 && hcWhite.Adjustments.Count == 0
            && hcBlack.Surface == S("#000000") && hcBlack["textPrimary"] == S("#FFFFFF") && hcBlack["textTertiary"] == S("#3FF23F") && hcBlack["accent"] == S("#1AEBFF")
            && hcBlack["onAccent"] == S("#000000") && hcBlack["success"] == S("#FFFFFF") && hcBlack["caution"] == S("#FFFFFF") && hcWhite.Apps.Values.All(color => color == S("#37006E"))
            && new[] { hcBlack, hcWhite }.All(palette => palette.Effects is { SurfaceGradient.Count: 0, RimGradient.Count: 0, Scanlines: 0, Pixel: 0, Texture: 0, ShadowOpacity: 0 }
                && !palette.HasOverlay && palette.Colors.Count == PanelThemes.Tokens.Count)
            && faintHc.Adjustments.Any(a => a.Key == "textTertiary") && faintHc["textTertiary"].MinimumContrast([faintHc.Surface]) >= PanelThemes.TextContrast - .001);

        var normalFaded = KaraokeColors.Faded(S("#FFFFFF"), highContrast: false, hcBlack["textTertiary"]);
        check("High contrast draws clock in window text without glow and karaoke upcoming words in full-strength textTertiary",
            Enum.GetValues<ClockColor>().All(color => ClockColors.Shown(color, true) == ClockColor.White && ClockColors.Shown(color, false) == color)
            && Enum.GetValues<ClockStyle>().All(style => !ClockColors.Glows(style, true))
            && ClockColors.Glows(ClockStyle.Neon, false) && !ClockColors.Glows(ClockStyle.Minimal, false)
            && hcBlack.ClockPreset(ClockColors.Shown(ClockColor.Custom, true)) == S("#FFFFFF") && hcWhite.ClockPreset(ClockColors.Shown(ClockColor.Gradient, true)) == S("#000000")
            && normalFaded == new ThemeColor((byte)(255 * KaraokeColors.FadedShare), 255, 255, 255)
            && new[] { hcBlack, hcWhite, faintHc }.All(palette =>
                KaraokeColors.Faded(palette["textPrimary"], highContrast: true, palette["textTertiary"]) is { A: 255 } word
                && word == palette["textTertiary"] && word.MinimumContrast([palette.Surface]) >= PanelThemes.TextContrast - .001));

        // Merged from NoticeThemeFitTests + warning/critical contrast check.
        var movedFill = PanelThemes.Build("faint", new PanelThemeFile { Colors = new() { ["surface"] = "#000000", ["fill"] = "#40FFFFFF", ["textTertiary"] = "#8A8A8A" } });
        var faintFill = movedFill["fill"].Over(movedFill.Surface);
        var customLight = PanelThemes.Build("custom-light", new PanelThemeFile { Colors = new() { ["surface"] = "#FFFFFF", ["popup"] = "#FFFFFF", ["textPrimary"] = "#101010" } });
        var faintLevels = new[] { "#7A4A00", "#8A2020", "#FFE9A0", "#FFB0B0", "#606060" }.Select(S).ToList();
        check("Tertiary on fill, inherited state colors on light surfaces, and warning/critical levels meet text contrast",
            ThemeColor.Contrast(S("#8A8A8A"), faintFill) < PanelThemes.TextContrast && movedFill.Adjustments.Any(a => a.Key == "textTertiary")
            && ThemeColor.Contrast(movedFill["textTertiary"].Over(faintFill), faintFill) >= PanelThemes.TextContrast - .005
            && customLight["success"].MinimumContrast(customLight.SurfaceStops) >= PanelThemes.TextContrast - .005 && customLight.Adjustments.Any(a => a.Key == "success")
            && customLight["caution"].MinimumContrast(customLight.SurfaceStops) >= PanelThemes.TextContrast - .005 && customLight.Adjustments.Any(a => a.Key == "caution")
            && PanelThemes.LevelContrast >= PanelThemes.TextContrast
            && PanelThemes.BuiltIns.Select(theme => PanelThemes.Resolve(theme)).All(palette =>
                faintLevels.All(color => palette.Readable(color, PanelThemes.LevelContrast).MinimumContrast(palette.SurfaceStops) >= PanelThemes.TextContrast - .001)
                && new[] { palette.WarningDefault, palette.CriticalDefault }.All(color => color is null || color.Value.MinimumContrast(palette.SurfaceStops) >= PanelThemes.TextContrast - .001)));

        // The transparencies, collapsed and expanded: surface, rim and content (merged from SurfaceTransparencyTests).
        var oldT = JsonSerializer.Deserialize<DeckSettings>("{}")!; oldT.Normalize();
        var highT = new DeckSettings { CompactSurfaceTransparency = 150, ExpandedRimTransparency = 120, ExpandedContentTransparency = 95 }; highT.Normalize();
        var lowT = new DeckSettings { ExpandedSurfaceTransparency = -20, CompactContentTransparency = -5 }; lowT.Normalize();
        var keptT = new DeckSettings { CompactSurfaceTransparency = 35, ExpandedContentTransparency = 20 }; keptT.Normalize();
        check("Transparencies default to opaque, clamp to their ranges, copy, and count as see-through by surface or content only",
            !new DeckSettings().SeeThrough && !oldT.SeeThrough && oldT.ExpandedRimTransparency == 0
            && highT.CompactSurfaceTransparency == 100 && highT.ExpandedRimTransparency == 100 && highT.ExpandedContentTransparency == DeckSettings.MaxContentTransparency
            && lowT.ExpandedSurfaceTransparency == 0 && lowT.CompactContentTransparency == 0
            && keptT.SurfaceTransparencyOf(false) == 35 && keptT.SurfaceTransparencyOf(true) == 0 && keptT.ContentTransparencyOf(true) == 20
            && keptT.Copy().CompactSurfaceTransparency == 35 && keptT.SeeThrough && new DeckSettings { CompactRimTransparency = 50 }.SeeThrough == false
            && !JsonSerializer.Serialize(keptT).Contains("SeeThrough"));
        // A file with the one transparency of before, in its settings and in a profile, gives it to both surfaces; rims and content stay opaque.
        var split = SettingsMigrations.Read("""{ "AppVersion": "1.4.1", "SurfaceTransparency": 40, "Profiles": [ { "Name": "B", "Values": { "SurfaceTransparency": 70 } } ] }""");
        var profileValues = split.Profiles.Single(profile => profile.Name == "B").Values!;
        check("The one surface transparency of before becomes the collapsed and the expanded one, in profiles too",
            split.CompactSurfaceTransparency == 40 && split.ExpandedSurfaceTransparency == 40 && split.CompactRimTransparency == 0 && split.ExpandedContentTransparency == 0
            && (int)profileValues["CompactSurfaceTransparency"]! == 70 && (int)profileValues["ExpandedSurfaceTransparency"]! == 70 && !profileValues.ContainsKey("SurfaceTransparency"));
    }
}
