namespace BrimDeck.Core;

// The dock: a second, coexisting strip of pinned and running applications along the bottom of the primary display.
// It never replaces the Windows taskbar: Explorer's taskbar, tray and work area are left exactly as they are, and
// the dock simply floats over the desktop (or over the taskbar) like the notch does at the top. The behaviour is
// reimplemented here and in DockWindow/DockWindows; the shape language is BrimDeck's own (the notch, flipped to the
// bottom edge, or a floating island pill).
//
// Everything in this file is platform-neutral: the native layer describes windows and pinned applications as plain
// records, and this file decides what the dock shows and in which order, so the rules can be tested without Windows.

// The dock's outline. Notch hangs flush from the bottom edge with shoulders, as the collapsed notch hangs from the
// top; Island is a floating pill with a gap below it. Saved as numbers, so new members go at the end.
public enum DockShape { Notch, Island }

// When the dock tucks itself away to a thin strip at the bottom edge, to be revealed by pushing the pointer into
// that strip. Maximized tucks only while the foreground window is maximized (the case where the dock would cover
// the window's own bottom edge); Always tucks whenever the pointer leaves. Saved as numbers; append only.
public enum DockAutoHide { Off, Maximized, Always }

// The dock's fixed measures, in DIPs. They follow PixelPerch's own (src/taskbar/bar.rs and layout.rs): the buttons and
// icons keep their size whatever thickness is chosen; the thickness only makes the strip taller and the air around
// them larger, as it does in PixelPerch.
public static class DockMetrics
{
    public const double ThicknessDefault = 48, ThicknessMin = 32, ThicknessMax = 72;
    // The island's distance from the bottom edge; the notch has none, it is flush.
    public const double IslandGap = 8;
    public const double CornerRadius = 14, ShoulderRadius = 10;
    // Clear room at each end of the row, inside the surface.
    public const double EndPadding = 6;
    // One button: Start, Search and each application cell are 36 DIP wide (PixelPerch's BUTTON_W), and the app icon
    // inside is 20 DIP (ICON), the search glyph 19 DIP (SEARCH_ICON).
    public const double ButtonWidth = 36;
    public const double DividerWidth = 13;
    public const double IconSize = 20, SearchIconSize = 19;
    // The tail after the divider: the tray and the speaker/network/quick-settings buttons are 30 DIP wide with 15 DIP
    // glyphs (TRAY_W, MIC_ICON); the language is 48 DIP, the battery 62 (16 DIP icon and its percentage), the clock
    // 74, the network's speed readout 46 beside its button, and the show-desktop strip 22 at the very end.
    public const double TailWidth = 30, LangWidth = 48, BatteryWidth = 62, ClockWidth = 74, SpeedWidth = 46, DesktopWidth = 22;
    public const double StatusIconSize = 15, TrayIconSize = 16, BatteryIconSize = 16;
    // Text: the clock's two lines, the language's two lines and the battery's percentage are 12 DIP (TEXT_SIZE, on a
    // 16 DIP line, LINE_H); the speed readout's two lines are 11 DIP (SPEED_TEXT); the badge's count is 9 DIP.
    public const double ClockTextSize = 12, LineHeight = 16, SpeedTextSize = 11, BadgeTextSize = 9, BadgeHeight = 13;
    // The Start button: four 7.25 DIP panes with a 1.5 DIP gap in a 16 DIP square (LOGO, LOGO_GAP), rounded 1.5 DIP.
    public const double LogoSize = 16, LogoGap = 1.5, LogoRadius = 1.5;
    // The square behind an icon (HIGHLIGHT, HIGHLIGHT_RADIUS): 28 DIP with 7 DIP corners; a two-line part (the clock
    // and the language) may use 2 * LINE_H + 2 = 34 DIP.
    public const double HighlightSize = 28, HighlightRadius = 7, TwoLineHighlight = 34;
    // The running indicator under an icon: a short 6 DIP pill, longer (16 DIP) and in the accent colour for the
    // foreground app; 3 DIP thick.
    public const double IndicatorWidth = 6, IndicatorForegroundWidth = 16, IndicatorHeight = 3;
    // The frame around the badge's count (its red) and the glass's least solidity: PixelPerch never lets the dock's
    // glass go below 20% solid (its OPACITY_MIN), so at full transparency it still reads as a tinted panel.
    public const double MinimumGlass = 0.2;
    // How much the icon under the pointer grows, and over how many cells the growth falls away (DockModel.Magnify).
    // The dock's glass also swells upward by LensSwell while an icon is grown (PixelPerch lens.rs SWELL), and an app
    // being launched flashes its highlight in the accent at FlashAlpha (bar.rs FLASH_ALPHA).
    public const double MagnifyPeak = 0.35, MagnifyReachCells = 2;
    public const double LensSwell = 10.0;
    public const int FlashAlpha = 0x60;
    // The strip a tucked dock leaves at the edge, and how long the pointer must push into it to reveal the dock.
    public const double TuckedStrip = 2;
    public const int RevealPushMilliseconds = 120;
    public const int MaximumPinned = 64;

