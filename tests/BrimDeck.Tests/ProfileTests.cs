using System.Text.Json;
using System.Text.Json.Nodes;
using BrimDeck.Core;

internal static class ProfileTests
{
    private static DeckSettings Concat(DeckSettings settings, string name, out Guid id)
    {
        var copy = settings.Copy();
        var profile = Profiles.Duplicate(copy, copy.CurrentProfile, name);
        copy.Profiles.Add(profile); copy.Normalize(); id = profile.Id;
        return copy;
    }

    internal static void Run(Action<string, bool> check)
    {
        // Regression: missing or unreadable settings must still start with one current profile so Profiles.Keep does not throw.
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck-Profiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            bool firstStartOk = true;
            foreach (var broken in new[] { false, true })
            {
                var firstStore = new SettingsStore(folder);
                if (broken) { Directory.CreateDirectory(folder); File.WriteAllText(firstStore.FilePath, "{ not json"); }
                var first = firstStore.Load();
                bool keptValues;
                try { Profiles.Keep(first); keptValues = true; } catch (ArgumentOutOfRangeException) { keptValues = false; }
                firstStartOk &= firstStore.IsFirstStart && first.Profiles.Count == 1 && first.Profiles[0].Id == first.CurrentProfile && keptValues && first.Profiles[0].Values is not null;
            }
            check("Missing or unreadable settings start with one current profile and Profiles.Keep succeeds", firstStartOk);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        var settings = new DeckSettings();
        settings.Normalize();
        var values = Profiles.Values(settings);
        check("Default settings create Profile 1 holding panel-scoped keys and excluding shared keys",
            settings.Profiles.Count == 1 && settings.Profiles[0].Id == settings.CurrentProfile && settings.Profiles[0].Values is not null
            && settings.Profiles[0].Name == Loc.T("配置 1", "Profile 1") && Profiles.NextName(settings) == Loc.T("配置 2", "Profile 2")
            && values.ContainsKey(nameof(DeckSettings.Style)) && values.ContainsKey(nameof(DeckSettings.PanelTheme)) && values.ContainsKey(nameof(DeckSettings.UsagePage))
            && !values.ContainsKey(nameof(DeckSettings.Language)) && !values.ContainsKey(nameof(DeckSettings.Apps)) && !values.ContainsKey(nameof(DeckSettings.Profiles))
            && !values.ContainsKey(nameof(DeckSettings.DisplayMonitors)) && !values.ContainsKey(nameof(DeckSettings.HideHotkey)) && !values.ContainsKey(nameof(DeckSettings.KugouFullControl)));

        // Duplicate, For, Switch, switch-back, per-theme app colors, Store non-current, in-use Keep, and Blank.
        var original = settings.CurrentProfile;
        var focus = Profiles.Duplicate(settings, original, "专注");
        focus.Values![nameof(DeckSettings.Style)] = (int)CompactStyle.Capsule;
        focus.Values[nameof(DeckSettings.PanelTheme)] = PanelThemes.Light;
        focus.Values[nameof(DeckSettings.UsagePage)] = false;
        settings.Profiles.Add(focus);
        settings.Language = Loc.Chinese;
        var claude = settings.Apps[0];
        claude.ThemeColor = "#112233";
        settings.Normalize();
        var shown = Profiles.For(settings, focus.Id);
        check("Duplicate and Profiles.For show another profile's settings while sharing global settings, and return self for current",
            settings.Profiles.Count == 2 && settings.Profiles[1].Name == "专注"
            && shown.Style == CompactStyle.Capsule && !shown.UsagePage && shown.PanelTheme == PanelThemes.Light
            && shown.Language == Loc.Chinese && shown.Apps.Count == settings.Apps.Count
            && ReferenceEquals(Profiles.For(settings, original), settings));

        var switched = Profiles.Switch(settings, focus.Id);
        switched.Entry(claude.InstanceId)!.ThemeColor = "#445566";
        var back = Profiles.Switch(switched, original);
        check("Switching applies target profile without mutating source, preserves per-theme app colors and restores on switch-back",
            switched.CurrentProfile == focus.Id && switched.Style == CompactStyle.Capsule && !switched.UsagePage && switched.Language == Loc.Chinese
            && settings.CurrentProfile == original && settings.Style == CompactStyle.Notch
            && Profiles.Find(switched, original)!.Values![nameof(DeckSettings.Style)]!.GetValue<int>() == (int)CompactStyle.Notch
            && switched.ThemeChoices[PanelThemes.Dark].Apps[claude.InstanceId.ToString("N")].Theme == "#112233"
            && back.CurrentProfile == original && back.Style == CompactStyle.Notch && back.UsagePage && back.PanelTheme == PanelThemes.Dark
            && back.Entry(claude.InstanceId)!.ThemeColor == "#112233"
            && back.ThemeChoices[PanelThemes.Light].Apps[claude.InstanceId.ToString("N")].Theme == "#445566"
            && Profiles.For(back, focus.Id).Entry(claude.InstanceId)!.ThemeColor == "#445566");

        var edited = Profiles.For(back, focus.Id);
        edited.ClockSeconds = true; edited.Language = Loc.English; edited.Entry(claude.InstanceId)!.ThemeColor = "#778899";
        var stored = Profiles.Store(back, focus.Id, edited);
        var working = Profiles.Switch(back, original);
        working.ClockSeconds = !working.ClockSeconds;
        var returned = Profiles.Switch(Profiles.Switch(working, focus.Id), original);
        var kept = working.Copy(); Profiles.Keep(kept);
        var blank = working.Copy(); var fresh = Profiles.Blank("空白"); blank.Profiles.Add(fresh); blank.Normalize();
        var blankShown = Profiles.Switch(blank, fresh.Id);
        check("Profiles.Store updates non-current profiles and shared keys, in-use edits survive switches, and Blank starts with defaults",
            Profiles.For(stored, focus.Id).ClockSeconds && !stored.ClockSeconds && stored.Language == Loc.English && stored.CurrentProfile == original
            && stored.Entry(claude.InstanceId)!.ThemeColor == "#112233" && stored.ThemeChoices[PanelThemes.Light].Apps[claude.InstanceId.ToString("N")].Theme == "#778899"
            && returned.ClockSeconds == working.ClockSeconds
            && Profiles.Find(kept, original)!.Values![nameof(DeckSettings.ClockSeconds)]!.GetValue<bool>() == working.ClockSeconds
            && Profiles.For(Profiles.Switch(Concat(working, "副本", out var copyId), copyId), copyId).ClockSeconds == working.ClockSeconds
            && blankShown.ClockSeconds == new DeckSettings().ClockSeconds && blankShown.Style == new DeckSettings().Style && blankShown.Language == working.Language);

        // Normalization of names, ReturnProfile, rules and dangling profile references.
        var messy = new DeckSettings
        {
            Profiles = [new DeckProfile { Name = "  专注  " }, new DeckProfile { Name = "专注" }, new DeckProfile { Name = new string('x', 80) }],
            ProfileRules = [new ProfileRule { Name = "focus.exe", Profile = Guid.NewGuid(), Displays = [new ProfileRuleDisplay { Id = "a", Profile = Guid.NewGuid() }] }, new ProfileRule { Name = " " }],
            Display = DisplayPlacement.Chosen, DisplayMonitors = [new ChosenDisplay("a", "A") { Profile = Guid.NewGuid() }]
        };
        messy.CurrentProfile = messy.Profiles[1].Id; messy.ReturnProfile = messy.Profiles[1].Id;
        messy.Normalize();
        var unnamed = new DeckSettings { Profiles = [new DeckProfile { Name = Loc.T("配置 1", "Profile 1") }, new DeckProfile(), new DeckProfile()] };
        unnamed.Normalize();
        check("Normalization trims/deduplicates/caps/numbers profile names, drops self-ReturnProfile, empty rules and missing refs",
            messy.Profiles[0].Name == "专注" && messy.Profiles[1].Name == "专注 2" && messy.Profiles[2].Name.Length == Profiles.MaximumName
            && messy.Profiles[1].Values is not null && messy.ReturnProfile is null
            && messy.ProfileRules.Count == 1 && messy.ProfileRules[0].Name == "focus"
            && messy.ProfileRules[0].Profile is null && messy.ProfileRules[0].Displays[0].Profile is null && messy.DisplayMonitors[0].Profile is null
            && unnamed.Profiles.Select(p => p.Name).SequenceEqual([Loc.T("配置 1", "Profile 1"), Loc.T("配置 2", "Profile 2"), Loc.T("配置 3", "Profile 3")]));

        // Rule matching & DisplayLayout.Arrange with profile/rule overrides.
        var running = new ProfileRule { Name = "focus", Trigger = ProfileTrigger.Running };
        var front = new ProfileRule { Name = "editor", Path = @"C:\Tools\editor.exe", Trigger = ProfileTrigger.Foreground };
        var off = new ProfileRule { Name = "other", Enabled = false };
        bool Runs(string file) => file.Equals("focus.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("other.exe", StringComparison.OrdinalIgnoreCase);
        check("Profile rules match by order, running process or foreground path, ignore disabled rules and extract RunName",
            Profiles.Holding([off, running, front], Runs, null, null) == running
            && Profiles.Holding([front, running], Runs, "editor", @"C:\Tools\editor.exe") == front
            && Profiles.Holding([front], _ => false, "renamed", @"c:/tools/EDITOR.exe") == front
            && Profiles.Holding([off], Runs, "other", null) is null
            && Profiles.Holding([front], file => file == "editor.exe", null, null) is null
            && Profiles.RunName(new ProfileRule { Path = @"D:\Games\Hero.exe" }) == "Hero");

        (string, bool)[] three = [("left", false), ("main", true), ("right", false)];
        var focusId = Guid.NewGuid();
        var chosen = new List<ChosenDisplay> { new("main", "M"), new("right", "R") { Profile = focusId } };
        var basePlan = DisplayLayout.Arrange(DisplayPlacement.Chosen, chosen, null, three);
        var hideMainPlan = DisplayLayout.Arrange(DisplayPlacement.Chosen, chosen, new ProfileRule { Name = "focus", Displays = [new ProfileRuleDisplay { Id = "main", Hidden = true }, new ProfileRuleDisplay { Id = "left", Profile = focusId }] }, three);
        var extraPlan = DisplayLayout.Arrange(DisplayPlacement.Primary, [], new ProfileRule { Name = "focus", Displays = [new ProfileRuleDisplay { Id = "right", Profile = focusId }] }, three);
        var hideAllPlan = DisplayLayout.Arrange(DisplayPlacement.Primary, [], new ProfileRule { Name = "focus", Displays = [new ProfileRuleDisplay { Id = "main", Hidden = true }] }, three);
        var gonePlan = DisplayLayout.Arrange(DisplayPlacement.Primary, [], new ProfileRule { Name = "x", Displays = [new ProfileRuleDisplay { Id = "gone", Hidden = true }] }, three);
        check("DisplayLayout applies per-display profiles and rule show/hide overrides, keeping hidden primary when all hidden",
            basePlan.Main == "main" && basePlan.Others.SequenceEqual(["right"]) && basePlan.ProfileOf("main") is null && basePlan.ProfileOf("right") == focusId
            && hideMainPlan.Main == "left" && hideMainPlan.Others.SequenceEqual(["right"]) && hideMainPlan.ProfileOf("left") == focusId && !hideMainPlan.Hidden
            && extraPlan.Main == "main" && extraPlan.Others.SequenceEqual(["right"]) && extraPlan.ProfileOf("right") == focusId
            && hideAllPlan.Main == "main" && hideAllPlan.Others.Count == 0 && hideAllPlan.Hidden
            && gonePlan.Main == "main" && !gonePlan.Hidden);

        // Save/load persistence and copy isolation.
        var store = new SettingsStore(Path.Combine(Path.GetTempPath(), "BrimDeck-Profiles-" + Guid.NewGuid().ToString("N")), "1.3.1");
        try
        {
            var saved = Profiles.Switch(back, focus.Id);
            saved.ReturnProfile = original;
            saved.ProfileRules = [new ProfileRule { Name = "focus", Profile = original, Displays = [new ProfileRuleDisplay { Id = "x", Hidden = true }] }];
            saved.Display = DisplayPlacement.Chosen; saved.DisplayMonitors = [new ChosenDisplay("x", "X") { Profile = original }];
            store.Save(saved);
            var loaded = store.Load();
            var copy = loaded.Copy(); copy.Profiles[0].Values?.Clear(); copy.ProfileRules.Clear();
            check("Profiles, rules and display assignments survive save/load and stay isolated in copies",
                loaded.Profiles.Count == 2 && loaded.CurrentProfile == focus.Id && loaded.ReturnProfile == original
                && Profiles.For(loaded, original).Style == CompactStyle.Notch && loaded.Style == CompactStyle.Capsule
                && loaded.ProfileRules.Count == 1 && loaded.ProfileRules[0].Profile == original && loaded.ProfileRules[0].Displays[0].Hidden
                && loaded.DisplayMonitors[0].Profile == original && Profiles.Find(loaded, original)!.Values!.Count > 0);
        }
        finally { Directory.Delete(store.DirectoryPath, true); }

        // Backward/forward schema & upgrade migration compatibility across profiles.
        var old = SettingsMigrations.Read("""{"AppVersion":"1.3.0","Style":1,"Language":"zh-CN"}""", new Version(1, 3, 1), out _);
        var chosenBefore = SettingsMigrations.Read("""
            {"AppVersion":"1.3.0","Style":1,"Display":1,"DisplayMonitors":[{"Id":"left","Name":"L"},{"Id":"main","Name":"M"}],"Maximized":2,"Language":"zh-CN"}
            """, new Version(1, 3, 1), out _);
        var chosenPlan = DisplayLayout.Arrange(chosenBefore.Display, chosenBefore.DisplayMonitors, null, [("left", false), ("main", true), ("right", false)]);
        var plain = JsonSerializer.Deserialize<PlainSettings>(JsonSerializer.Serialize(Profiles.Switch(back, focus.Id)))!;
        check("Pre-profile files migrate into a default profile preserving chosen displays, and older readers read current profile settings",
            old.Profiles.Count == 1 && old.CurrentProfile == old.Profiles[0].Id && old.Style == CompactStyle.Capsule
            && chosenPlan.Main == "main" && chosenPlan.Others.SequenceEqual(["left"]) && chosenPlan.ProfileOf("left") is null && chosenBefore.Maximized == WindowBehavior.Hide
            && plain.Style == (int)CompactStyle.Capsule && plain.Language == back.Language);

        var partial = new DeckSettings { ClockSeconds = true };
        partial.Profiles = [new DeckProfile { Id = partial.CurrentProfile = Guid.NewGuid() }, new DeckProfile { Name = "旧", Values = new JsonObject { [nameof(DeckSettings.Style)] = (int)CompactStyle.Line } }];
        partial.Normalize();
        var upgraded = SettingsMigrations.Read("""
            {"AppVersion":"1.2.2","NotchMusic":true,"CurrentProfile":"11111111-1111-1111-1111-111111111111",
             "Profiles":[{"Id":"11111111-1111-1111-1111-111111111111","Name":""},{"Id":"22222222-2222-2222-2222-222222222222","Name":"旧","Values":{"NotchMusic":false,"MusicCoverColor":false}}]}
            """, new Version(1, 3, 1), out _);
        var oldProfileId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var oldProfile = Profiles.For(upgraded, oldProfileId);
        check("Missing profile keys fall back to defaults and migration steps run on every profile",
            !Profiles.For(partial, partial.Profiles[1].Id).ClockSeconds && Profiles.For(partial, partial.Profiles[1].Id).Style == CompactStyle.Line
            && !Profiles.Switch(partial, partial.Profiles[1].Id).ClockSeconds
            && upgraded.NotchEqualizer && !oldProfile.NotchEqualizer && oldProfile.EqualizerColor == ClockColor.White
            && !Profiles.Find(upgraded, oldProfileId)!.Values!.ContainsKey("MusicCoverColor"));

        // Rule-driven ClickThrough lifecycle and user override preservation.
        var throughRule = new ProfileRule { Name = "Game", ClickThrough = true };
        var keepRule = new ProfileRule { Name = "Editor" };
        var savedRule = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(new DeckSettings { ProfileRules = [throughRule] }))!;
        savedRule.Normalize();
        var throughOff = new DeckSettings();
        var during = Profiles.RuleClickThrough(throughOff, null, throughRule);
        var after = Profiles.RuleClickThrough(during!, null, null);
        var userThrough = during!.Copy(); userThrough.ClickThroughByRule = false;
        var throughSwitch = Profiles.Switch(back, focus.Id);
        var both = Profiles.RuleClickThrough(back, throughSwitch, throughRule);
        check("Rule ClickThrough persists, toggles on/off with matching rules and profile switches, and respects user-enabled ClickThrough",
            savedRule.ProfileRules is [{ ClickThrough: true }] && throughRule.Copy().ClickThrough && !keepRule.Copy().ClickThrough
            && !Profiles.IsProfileKey(nameof(DeckSettings.ClickThroughByRule)) && !Profiles.IsProfileKey(nameof(DeckSettings.ClickThrough))
            && during is { ClickThrough: true, ClickThroughByRule: true } && !throughOff.ClickThrough
            && after is { ClickThrough: false, ClickThroughByRule: false }
            && Profiles.RuleClickThrough(during!, null, keepRule) is { ClickThrough: false }
            && Profiles.RuleClickThrough(throughOff, null, keepRule) is null
            && Profiles.RuleClickThrough(new DeckSettings { ClickThrough = true }, null, throughRule) is null
            && Profiles.RuleClickThrough(userThrough, null, null) is null
            && ReferenceEquals(both, throughSwitch) && both!.ClickThrough && both.CurrentProfile == focus.Id);
    }
}

internal sealed class PlainSettings
{
    public int Style { get; set; }
    public string Language { get; set; } = "";
}
