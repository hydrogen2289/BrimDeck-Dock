using System.Text.Json;
using System.Text.Json.Nodes;
using NodeValue = System.Text.Json.Nodes.JsonValue;

namespace BrimDeck.Core;

// settings.json records AppVersion, the version of the BrimDeck that last saved it. Each step is labelled with the
// application version that introduced a format change and converts files saved by earlier versions. Read runs, in
// order, every step newer than the file's version and not newer than the running application; files without
// AppVersion count as 0.0.0.
// Reading stays tolerant: missing members take their defaults and unknown members are ignored, so a release that only
// adds settings needs no step. Add a step when a setting is renamed, split, merged or changes meaning, label it with the
// version the branch builds (its newest releases/<version>.md), and test it with a file in the earlier format. Release
// notes files are added by the maintainer, not for a step; the pull request check refuses a step with any other label.
public static class SettingsMigrations
{
    private static readonly (Version Version, Action<JsonObject> Apply)[] Steps =
    [
        (new Version(0, 1, 0), To0_1_0),
        (new Version(1, 2, 3), To1_2_3),
        (new Version(1, 3, 0), To1_3_0),
    ];

    // Upgrades the settings object in place and reads it. A file saved by a newer version runs no step.
    public static DeckSettings Read(JsonObject root, Version running, out Version saved)
    {
        saved = VersionOf(root);
        // Every profile other than the current one keeps its settings in the same form (DeckProfile.Values), so each step changes
        // them as it changes the ordinary settings. A step must therefore accept an object that holds only some of the members.
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>()
            .Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>().ToList();
        foreach (var (version, apply) in Steps)
            if (version > saved && version <= running) { apply(root); foreach (var values in profiles) apply(values); }
        MemoryModeFromSwitch(root);
        DateFromTwoLineClock(root);
        NoticeSwitchesPerProfile(root);
        NoticesWithoutIslandSwitch(root);
        AgentNoticeRules(root);
        WeatherWithoutPerCity(root);
        WeatherDefaultSize(root);
        DriveBoxes(root);
        DriveFigures(root);
        SurfaceTransparencyApart(root);
        var settings = root.Deserialize<DeckSettings>() ?? new();
        settings.Normalize();
        return settings;
    }

    public static DeckSettings Read(string json, Version running, out Version saved) => Read(Parse(json), running, out saved);

    public static DeckSettings Read(string json) => Read(json, ApplicationVersion.Parse(ApplicationVersion.Current), out _);

    public static JsonObject Parse(string json) => JsonNode.Parse(json) as JsonObject ?? throw new JsonException("Settings must be a JSON object.");

    public static Version VersionOf(JsonObject settings) =>
        ApplicationVersion.Parse(settings["AppVersion"] is NodeValue value && value.TryGetValue(out string? text) ? text : null);

    // 0.1.0: the conversions that earlier builds made implicitly while reading.
    private static void To0_1_0(JsonObject root)
    {
        // One pair of switches used to apply to both the notch and the capsule.
        Split(root, "CompactSummary", "NotchSummary", "CapsuleSummary");
        Split(root, "CompactMusic", "NotchMusic", "CapsuleMusic");
        // Earlier builds were Chinese only. Language now defaults to English, so a file without it keeps Chinese.
        if (!root.ContainsKey("Language")) root["Language"] = Loc.Chinese;
        // Four on/off switches preceded the ordered application list; their order matches ProviderCatalog.BuiltIns.
        string[] switches = ["Claude", "Codex", "Antigravity", "Cursor"];
        if (root["Apps"] is not JsonArray && switches.Any(root.ContainsKey))
            root["Apps"] = new JsonArray(ProviderCatalog.BuiltIns.Select((id, i) =>
                JsonSerializer.SerializeToNode(new AppEntry { QuotaSource = id, UsageSource = id, Enabled = Flag(root, switches[i]) })).ToArray());
        foreach (var name in switches) root.Remove(name);
        if (root["Apps"] is not JsonArray apps) return;
        foreach (var app in apps.OfType<JsonObject>())
        {
            // A row once had a single source, saved as Id.
            if (app["Id"] is { } id && !app.ContainsKey("QuotaSource")) app["QuotaSource"] = id.DeepClone();
            app.Remove("Id");
            // Statistics sources 8 and 9 were a short-lived split of Claude.
            if (app["UsageSource"] is NodeValue usage && usage.TryGetValue(out int source) && source is 8 or 9)
                app["UsageSource"] = (int)ProviderId.Claude;
        }
    }