    // The button width and icon size no longer follow the thickness (kept as the shape the rest of the code and the
    // tests call them through).
    public static double Cell(double thickness) => ButtonWidth;
    public static double Icon(double cell) => IconSize;
    public static double FitThickness(double thickness) =>
        double.IsFinite(thickness) ? Math.Clamp(Math.Round(thickness), ThicknessMin, ThicknessMax) : ThicknessDefault;

    // The dock surface's opacity for the transparency setting (0 opaque .. 100 most see-through): 1 - p, never below
    // PixelPerch's 20% solid. 50 gives the 50% dark glass of PixelPerch's default theme (tint #1C1C1E at 0x80).
    public static double GlassOpacity(int transparency) =>
        Math.Clamp(1 - Math.Clamp(transparency, 0, 100) / 100.0, MinimumGlass, 1);

    // How far above the cell's bottom the running pill sits: midway between the cell's edge and the icon's highlight,
    // as PixelPerch's pill_rect puts it. The highlight is the 28 DIP square, narrowed on a narrow cell and squashed
    // on a thin dock.
    public static double PillInset(double thickness, double cellWidth)
    {
        double highlight = Math.Min(HighlightSize, Math.Min(Math.Max(0, cellWidth - 4), Math.Max(0, thickness - 8)));
        return ((thickness - highlight) / 2 - IndicatorHeight) / 2;
    }

    // The battery's glyph (Segoe Fluent Icons): ten steps from empty to full (E850..E85A, E83F for full), a bolt
    // beside the steps while charging (E85A.., E83E at nine tenths, EA93 full), as PixelPerch picks it.
    public static char BatteryGlyph(int percent, bool charging)
    {
        int tenth = (int)Math.Min(10, Math.Round(Math.Clamp(percent, 0, 100) / 10.0, MidpointRounding.AwayFromZero));
        if (charging) return tenth == 10 ? '\uEA93' : tenth == 9 ? '\uE83E' : (char)(0xE85A + tenth);
        return tenth == 10 ? '\uE83F' : (char)(0xE850 + tenth);
    }
}

// One pinned application as the native layer resolved it. Target is what settings keep and what launching uses: an
// executable's path, a shortcut (.lnk) path, or "shell:AppsFolder\<AppUserModelID>" for a packaged application.
// ExePath and AppId are what the target resolved to (a shortcut's own target, the id stored in it), either of which
// may be empty when resolution failed; they are how a running window is recognised as this pinned application.
// Name is the display name; empty lets the caller fall back to a running window's process name.
public sealed record DockPinnedApp(string Target, string ExePath = "", string AppId = "", string Name = "");

// One top-level window the dock may show, as the native layer found it, in Z-order (most recently used first).
// AppId is the AppUserModelID Windows groups the window by (the window's own, else its process's), "" when unknown;
// ExePath is the process's executable, "" when it could not be read.
public sealed record DockWindowInfo(nint Handle, string Title, string ProcessName, string ExePath, string AppId,
    bool IsForeground, bool IsMinimized);

// One cell of the dock: a pinned application (running or not), or a running application that is not pinned.
// Windows are the application's windows in Z-order; an application with none is a pinned one that is not running.
public sealed record DockItem(string Key, string Target, string Name, string ExePath, string AppId, bool IsPinned,
    IReadOnlyList<DockWindowInfo> Windows)
{
    public bool IsRunning => Windows.Count > 0;
    public bool IsForeground => Windows.Any(window => window.IsForeground);
}

public static class DockModel
{
    public const string AppsFolderPrefix = @"shell:AppsFolder\";

    // The pinned targets as settings keep them: trimmed, non-empty, each once (the first spelling wins), at most
    // DockMetrics.MaximumPinned. A target too long to be a path or an id is dropped rather than kept broken.
    public static List<string> NormalizePinned(IEnumerable<string>? targets) =>
        [.. (targets ?? []).Select(target => (target ?? "").Trim())
            .Where(target => target.Length is > 0 and <= 1024)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(DockMetrics.MaximumPinned)];

    // What pinning a running application stores: its executable when one is known (it launches and draws its icon
    // directly), otherwise its AppUserModelID through the shell's applications folder. "" when neither is known,
    // which is an application that cannot be pinned.
    public static string PinTargetFor(DockItem item) =>
        item.ExePath.Length > 0 ? item.ExePath
        : item.AppId.Length > 0 ? AppsFolderPrefix + item.AppId
        : "";

    // The dock's cells: the pinned applications first, in their saved order, each with its running windows; then
    // the running applications that are not pinned, grouped as Windows groups them. previousKeys is the order the
    // unpinned cells had last time: a running application keeps its place while it runs instead of jumping to the
    // front whenever it is activated (the enumeration is in Z-order, which changes on every activation), and one
    // that just appeared joins at the end.
    public static IReadOnlyList<DockItem> Build(IReadOnlyList<DockPinnedApp> pinned, IReadOnlyList<DockWindowInfo> windows,
        IReadOnlyList<string>? previousKeys = null)
    {
        // Running windows grouped by application, groups and windows each in first-seen (Z) order.
        var groups = new List<(string Key, List<DockWindowInfo> Windows)>();
        var byKey = new Dictionary<string, List<DockWindowInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var window in windows)
        {
            string key = GroupKey(window);
            if (!byKey.TryGetValue(key, out var group)) { group = []; byKey[key] = group; groups.Add((key, group)); }
            group.Add(window);
        }

