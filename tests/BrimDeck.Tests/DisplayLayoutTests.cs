using BrimDeck.Core;

internal static class DisplayLayoutTests
{
    internal static void Run(Action<string, bool> check)
    {
        (string, bool)[] three = [("left", false), ("main", true), ("below", false)];
        var primary = DisplayLayout.Arrange(DisplayPlacement.Primary, ["left", "below"], three);
        var one = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["below"], three);
        var two = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["below", "left"], three);
        var withPrimary = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["below", "main"], three);
        var all = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["left", "main", "below"], three);
        check("Primary placement uses the primary monitor; chosen placement selects primary if included or first in display order",
            primary.Main == "main" && primary.Others.Count == 0
            && one.Main == "below" && one.Others.Count == 0
            && two.Main == "left" && two.Others.SequenceEqual(["below"])
            && withPrimary.Main == "main" && withPrimary.Others.SequenceEqual(["below"])
            && all.Main == "main" && all.Others.SequenceEqual(["left", "below"]));

        var partly = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["gone", "below"], three);
        var missing = DisplayLayout.Arrange(DisplayPlacement.Chosen, ["gone"], three);
        check("Disconnected monitors are skipped, falling back to primary or first monitor, and empty monitors yield empty main",
            partly.Main == "below" && partly.Others.Count == 0
            && missing.Main == "main" && missing.Others.Count == 0
            && DisplayLayout.Arrange(DisplayPlacement.Primary, [], [("a", false), ("b", false)]).Main == "a"
            && DisplayLayout.Arrange(DisplayPlacement.Chosen, ["a"], []).Main == "");

        var blank = new DeckSettings { Display = DisplayPlacement.Chosen, DisplayMonitors = [new("  ", "x")] }; blank.Normalize();
        var unknown = new DeckSettings { Display = (DisplayPlacement)9 }; unknown.Normalize();
        var settings = new DeckSettings { Display = DisplayPlacement.Chosen, DisplayMonitors = [new(@"\\?\DISPLAY#DEL1", "DELL G2724D"), new(@"\\?\DISPLAY#DEL1", "again"), new(@"\\?\DISPLAY#HKC2", "G27M2")] };
        settings.Normalize();
        var copy = settings.Copy(); copy.DisplayMonitors.Clear();
        check("Display settings normalize empty/unknown placement, deduplicate chosen monitors and isolate copies",
            blank.Display == DisplayPlacement.Primary && blank.DisplayMonitors.Count == 0
            && unknown.Display == DisplayPlacement.Primary
            && settings.Display == DisplayPlacement.Chosen && settings.DisplayMonitors.Count == 2 && settings.DisplayMonitors[0].Name == "DELL G2724D");

        var store = new SettingsStore(Path.Combine(Path.GetTempPath(), "BrimDeck-Display-" + Guid.NewGuid().ToString("N")), "1.0.4");
        try
        {
            store.Save(settings);
            var loaded = store.Load();
            check("Chosen monitors survive saving and loading", loaded.Display == DisplayPlacement.Chosen && loaded.DisplayMonitors.SequenceEqual(settings.DisplayMonitors));
        }
        finally { Directory.Delete(store.DirectoryPath, true); }

        // Display power state watcher (merged from DisplayWatchTests, regression 7b5b0b2f).
        var watch = new DisplayWatch();
        check("DisplayWatch tracks off, unchanged and dimmed power reports",
            watch.Report(4, 0) && watch.Off && !watch.Report(4, 0) && watch.Off && watch.Report(4, 2) && !watch.Off);
        watch.Report(4, 0);
        check("DisplayWatch ignores short reports and turns back on when user activity is seen",
            !watch.Report(2, 1) && watch.Off && watch.Seen() && !watch.Off && !watch.Seen());
        var locked = new DisplayWatch();
        check("DisplayWatch counts a locked session as unseen with the display on, and an unlock ends it",
            !locked.Unseen && locked.Lock(true) && locked.Unseen && !locked.Off && !locked.Lock(true)
            && locked.Lock(false) && !locked.Unseen);
        locked.Lock(true); locked.Report(4, 0);
        check("DisplayWatch stays unseen until both the display is on and the session unlocked",
            locked.Unseen && locked.Seen() && locked.Unseen && locked.Lock(false) && !locked.Unseen
            && locked.Report(4, 0) && locked.Unseen && locked.Report(4, 1) && !locked.Unseen);
    }
}