    // 1.2.3: the equalizer has its own switch. It showed with the music, so it starts as the music's switch was. Its color was
    // the cover's or the theme's (MusicCoverColor); it is now chosen as the clock's is.
    private static void To1_2_3(JsonObject root)
    {
        foreach (var style in new[] { "Notch", "Capsule" })
            if (!root.ContainsKey(style + "Equalizer")) root[style + "Equalizer"] = Flag(root, style + "Music");
        if (!root.ContainsKey("EqualizerColor")) root["EqualizerColor"] = (int)(Flag(root, "MusicCoverColor") ? ClockColor.Cover : ClockColor.White);
        root.Remove("MusicCoverColor");
    }

    // 1.3.0: a device is no longer only on or off but shows in the collapsed row and on the page each, in an order and under a
    // name of the user's (DeviceChoices). A device switched off was off in both. The collapsed row's battery reading (256 among the
    // system readings) is a part of the row of its own (NotchDevices, CapsuleDevices), on where the readings showed it. Getting low
    // was ten points above low; it has its own threshold.
    private static void To1_3_0(JsonObject root)
    {
        if (root["CompactReadings"] is JsonArray readings)
        {
            var battery = readings.OfType<JsonObject>().FirstOrDefault(reading => reading["Item"] is NodeValue item && item.TryGetValue(out int number) && number == 256);
            bool shown = battery is not null && (battery["Visible"] is not NodeValue visible || !visible.TryGetValue(out bool on) || on);
            if (shown)
                foreach (var style in new[] { "Notch", "Capsule" })
                    if (!root.ContainsKey(style + "Devices")) root[style + "Devices"] = root[style + "Monitor"] is NodeValue monitor && monitor.TryGetValue(out bool showing) && showing;
            if (battery is not null) readings.Remove(battery);
        }
        if (!root.ContainsKey("DeviceWarningPercent") && root["DeviceLowPercent"] is NodeValue low && low.TryGetValue(out int percent)) root["DeviceWarningPercent"] = percent + 10;
        if (root["HiddenDevices"] is JsonArray hidden && !root.ContainsKey("DeviceChoices"))
            root["DeviceChoices"] = new JsonArray([.. hidden.OfType<JsonObject>().Select(device => (JsonNode)new JsonObject
            {
                ["Key"] = device["Key"]?.DeepClone(), ["Name"] = device["Name"]?.DeepClone(), ["Collapsed"] = false, ["Expanded"] = false
            })]);
        root.Remove("HiddenDevices");
        OrdinaryPanelRules(root);
    }

    // 1.3.0: the window rules apply to a panel that is not kept above other windows too; before, it was always left covered.
    // Such a panel keeps that: its three global rules are set to keep the style, which leaves it covered.
    private static void OrdinaryPanelRules(JsonObject root)
    {
        if (root["AlwaysOnTop"] is not NodeValue above || !above.TryGetValue(out bool on) || on) return;
        foreach (var name in new[] { "Maximized", "Borderless", "Exclusive" }) root[name] = (int)WindowBehavior.Normal;
    }