        var items = new List<DockItem>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pinned)
        {
            // A pinned application may claim more than one group: its windows can carry different ids (a packaged
            // frame and its content process), and the shortcut's executable matches one while its id matches another.
            var own = new List<DockWindowInfo>();
            var seen = new HashSet<nint>();
            string exePath = pin.ExePath, appId = pin.AppId;
            foreach (var (key, group) in groups)
            {
                if (claimed.Contains(key) || !group.Any(window => Matches(pin, window))) continue;
                claimed.Add(key);
                foreach (var window in group) if (seen.Add(window.Handle)) own.Add(window);
            }
            if (exePath.Length == 0) exePath = own.FirstOrDefault(window => window.ExePath.Length > 0)?.ExePath ?? "";
            if (appId.Length == 0) appId = own.FirstOrDefault(window => window.AppId.Length > 0)?.AppId ?? "";
            string name = pin.Name.Length > 0 ? pin.Name : own.FirstOrDefault()?.ProcessName ?? "";
            items.Add(new DockItem("pin:" + pin.Target.ToLowerInvariant(), pin.Target, name, exePath, appId, true, own));
        }

        var rest = groups.Where(group => !claimed.Contains(group.Key)).ToList();
        if (previousKeys is { Count: > 0 })
        {
            var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < previousKeys.Count; i++) place.TryAdd(previousKeys[i], i);
            // OrderBy is stable, so applications with no previous place keep their Z-order after the placed ones.
            rest = [.. rest.OrderBy(group => place.TryGetValue("run:" + group.Key, out var at) ? at : int.MaxValue)];
        }
        foreach (var (key, group) in rest)
        {
            var first = group[0];
            items.Add(new DockItem("run:" + key, "", first.ProcessName,
                group.FirstOrDefault(window => window.ExePath.Length > 0)?.ExePath ?? "",
                group.FirstOrDefault(window => window.AppId.Length > 0)?.AppId ?? "", false, group));
        }
        return items;
    }

    // How Windows groups a window: by its AppUserModelID when it has one, else by its executable, else by process
    // name. The prefix keeps an id and a path that happen to read alike from grouping together.
    private static string GroupKey(DockWindowInfo window) =>
        window.AppId.Length > 0 ? "id:" + window.AppId.ToLowerInvariant()
        : window.ExePath.Length > 0 ? "exe:" + window.ExePath.ToLowerInvariant()
        : "name:" + window.ProcessName.ToLowerInvariant();

    // Whether a running window is the pinned application: the same AppUserModelID, or the same executable. A
    // target that is itself an executable path or an applications-folder id matches even when the native layer
    // could not resolve the pin further (a shortcut whose target is gone still names its application by its id).
    private static bool Matches(DockPinnedApp pin, DockWindowInfo window)
    {
        if (window.AppId.Length > 0)
        {
            if (pin.AppId.Length > 0 && string.Equals(pin.AppId, window.AppId, StringComparison.OrdinalIgnoreCase)) return true;
            if (pin.Target.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pin.Target[AppsFolderPrefix.Length..], window.AppId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (window.ExePath.Length == 0) return false;
        if (pin.ExePath.Length > 0 && string.Equals(pin.ExePath, window.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
        return pin.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(pin.Target, window.ExePath, StringComparison.OrdinalIgnoreCase);
    }

    // The icon scale for a cell whose centre is distanceCells cells from the pointer: the peak under the pointer,
    // falling away as the square of a cosine to nothing at MagnifyReachCells cells. Cells do not spread; icons
    // grow in place, so the row never moves under the pointer.
    public static double Magnify(double distanceCells)
    {
        double distance = Math.Abs(distanceCells);
        if (!double.IsFinite(distance) || distance >= DockMetrics.MagnifyReachCells) return 1;
        double falloff = Math.Cos(Math.PI / 2 * distance / DockMetrics.MagnifyReachCells);
        return 1 + DockMetrics.MagnifyPeak * falloff * falloff;
    }

    // The surface's width for cells of the given widths, with the end padding at both ends. Separators between
    // groups are cells of their own width, so the caller lists them too.
    public static double Width(IEnumerable<double> cellWidths) =>
        2 * DockMetrics.EndPadding + cellWidths.Sum(width => Math.Max(0, width));

    // The pinned list with the entry at from moved to to (a drag reorder), clamped to the list. The list itself
    // is left alone; an unchanged order comes back as a copy of it.
    public static List<string> Reorder(IReadOnlyList<string> pinned, int from, int to)
    {
        var next = pinned.ToList();
        if (from < 0 || from >= next.Count) return next;
        to = Math.Clamp(to, 0, next.Count - 1);
        if (from == to) return next;
        string moved = next[from];
        next.RemoveAt(from);
        next.Insert(to, moved);
        return next;
    }
}
