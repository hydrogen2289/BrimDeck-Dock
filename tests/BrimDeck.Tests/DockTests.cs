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
        check("The cell and icon follow the thickness",
            DockMetrics.Cell(48) == 36 && DockMetrics.Icon(36) == 23 && DockMetrics.FitThickness(500) == DockMetrics.ThicknessMax
            && DockMetrics.FitThickness(double.NaN) == DockMetrics.ThicknessDefault);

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
    }
}
