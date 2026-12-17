using BrimDeck.Core;

// Themes with night and dusk looks: daylight mode (clock or Windows dark/light), hours parsing/validation,
// transitions across midnight and DST, dusk palette contrast, template copy, and ThemeDaylight settings.
internal static class DaylightTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        var day0 = new DateTime(2026, 10, 24);
        PanelThemeFile Theme(string mode = "", string day = "06:30", string night = "18:30", int? dusk = null, bool withDusk = true) => new()
        {
            Base = "dark",
            Night = new PanelThemeFile { Colors = new() { ["surface"] = "#0B1622" } },
            Dusk = withDusk ? new PanelThemeFile { Colors = new() { ["surface"] = "#2A1A2E" } } : null,
            Daylight = new PanelThemeDaylight { Mode = mode, Day = day, Night = night, DuskMinutes = dusk }
        };
        DaylightLook At(PanelThemeFile file, int hour, int minute, bool appsLight = true, string? setting = null, int addDays = 0)
            => PanelThemes.LookAt(file, day0.AddDays(addDays).AddHours(hour).AddMinutes(minute), appsLight, setting);
        DateTime? Next(PanelThemeFile file, int hour, int minute, string? setting = null) => PanelThemes.NextDaylightChange(file, day0.AddHours(hour).AddMinutes(minute), setting);

        // Mode parsing and folder validation for night/dusk/daylight fields.
        var folder = Path.Combine(root, "daylight");
        Directory.CreateDirectory(folder);
        const string night = "\"night\": { \"colors\": { \"surface\": \"#0B1622\" } }";
        foreach (var (name, json) in new[]
        {
            ("sys-mode", $$"""{ "id": "sys-mode", "daylight": { "mode": "system" }, {{night}} }"""),
            ("dusk", $$"""{ "id": "dusk", "daylight": { "mode": "clock", "day": "07:00", "night": "19:00", "duskMinutes": 90 }, {{night}}, "dusk": { "colors": { "surface": "#2A1A2E" } } }"""),
            ("good-night", """{ "id": "good-night", "base": "light", "night": { "colors": { "surface": "#101010", "textPrimary": "#FFFFFF" } }, "daylight": { "day": "07:00", "night": "21:00" } }"""),
            ("bad-mode", $$"""{ "id": "bad-mode", "daylight": { "mode": "auto" }, {{night}} }"""),
            ("short-dusk", $$"""{ "id": "short-dusk", "daylight": { "duskMinutes": 10 }, {{night}}, "dusk": { "colors": {} } }"""),
            ("long-dusk", $$"""{ "id": "long-dusk", "daylight": { "duskMinutes": 181 }, {{night}}, "dusk": { "colors": {} } }"""),
            ("text-minutes", $$"""{ "id": "text-minutes", "daylight": { "duskMinutes": "sixty" }, {{night}} }"""),
            ("bad-dusk", $$"""{ "id": "bad-dusk", {{night}}, "dusk": { "colors": { "surface": "dusky" } } }"""),
            ("lonely-dusk", """{ "id": "lonely-dusk", "dusk": { "colors": { "surface": "#2A1A2E" } } }"""),
            ("bad-night", """{ "id": "bad-night", "night": { "colors": { "nope": "#000000" } } }"""),
            ("bad-hours", """{ "id": "bad-hours", "night": { }, "daylight": { "day": "6.30", "night": "18:30" } }"""),
            ("null-night", """{ "id": "null-night", "night": { "apps": { "claude": null } } }""")
        }) File.WriteAllText(Path.Combine(folder, name + ".json"), json);
        var loaded = PanelThemes.LoadFolder(folder).ToDictionary(theme => PanelThemes.FileName(theme.Path!));
        check("Daylight modes parse and valid night/dusk theme files load cleanly",
            PanelThemes.ParseDaylightMode("") == DaylightMode.Clock && PanelThemes.ParseDaylightMode("clock") == DaylightMode.Clock
            && PanelThemes.ParseDaylightMode(" System ") == DaylightMode.System && PanelThemes.ParseDaylightMode("auto") is null
            && loaded["sys-mode"].Error is null && loaded["dusk"].Error is null
            && loaded["dusk"].File is { Dusk: not null, Daylight: { Mode: "clock", DuskMinutes: 90 } }
            && loaded["good-night"].Usable && PanelThemes.Resolve(loaded["good-night"], true).Surface == ThemeColor.Parse("#101010"));
        check("Invalid daylight modes, dusk ranges/types, hours, and night/dusk colors are rejected as file errors",
            new[] { "bad-mode", "short-dusk", "long-dusk", "text-minutes", "bad-dusk", "lonely-dusk", "bad-night", "bad-hours", "null-night" }
                .All(name => loaded[name] is { Usable: false, Error.Length: > 0 })
            && loaded["bad-night"].Error!.Contains("nope") && loaded["bad-hours"].Error!.Contains("6.30"));

        // System mode vs clock mode and setting override.
        var system = Theme(mode: "system");
        var clock = Theme();
        check("System mode follows Windows app theme with no dusk/timer; settings override the theme's mode",
            At(system, 23, 0, appsLight: true) == DaylightLook.Day && At(system, 12, 0, appsLight: false) == DaylightLook.Night
            && At(system, 18, 0, appsLight: true) == DaylightLook.Day && Next(system, 12, 0) is null
            && At(clock, 12, 0, appsLight: false) == DaylightLook.Day
            && At(clock, 12, 0, appsLight: false, setting: "system") == DaylightLook.Night && Next(clock, 12, 0, "system") is null
            && At(system, 12, 0, appsLight: false, setting: "07:00-19:00") == DaylightLook.Day && At(system, 20, 0, appsLight: false, setting: "07:00-19:00") == DaylightLook.Night
            && PanelThemes.DaylightModeOf(system, "") == DaylightMode.System && PanelThemes.DaylightModeOf(clock, "") == DaylightMode.Clock);

        // Clock mode transitions: default dusk, no-dusk, midnight crossings, brief day, setting hours override and DST wall clock.
        var noDusk = Theme(dusk: 90, withDusk: false);
        check("Clock mode transitions through day, dusk and night on schedule, and skips dusk when absent",
            At(clock, 17, 29) == DaylightLook.Day && At(clock, 17, 30) == DaylightLook.Dusk
            && At(clock, 18, 29) == DaylightLook.Dusk && At(clock, 18, 30) == DaylightLook.Night && At(clock, 6, 29) == DaylightLook.Night && At(clock, 6, 30) == DaylightLook.Day
            && Next(clock, 12, 0) == day0.AddHours(17.5) && Next(clock, 17, 45) == day0.AddHours(18.5) && Next(clock, 19, 0) == day0.AddDays(1).AddHours(6.5)
            && At(noDusk, 17, 45) == DaylightLook.Day && Next(noDusk, 12, 0) == day0.AddHours(18.5)
            && At(clock, 19, 45, setting: "07:00-20:00") == DaylightLook.Dusk && Next(clock, 12, 0, "07:00-20:00") == day0.AddHours(19));

        var shift = Theme(day: "20:00", night: "02:00", dusk: 180);
        var late = Theme(day: "10:00", night: "00:30");
        var brief = Theme(day: "18:00", night: "18:30", dusk: 60);
        var spring = new DateTime(2026, 3, 8, 1, 59, 0);
        check("Past-midnight days/dusks, dusk longer than the day, and DST wall clock resolve accurately",
            At(shift, 22, 59) == DaylightLook.Day && At(shift, 23, 0) == DaylightLook.Dusk && At(shift, 1, 59, addDays: 1) == DaylightLook.Dusk && At(shift, 2, 0, addDays: 1) == DaylightLook.Night
            && Next(shift, 21, 0) == day0.AddHours(23)
            && At(late, 23, 29) == DaylightLook.Day && At(late, 23, 45) == DaylightLook.Dusk && At(late, 0, 15) == DaylightLook.Dusk && At(late, 0, 30) == DaylightLook.Night
            && Next(late, 23, 45) == day0.AddDays(1).AddMinutes(30)
            && At(brief, 18, 0) == DaylightLook.Dusk && At(brief, 17, 59) == DaylightLook.Night && PanelThemes.DuskLength(brief) == TimeSpan.FromMinutes(30)
            && PanelThemes.LookAt(clock, spring, true) == DaylightLook.Night && PanelThemes.LookAt(clock, spring.Date.AddHours(17).AddMinutes(30), true) == DaylightLook.Dusk);

        // Dusk palette resolution, contrast enforcement and fallback without dusk look.
        var dim = new PanelThemeFile
        {
            Base = "dark",
            Night = new PanelThemeFile { Colors = new() { ["surface"] = "#101418" } },
            Dusk = new PanelThemeFile { Colors = new() { ["surface"] = "#2A1A2E", ["textPrimary"] = "#5A4A5E" } }
        };
        var dusk = PanelThemes.Build("dim", dim, DaylightLook.Dusk);
        var dayLook = PanelThemes.Build("dim", dim);
        check("Dusk look layers over day look with contrast enforcement, and absent dusk resolves to day look",
            dusk.Look == DaylightLook.Dusk && !dusk.IsNight && dusk.Surface == ThemeColor.Parse("#2A1A2E")
            && dayLook.Look == DaylightLook.Day && dayLook.Surface == PanelThemes.Build("dark", new PanelThemeFile { Base = "dark" }).Surface
            && dusk["textPrimary"].MinimumContrast(dusk.SurfaceStops) >= PanelThemes.StrongTextContrast - .001 && dusk.Adjustments.Any(a => a.Key == "textPrimary")
            && PanelThemes.Build("plain", Theme(withDusk: false), DaylightLook.Dusk) is { Look: DaylightLook.Day } plain && plain.Surface == ThemeColor.Black);

        // Template copying preserves or omits dusk/mode cleanly.
        var source = Theme(mode: "system", dusk: 90);
        var copied = PanelThemes.Parse(PanelThemes.FillTemplate("copy", PanelThemes.Build("source", source), "dark", source));
        var plainCopy = PanelThemes.Parse(PanelThemes.FillTemplate("copy", PanelThemes.Build("source", Theme(withDusk: false)), "dark", Theme(withDusk: false)));
        check("FillTemplate preserves daylight mode and dusk look when present and omits them when absent",
            copied.Daylight is { Mode: "system", Day: "06:30", Night: "18:30", DuskMinutes: 90 } && copied.Dusk?.Colors?["surface"] == "#2A1A2E"
            && PanelThemes.Build("copy", copied, DaylightLook.Dusk).Surface == PanelThemes.Build("source", source, DaylightLook.Dusk).Surface
            && plainCopy.Daylight is { Mode: "", DuskMinutes: null } && plainCopy.Dusk is null && plainCopy.Night is not null);

        // Hours fallback, ThemeDaylight normalization and save/load persistence.
        var holidayFile = PanelThemes.BuiltIn(PanelThemes.IslandHoliday)!.File;
        var zeroDay = new PanelThemeFile { Night = new PanelThemeFile(), Daylight = new PanelThemeDaylight { Day = "05:00", Night = "05:00" } };
        var settings = new DeckSettings { ThemeDaylight = "SYSTEM" }; settings.Normalize();
        var again = System.Text.Json.JsonSerializer.Deserialize<DeckSettings>(System.Text.Json.JsonSerializer.Serialize(settings))!; again.Normalize();
        check("Daylight hours fall back cleanly from invalid/zero-length values and ThemeDaylight normalizes and persists",
            new[] { "", "nonsense", "25:00-07:00", "07:00-07:00", "7:00-19:61" }.All(bad => PanelThemes.DaylightHours(holidayFile, bad) == (new TimeSpan(6, 30, 0), new TimeSpan(18, 30, 0)))
            && PanelThemes.DaylightHours(holidayFile, "7:00-19:30") == (new TimeSpan(7, 0, 0), new TimeSpan(19, 30, 0))
            && PanelThemes.DaylightHours(zeroDay) == (PanelThemes.DefaultDay, PanelThemes.DefaultNight)
            && PanelThemes.NormalizeDaylightSetting("System") == "system" && PanelThemes.NormalizeDaylightSetting(" 7:00-19:30") == "07:00-19:30"
            && PanelThemes.NormalizeDaylightSetting("auto") == "" && PanelThemes.NormalizeDaylightSetting(null) == ""
            && settings.ThemeDaylight == "system" && again.ThemeDaylight == "system"
            && new DeckSettings().ThemeDaylight == "" && System.Text.Json.JsonSerializer.Deserialize<DeckSettings>("{}")!.ThemeDaylight == "");
    }
}