    // 1.3.0: "free memory when idle" (TrimMemoryWhenIdle) became one of three modes (MemoryMode). Switched on, it did what the
    // saver mode does; switched off, the file takes the balanced mode. Not a step: the switch changed during the 1.3.0 prereleases,
    // whose files count as 1.3.0 and would skip a 1.3.0 step. It runs on any file that has the switch and no mode, which only a
    // version before the change writes (later versions write both).
    private static void MemoryModeFromSwitch(JsonObject root)
    {
        if (root.ContainsKey("MemoryMode") || root["TrimMemoryWhenIdle"] is not NodeValue trim || !trim.TryGetValue(out bool on)) return;
        root["MemoryMode"] = (int)(on ? MemoryMode.Saver : MemoryMode.Balanced);
    }

    // The two-line clock style (1), the time over the date and weekday, became the minimal style with the date below the time
    // (DeckSettings.ClockDate). Not a step: it changed after 1.3.3 was released, while the builds still count as 1.3.3. It runs on any
    // file, profile or theme choice whose clock style is 1, a number no later version writes.
    private static void DateFromTwoLineClock(JsonObject root)
    {
        static bool TwoLine(JsonObject values) => values["ClockStyle"] is NodeValue style && style.TryGetValue(out int number) && number == 1;
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (TwoLine(values))
            {
                values["ClockStyle"] = (int)ClockStyle.Minimal; values["ClockDate"] = true; values["ClockDatePosition"] = (int)ClockDatePosition.Below;
                values["ClockDateFormat"] = (int)ClockDateFormat.MonthDaySlash; values["ClockWeekday"] = (int)ClockWeekday.After;
            }
            if (values["ThemeChoices"] is JsonObject choices)
                foreach (var choice in choices.Select(pair => pair.Value).OfType<JsonObject>().Where(TwoLine)) choice["ClockStyle"] = (int)ClockStyle.Minimal;
        }
    }

    // The notice switches became each profile's own, independent of each other (NoticeIsland, NoticesPage). Before, one
    // switch every profile shared (NoticesEnabled) received notices, "在岛上提示" (NoticeIsland, on by default) was shared as well,
    // and the expanded page (NoticesPage, on by default) was a profile's; each read as on only while notices were received. Every
    // profile starts with the switches as they read, so each screen shows what it showed. The screens a notice showed on
    // (NoticeScreen) are now the profiles' switches. Not a step: it changed after 1.3.3 was released, while the builds still count
    // as 1.3.3. It runs on any file that has NoticesEnabled, which later versions no longer write.
    // The notice rules of the sources a coding agent's hook sends under ("cli:" and the tool's name, AgentHarnesses.Arguments).
    // Those tools are set on the "AI 编程工具" page and the "应用" page no longer lists them, so a rule kept from before would act
    // where it cannot be seen. Not a step, for the reason NoticeSwitchesPerProfile gives; nothing writes such a rule any more.
    private static void AgentNoticeRules(JsonObject root)
    {
        if (root[nameof(DeckSettings.NoticeApps)] is not JsonArray rules) return;
        var keys = Agents.AgentHarnesses.All.Select(harness => Notices.NoticeKeys.Cli(null, harness.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var rule in rules.OfType<JsonObject>().Where(rule => rule["Key"] is NodeValue key && key.TryGetValue(out string? text) && keys.Contains(text!)).ToList())
            rules.Remove(rule);
    }

    private static void NoticeSwitchesPerProfile(JsonObject root)
    {
        if (root["NoticesEnabled"] is not NodeValue enabled) return;
        bool received = enabled.TryGetValue(out bool on) && on;
        bool island = received && Flag(root, "NoticeIsland");
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            values["NoticeIsland"] = island;
            values["NoticesPage"] = received && Flag(values, "NoticesPage");
        }
        root.Remove("NoticesEnabled"); root.Remove("NoticeScreen");
    }

    // "提示新通知" (NoticeIsland) is gone: a profile's notices page switch (NoticesPage) now decides whether its screens show
    // notices at all. A profile that showed notices on its island keeps receiving them, so its switch is turned on. Not a step: it
    // changed after 1.4.1 was released, while the builds still count as 1.4.1. It runs on any file or profile that has the old
    // member, which nothing writes any more.
    private static void NoticesWithoutIslandSwitch(JsonObject root)
    {
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (!values.ContainsKey("NoticeIsland")) continue;
            if (Flag(values, "NoticeIsland")) values[nameof(DeckSettings.NoticesPage)] = true;
            values.Remove("NoticeIsland");
        }
    }

    // The weather settings of the first weather page (1.4.0 development builds): a source per city (CitySources) and alert switches
    // per city (MutedWarningCities) became one source (WeatherSettings.Source) and one switch for warnings (Warnings). One source
    // chosen for every place stays chosen; different ones go back to automatic. Warnings stay on unless they were off for the
    // current location; a city with no source of its own was on automatic, so one source counts as chosen only when every saved
    // city names it. Not a step: the builds that wrote these count as 1.4.0, which a 1.4.0 step skips. It runs on any file or
    // profile whose weather settings have either old member.
    private static void WeatherWithoutPerCity(JsonObject root)
    {
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (values[nameof(DeckSettings.Weather)] is not JsonObject weather || !weather.ContainsKey("CitySources") && !weather.ContainsKey("MutedWarningCities")) continue;
            if (weather["CitySources"] is JsonObject sources)
            {
                var ids = sources.Select(pair => pair.Value is NodeValue value && value.TryGetValue(out string? id) ? id : null).ToList();
                var chosen = ids.Where(id => id is "hefeng" or "openmeteo").Distinct().ToList();
                int cities = (values[nameof(DeckSettings.WeatherCities)] as JsonArray)?.Count ?? 0;
                bool every = ids.Count(id => id is "hefeng" or "openmeteo") >= cities;
                if (!weather.ContainsKey(nameof(WeatherSettings.Source))) weather[nameof(WeatherSettings.Source)] = chosen.Count == 1 && every ? chosen[0] : WeatherSettings.AutoSource;
            }
            if (weather["MutedWarningCities"] is JsonArray muted && !weather.ContainsKey(nameof(WeatherSettings.Warnings)))
                weather[nameof(WeatherSettings.Warnings)] = !muted.Any(key => key is NodeValue value && value.TryGetValue(out string? text) && text == "auto");
            foreach (var old in new[] { "CitySources", "MutedWarningCities", "Chips", "LifestyleIndices", "HeFengDailyLimit", "HeFengMonthlyLimit", "CompactGlyph", "CompactTemperature" })
                weather.Remove(old);
        }
    }

    // The weather page's earlier default sizes, 660 x 360 and then 760 x 330, take the present one (760 x 350), in the ordinary
    // settings and in every profile; a size the user chose stays. Once only: the file then carries WeatherLayout, which the builds
    // with the earlier defaults did not write. Not a step, for the reason WeatherWithoutPerCity gives.
    private static void WeatherDefaultSize(JsonObject root)
    {
        if (root.ContainsKey(nameof(DeckSettings.WeatherLayout))) return;
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (values[nameof(DeckSettings.WeatherWidth)] is not NodeValue width || !width.TryGetValue(out double w)
                || values[nameof(DeckSettings.WeatherHeight)] is not NodeValue height || !height.TryGetValue(out double h)) continue;
            if (w == 660 && h == 360 || w == 760 && h == 330) { values[nameof(DeckSettings.WeatherWidth)] = 760.0; values[nameof(DeckSettings.WeatherHeight)] = 350.0; }
        }
        root[nameof(DeckSettings.WeatherLayout)] = 2;
    }

    // The collapsed row's drives became a box per letter whose outline traces the space in use or the drive's busy share (DriveGauge),
    // followed by the drive's rates and, if chosen, that share as a figure. Their figures were the rates (Speed), the busy share
    // (Activity), the space in use (Usage) and the temperature; they start again from the defaults, boxes tracing the space and the
    // rates, with the temperature kept when it was chosen. The drives always showed their figures, whatever their figure switch said,
    // so it is switched on. Not a step, for the
    // reason WeatherWithoutPerCity gives: it runs on any drives' entry without a Gauge, which every later version writes.
    private static void DriveBoxes(JsonObject root)
    {
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (values[nameof(DeckSettings.CompactReadings)] is not JsonArray readings) continue;
            foreach (var drives in readings.OfType<JsonObject>())
            {
                if (drives[nameof(CompactReading.Item)] is not NodeValue item || !item.TryGetValue(out int number) || number != (int)CompactMonitorItems.Storage
                    || drives.ContainsKey(nameof(CompactReading.Gauge))) continue;
                bool heat = drives[nameof(CompactReading.Figures)] is JsonArray figures
                    && figures.Any(figure => figure is NodeValue value && value.TryGetValue(out string? name) && string.Equals(name, CompactFigures.Temperature, StringComparison.OrdinalIgnoreCase));
                drives.Remove(nameof(CompactReading.Figures));
                if (heat) drives[nameof(CompactReading.Figures)] = new JsonArray(CompactFigures.Speed, CompactFigures.Temperature);
                drives[nameof(CompactReading.Gauge)] = (int)DriveGauge.Space;
                drives[nameof(CompactReading.ShowValue)] = true;
            }
        }
    }

    // The drives' figure "Usage" was the share their boxes traced: the space in use, or with the boxes tracing the busy share (Gauge 1),
    // that share. The space and the busy share became figures of their own (CompactFigures.Space, Activity), chosen whatever the boxes
    // trace, so "Usage" becomes the one it meant. Not a step, for the reason DriveBoxes gives; the drives never write "Usage" again.
    private static void DriveFigures(JsonObject root)
    {
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
        {
            if (values[nameof(DeckSettings.CompactReadings)] is not JsonArray readings) continue;
            foreach (var drives in readings.OfType<JsonObject>())
            {
                if (drives[nameof(CompactReading.Item)] is not NodeValue item || !item.TryGetValue(out int number) || number != (int)CompactMonitorItems.Storage
                    || drives[nameof(CompactReading.Figures)] is not JsonArray figures) continue;
                bool busy = drives[nameof(CompactReading.Gauge)] is NodeValue gauge && gauge.TryGetValue(out int traced) && traced == (int)DriveGauge.Activity;
                for (int i = 0; i < figures.Count; i++)
                    if (figures[i] is NodeValue value && value.TryGetValue(out string? name) && string.Equals(name, CompactFigures.Usage, StringComparison.OrdinalIgnoreCase))
                        figures[i] = busy ? CompactFigures.Activity : CompactFigures.Space;
            }
        }
    }

    // One transparency for the surface, collapsed and expanded (SurfaceTransparency), became one for each form, beside the rim's and
    // the content's (DeckSettings.CompactSurfaceTransparency and the others), which start opaque as the rim and the content were.
    // Not a step: it changed while the builds count as 1.4.1. It runs on any file or profile that still has the old member, which
    // no later version writes.
    private static void SurfaceTransparencyApart(JsonObject root)
    {
        var profiles = (root[nameof(DeckSettings.Profiles)] as JsonArray ?? []).OfType<JsonObject>().Select(profile => profile[nameof(DeckProfile.Values)]).OfType<JsonObject>();
        foreach (var values in profiles.Prepend(root))
            Split(values, "SurfaceTransparency", nameof(DeckSettings.CompactSurfaceTransparency), nameof(DeckSettings.ExpandedSurfaceTransparency));
    }

    private static bool Flag(JsonObject root, string name) => root[name] is not NodeValue value || !value.TryGetValue(out bool flag) || flag;

    private static void Split(JsonObject root, string old, params string[] names)
    {
        if (root[old] is not { } value) return;
        foreach (var name in names)
            if (!root.ContainsKey(name)) root[name] = value.DeepClone();
        root.Remove(old);
    }
}
