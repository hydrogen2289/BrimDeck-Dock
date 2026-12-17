using System.Text.Json;
using BrimDeck.Core;

// The system monitor's pure logic: metrics, folding, ranking, compact/core-matrix fit, page settings, startup guards, and speech.
// The SteadyRanking cases are ported from ftop's tests by Nongfsq (https://github.com/Nongfsq/ftop, MIT License).
static class SystemMonitorTests
{
    public static void Run(Action<string, bool> check)
    {
        Readings(check);
        Metrics(check);
        Folding(check);
        Ranking(check);
        Formatting(check);
        Layouts(check);
        Compact(check);
        CoreMatrixCases(check);
        Pages(check);
        Motion(check);
        Grips(check);
        Colors(check);
        Startup(check);
        Speech(check);
    }

    // A build that does not know a setting (another build of the same version) keeps it when it saves; an older version's
    // unknown settings are left to the migrations. Saving in two steps writes what Save writes.
    public static void Store(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "store-unknown");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "settings.json");
        File.WriteAllText(file, "{ \"AppVersion\": \"1.1.1\", \"PanelTheme\": \"dracula\", \"Width\": 600 }");
        var store = new SettingsStore(folder, "1.1.1");
        var settings = store.Load();
        store.Save(settings);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        check("Settings: a key this build does not know survives a save", saved["PanelTheme"]?.GetValue<string>() == "dracula" && saved["Width"]?.GetValue<double>() == 600);
        File.WriteAllText(file, "{ \"AppVersion\": \"1.0.0\", \"RetiredSetting\": true }");
        store = new SettingsStore(folder, "1.1.1");
        store.Save(store.Load());
        saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        check("Settings: an older version's unknown key is not carried forward", !saved.ContainsKey("RetiredSetting"));
        var text = store.Serialize(new DeckSettings { Width = 700 });
        store.Write(text);
        check("Settings: Serialize then Write saves the settings", File.ReadAllText(file) == text && new SettingsStore(folder, "1.1.1").Load().Width == 700);
    }

    private static void Readings(Action<string, bool> check)
    {
        var unavailable = Reading<double>.Unavailable("no sensor").Map(value => value * 2);
        check("An unavailable reading keeps its reason through conversion", !unavailable.HasValue && unavailable.Reason == "no sensor");
    }

    private static void Metrics(Action<string, bool> check)
    {
        check("Monitor processor usage computes busy share and skips zero or reversed intervals",
            MonitorMetrics.Usage((0, 0, 0), (25, 50, 50)) is { } usage && Math.Abs(usage - .75) < 1e-9
            && MonitorMetrics.Usage((10, 10, 10), (10, 10, 10)) is null
            && MonitorMetrics.Usage((50, 100, 100), (10, 20, 20)) is null);
        check("Monitor rate and process CPU handle valid intervals and skip counter resets",
            MonitorMetrics.Rate(1000, 3000, 2) == 1000 && MonitorMetrics.Rate(3000, 1000, 1) is null
            && MonitorMetrics.Rate(1, 2, 0) is null && MonitorMetrics.CpuPercent(0, 25_000_000, 1) == 250);
        var shares = new ProcessorShares();
        shares.Fill(new Dictionary<(int, int), double> { [(0, 0)] = 10, [(0, 1)] = 20, [(0, 2)] = 30 });
        var gapped = shares.Fill(new Dictionary<(int, int), double> { [(0, 0)] = 40, [(0, 2)] = 50 });
        check("Monitor processor shares retain missing cores from the last reading and keep empty readings empty",
            gapped.Count == 3 && gapped[(0, 0)] == 40 && gapped[(0, 1)] == 20 && gapped[(0, 2)] == 50
            && shares.Fill(new Dictionary<(int, int), double>()).Count == 0);
        check("Monitor memory shares handle zero total and used/free modes",
            new MemorySample(0, 0, 0, 0) is { UsedFraction: 0, CommitFraction: 0, FreeFraction: 0, Free: 0 }
            && new MemorySample(100, 70, 0, 0) is { Free: 30 } free
            && Math.Abs(free.FreeFraction - .3) < 1e-9 && Math.Abs(free.Shown(true) - .3) < 1e-9 && free.Shown(false) == .7);
        StorageRow Filled(double usedGb, DiskActivity? activity = null) =>
            new("C:", activity, [new StorageDrive(0, "", [new StorageVolume("C:", "", 100UL << 30, (ulong)((100 - usedGb) * (1UL << 30)))])], false);
        check("Monitor drive entry derives level from space used (not busy share) and supports used/free display",
            Filled(85).Level == MemoryLevel.Elevated && Filled(95).Level == MemoryLevel.Critical
            && Filled(10, new DiskActivity(.99, 0, 0)).Level == MemoryLevel.Normal && new StorageRow("C:", null, [], false).Level == MemoryLevel.Normal
            && Math.Abs(Filled(30).ShownFraction(false) - .3) < 1e-9 && Math.Abs(Filled(30).ShownFraction(true) - .7) < 1e-9
            && new StorageRow("C:", null, [], false).ShownFraction(true) == 0);
        var core = new CoreSample(0, 0, CoreTier.Performance, 1, .5, 2000d, 4000);
        var cpu = new CpuSample([core, core with { Id = 1, Group = 1, Usage = .1 }, core with { Id = 2, Group = 1, Usage = .3 }], 3000d);
        check("Monitor core frequency fraction and CPU group aggregation handle bounds and empty cores",
            core.FrequencyFraction == .5 && (core with { FrequencyMhz = Reading<double>.Unavailable("x") }).FrequencyFraction is null
            && (core with { MaxFrequencyMhz = 0 }).FrequencyFraction is null && (core with { FrequencyMhz = 9000d }).FrequencyFraction == 1
            && Math.Abs(cpu.Usage - .3) < 1e-9 && cpu.GroupCount == 2 && cpu.Groups.Select(g => g.Count).SequenceEqual([1, 2])
            && new CpuSample([], 0d) is { Usage: 0, GroupCount: 0, Groups.Count: 0 });
        string previousLanguage = Loc.Language;
        try
        {
            var perfThread = new CoreSample(0, 0, CoreTier.Performance, 1, .47, 3410d, 4700, Thread: 2);
            var effCore = new CoreSample(12, 1, CoreTier.Efficiency, 3, .18, Reading<double>.Unavailable("x"), null);
            var logicalCore = new CoreSample(3, 0, CoreTier.Unknown, 4, .25, Reading<double>.Unavailable("x"), null);
            Loc.Use(Loc.English);
            check("The monitor distinguishes a physical core's thread from a logical processor",
                perfThread.Describe().Contains("thread 2", StringComparison.OrdinalIgnoreCase)
                && !effCore.Describe().Contains("thread", StringComparison.OrdinalIgnoreCase)
                && logicalCore.Describe().Contains("4"));
        }
        finally { Loc.Use(previousLanguage); }
    }

    private static void Folding(Action<string, bool> check)
    {
        // Engine 0 is the 3D engine: Chrome's three processes are on it at 4 + 12 + 0, and two of them also on other engines.
        var gpu = new GpuProcessUsage([(1, 0, 4), (2, 0, 12), (2, 1, 3), (3, 0, 40), (4, 0, 1), (5, 2, 2)]);
        ProcessSample[] list =
        [
            new(1, "Chrome", 10, 300, "chrome.exe") { GpuPercent = gpu.Of(1) }, new(2, "Chrome", 30, 100, "CHROME.EXE") { GpuPercent = gpu.Of(2) },
            new(3, "Code", 25, 900, "code.exe") { GpuPercent = gpu.Of(3) }, new(4, "System", 1, 50) { GpuPercent = gpu.Of(4) },
            new(5, "Chrome", 5, 200, "chrome.exe") { GpuPercent = gpu.Of(5) }
        ];
        var byCpu = ProcessSample.Folded(list, ProcessSort.Cpu, gpu);
        // GPU 16 is the 3D engine with Chrome's shares summed; adding each process's busiest engine would give 18.
        check("Monitor folding sums an app's CPU, memory and per-engine GPU, ordering members heaviest first",
            byCpu[0] is { Pid: 2, CpuPercent: 45, MemoryBytes: 600, GpuPercent: 16, Members.Count: 3 }
            && byCpu.Select(p => p.Pid).SequenceEqual([2, 3, 4])
            && byCpu[0].Members.Select(m => m.CpuPercent).SequenceEqual([30d, 10, 5])
            && byCpu[1].Members.Count == 0 && byCpu[2].Id == "pid 4"
            && ProcessSample.Folded([], ProcessSort.Cpu).Count == 0);
        check("Monitor folding leaves a multi-process app's GPU unknown without per-engine usage",
            ProcessSample.Folded(list, ProcessSort.Cpu)[0].GpuPercent is null
            && ProcessSample.Folded(list, ProcessSort.Cpu)[1].GpuPercent == 40);
        var all = ProcessSample.FoldedRanks(list, gpu);
        check("Folding all ranks shares app totals and preserves each sort's representative and member order",
            all.Top[0] is { Pid: 2, CpuPercent: 45, MemoryBytes: 600, GpuPercent: 16 }
            && all.ByMemory.Select(p => p.Pid).SequenceEqual([3, 1, 4]) && all.ByMemory[1] is { Pid: 1, MemoryBytes: 600, GpuPercent: 16 }
            && all.ByGpu.Select(p => p.Pid).SequenceEqual([3, 2, 4]) && all.ByGpu[1] is { Pid: 2, GpuPercent: 16 }
            && all.ByMemory[1].Members.Select(p => p.CpuPercent).SequenceEqual([10d, 5, 30])
            && all.ByGpu[1].Members.Select(p => p.CpuPercent).SequenceEqual([30d, 10, 5]));
        var unreadable = all with { GpuReadable = false };
        check("Monitor process list selects rankings and falls back from GPU sort to CPU when GPU is unreadable",
            all.Ranked(ProcessSort.Memory) == all.ByMemory && all.Ranked(ProcessSort.Gpu) == all.ByGpu
            && all.Shown(ProcessSort.Gpu) == ProcessSort.Gpu
            && unreadable.Shown(ProcessSort.Gpu) == ProcessSort.Cpu && unreadable.Shown(ProcessSort.Memory) == ProcessSort.Memory);
        ProcessSample[] crowded =
        [
            new(1, "a", 60, 1, "app.exe") { GpuPercent = 1 }, new(2, "b", 50, 1, "app.exe") { GpuPercent = 2 },
            new(3, "c", 40, 1, "app.exe") { GpuPercent = 3 }, new(4, "d", 30, 1, "app.exe") { GpuPercent = 4 },
            new(5, "e", 20, 1, "app.exe") { GpuPercent = 5 }, new(6, "f", 10, 1, "app.exe") { GpuPercent = 90 }
        ];
        var gpuCrowd = ProcessSample.Folded(crowded, ProcessSort.Gpu);
        var crowdedList = new ProcessList(ProcessSample.Folded(crowded, ProcessSort.Cpu), ProcessSample.Folded(crowded, ProcessSort.Memory), gpuCrowd);
        var onlyGpu = new ProcessList([], [], [new ProcessSample(9, "Rare", 1, 1, "rare.exe") { GpuPercent = 50 }]);
        check("Monitor process card prefers the current sort's members, falls back to other rankings, and returns null when gone",
            crowdedList.For("app.exe", ProcessSort.Gpu)!.Members.Take(5).Any(m => m.GpuPercent == 90)
            && !crowdedList.For("app.exe", ProcessSort.Cpu)!.Members.Take(5).Any(m => m.GpuPercent == 90)
            && ReferenceEquals(crowdedList.For("app.exe", ProcessSort.Gpu), gpuCrowd[0])
            && onlyGpu.For("rare.exe", ProcessSort.Cpu) is { GpuPercent: 50 }
            && onlyGpu.For("missing", ProcessSort.Gpu) is null);
    }

    private static void Ranking(Action<string, bool> check)
    {
        static IReadOnlyList<(string, double)> E(params (string, double)[] entries) => entries;
        var ranking = SteadyRanking.Cpu();
        bool steady = ranking.Step(E(("a", 20), ("b", 19), ("c", 5)), 0).SequenceEqual(["a", "b", "c"]);
        for (int turn = 0; turn < 20; turn++)
        {
            double first = turn % 2 == 0 ? 18 : 21;
            steady &= ranking.Step(E(("a", first), ("b", 39 - first), ("c", 5)), 1).SequenceEqual(["a", "b", "c"]);
        }
        check("Monitor ranking: close readings do not swap places", steady);

        ranking = SteadyRanking.Cpu();
        ranking.Step(E(("a", 20), ("b", 10), ("c", 5)), 0);
        bool lead = ranking.Step(E(("a", 20), ("b", 10), ("c", 60)), 1).SequenceEqual(["c", "a", "b"]);
        lead &= ranking.Step(E(("a", 20), ("b", 10), ("c", 5)), 1).SequenceEqual(["c", "a", "b"]);
        IReadOnlyList<string> order = [];
        for (int i = 0; i < 20; i++) order = ranking.Step(E(("a", 20), ("b", 10), ("c", 5)), 1);
        check("Monitor ranking: a clear lead takes its place at once and leaves slowly", lead && order.SequenceEqual(["a", "b", "c"]));

        ranking = SteadyRanking.Cpu();
        ranking.Step(E(("a", 20), ("b", 10)), 0);
        bool held = ranking.Step(E(("c", 90), ("b", 80), ("a", 1)), 1, hold: true).SequenceEqual(["a", "b", "c"]);
        held &= ranking.Step(E(("c", 90), ("b", 80)), 1, hold: true).SequenceEqual(["b", "c"]);
        held &= ranking.Step(E(("c", 90), ("b", 40)), 1).SequenceEqual(["c", "b"]);
        check("Monitor ranking: a held ranking keeps its order and puts arrivals last", held);

        ranking = new SteadyRanking(0, 1, 0);
        ranking.Step(E(("a", 30), ("b", 20), ("c", 10), ("d", 0)), 0);
        check("Monitor ranking: two promotions pass the earliest qualifying row in an unsorted prefix",
            ranking.Step(E(("a", 9), ("b", 10), ("c", 12), ("d", 11)), 1).SequenceEqual(["c", "d", "a", "b"]));
    }

    private static void Formatting(Action<string, bool> check)
    {
        check("A missing GPU percentage is distinguishable from zero", MonitorFormat.ProcessGpu(null) != MonitorFormat.ProcessGpu(0));
        check("Network rate formatting promotes units at a rounding boundary", MonitorFormat.Rate(999_600).Unit == "MB/s");
    }

    private static void Layouts(Action<string, bool> check)
    {
        check("Monitor layout: a process list moves below in a narrow window and is never requested when disabled or invalid",
            MonitorLayout.For(580, 160, true).List == ListPlacement.Side && MonitorLayout.For(440, 360, true).List == ListPlacement.Below
            && !MonitorLayout.For(1200, 400, false).Processes && !MonitorLayout.For(double.NaN, -5, true).Processes);
    }

    private static void Compact(Action<string, bool> check)
    {
        // At 125 % and 150 % the row rounds the readings' region down to whole device pixels; the readings ask for their width
        // rounded up, so CPU, memory, GPU, download and upload all stay while a row set too short drops upload first.
        var chosen = CompactMonitorItems.Cpu | CompactMonitorItems.Memory | CompactMonitorItems.Gpu | CompactMonitorItems.Download | CompactMonitorItems.Upload;
        static double Strip(CompactMonitorItems item) => item is CompactMonitorItems.Download or CompactMonitorItems.Upload ? 50 : 43;
        double content = CompactMonitor.Width(chosen, Strip, 10);
        bool snappedFits = content == 269 && CompactMonitor.Fit(chosen, Strip, 10, DevicePixels.Down(269, 1.5)) == (chosen & ~CompactMonitorItems.Upload);
        foreach (double dpi in new[] { 1.25, 1.5 })
        {
            double wanted = DevicePixels.Up(content, dpi);
            snappedFits &= wanted >= content && wanted < content + 1 / dpi + 1e-9 && Math.Abs(wanted * dpi - Math.Round(wanted * dpi)) < 1e-6;
            foreach (var (media, text, clock) in new[] { (false, false, 0d), (true, true, 0d), (true, true, 60d), (false, false, 60d) })
            {
                var row = CompactMusicLayout.Calculate(CompactMusicLayout.NaturalWidth(1, media, 0, text, clock, wanted), 1, media, 0, text, clock, wanted);
                double region = DevicePixels.Down(Math.Max(0, row.MonitorWidth - (row.MonitorAlone ? 0 : 8)), dpi);
                snappedFits &= CompactMonitor.Fit(chosen, Strip, 10, region) == chosen;
            }
            snappedFits &= CompactMonitor.Fit(chosen, Strip, 10, DevicePixels.Down(260, dpi)) == (chosen & ~CompactMonitorItems.Upload);
        }
        check("Compact monitor: snapped widths keep all readings at 125%/150% while short rows still drop upload first", snappedFits);

        check("Compact rates keep their rounded precision when crossing units",
            MonitorFormat.CompactRate(9_996_000) == new MonitorFormat.Quantity("10.0", "M")
            && MonitorFormat.CompactRate(999_600).Unit == "M");

        // Auto-width row rounded up to whole device pixels avoids clipping the last reading at every display scale.
        double[] stripItems = [56, 47, 47, 47, 94, 41];
        const double readingsGap = 6, clockFace = 31.83, partGap = 8;
        bool Roomy(double dpi, bool rounded)
        {
            double asks = stripItems.Sum() + (stripItems.Length - 1) * readingsGap;
            double row = DevicePixels.Down(rounded ? CompactMusicLayout.NaturalWidth(1, true, 0, true, clockFace, DevicePixels.Up(asks, dpi), dpi)
                : CompactMusicLayout.NaturalWidth(1, true, 0, true, clockFace, DevicePixels.Up(asks, dpi)), dpi);
            double pool = row - (20 + 18 + clockFace + 4 * partGap) - CompactMusicLayout.TextSlot;
            var (_, readings) = CompactSpacing.Share([], 0, stripItems, readingsGap, pool);
            return readings.Count == stripItems.Length && readings.Travel == 0;
        }
        check("Compact fit: an auto-width row rounded up to whole device pixels keeps every reading unclipped at 100%-200%",
            new[] { 1, 1.25, 1.5, 1.75, 2 }.All(dpi => Roomy(dpi, rounded: true)) && !Roomy(1, rounded: false));

        var engines = GpuEngines.Order([new("Copy", .1), new("3D", .4), new("Compute_0", .2), new("Compute_1", .5), new("Foo", .3)]);
        check("GPU engines fold and order as Task Manager; memory cache and VRAM shares respect bounds",
            engines.Select(e => e.Kind).SequenceEqual(["3D", "Compute", "Copy", "Foo"]) && engines[1].Usage == .5
            && new MemorySample(100, 60, 0, 0, 30).CachedFraction == .3 && new MemorySample(100, 60, 0, 0, 70).CachedFraction == .4
            && new GpuSample(.5, 2UL) { DedicatedTotal = 8 }.DedicatedFraction == .25 && new GpuSample(.5, 2UL).DedicatedFraction is null);
    }

    private static void CoreMatrixCases(Action<string, bool> check)
    {
        var grid = CoreMatrix.Fit(31, 210, 42, 1.5, preferredColumns: 8);
        check("Core matrix: uneven fit respects requested columns and maps each cell to its core",
            grid.Fits && grid.Columns == 8 && Enumerable.Range(0, 31).All(index =>
            {
                var (x, y) = grid.Origin(index);
                return x >= 0 && y >= 0 && x + grid.Cell <= 210 && y + grid.Cell <= 42
                    && grid.CellAt(x + grid.Cell / 2, y + grid.Cell / 2) == index;
            }) && grid.CellAt(-1, 0) == -1);
        // Regression #439: a narrow, tall tile used to leave most of its area empty.
        var tile = CoreMatrix.Fill(32, 260, 46, 1, preferredColumns: 8);
        check("Core matrix: tile fills height and width with selected columns",
            tile.Fits && tile.Columns == 8 && tile.Width > 250 && tile.Height > 42);
        var overflow = CoreMatrix.Fit(512, 56, 14, 1, minPitch: 2);
        check("Core matrix: crowded strip widens, empty/invalid inputs are safe, and Auto switches on crowded strips",
            !overflow.Fits && overflow.Width > 56 && overflow.Count == 512
            && CoreMatrix.Fit(0, 50, 50, 1) == MatrixGrid.Empty && CoreMatrix.Fit(8, double.NaN, -3, 0).Count == 8
            && !CompactMonitor.UsesMatrix(CoreDisplay.Auto, 8, 1) && CompactMonitor.UsesMatrix(CoreDisplay.Auto, 192, 1.5));
        var old = SettingsMigrations.Read("""{"AppVersion":"0.1.0"}""");
        var loaded = SettingsMigrations.Read("""{"AppVersion":"0.1.0","CoreMatrixColumns":16}""");
        var invalid = SettingsMigrations.Read("""{"AppVersion":"0.1.0","CoreMatrixColumns":65,"CoreDisplay":42}""");
        var saved = new DeckSettings { CoreDisplay = CoreDisplay.Matrix };
        check("Core matrix: settings migrate invalid/older values to Auto, preserve explicit columns in profiles, and round-trip",
            old.CoreDisplay == CoreDisplay.Auto && old.CoreMatrixColumns == 0 && invalid.CoreDisplay == CoreDisplay.Auto
            && invalid.CoreMatrixColumns == 0 && loaded.CoreMatrixColumns == 16
            && Profiles.With(old, Profiles.Values(loaded)).CoreMatrixColumns == 16
            && JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(saved))?.CoreDisplay == CoreDisplay.Matrix);
    }

    private static void Pages(Action<string, bool> check)
    {
        var sized = new DeckSettings();
        DeckPages.SetSize(sized, DeckPage.Music, 700, 300); DeckPages.SetSize(sized, DeckPage.Monitor, 800, 320);
        bool isolated = DeckPages.Size(sized, DeckPage.Music) == (700, 300) && DeckPages.Size(sized, DeckPage.Monitor) == (800, 320);
        DeckPages.SetSize(sized, DeckPage.Music, 5000, 10); DeckPages.SetSize(sized, DeckPage.Usage, 10, 5000);
        check("Pages: drag sizing isolates each page and clamps within limits",
            isolated && DeckPages.Size(sized, DeckPage.Music) == (DeckPages.MaxWidth, DeckPages.MinHeight)
            && DeckPages.Size(sized, DeckPage.Usage) == (DeckPages.Limits(sized, DeckPage.Usage).MinWidth, DeckPages.MaxHeight));

        var settings = new DeckSettings { UsagePage = false };
        bool fallbackFirst = DeckPages.Resolve(settings, DeckPage.Usage) == DeckPage.Music;
        settings.MonitorPage = settings.MusicPage = settings.ClipboardPage = settings.DevicesPage = settings.WeatherPage = settings.NoticesPage = settings.AgendaPage = false;
        check("Pages: hidden pages fall back to first visible page, or Usage when all are hidden",
            fallbackFirst && DeckPages.Resolve(settings, DeckPage.Music) == DeckPage.Usage && DeckPages.Visible(settings).Count == 0);

        var ordered = new DeckSettings { PageOrder = [DeckPage.Devices, DeckPage.Monitor, DeckPage.Usage, DeckPage.Music], ClipboardPage = false, NoticesPage = false, AgendaPage = false };
        bool followsOrder = DeckPages.Visible(ordered).SequenceEqual([DeckPage.Devices, DeckPage.Monitor, DeckPage.Usage, DeckPage.Music, DeckPage.Weather]);
        ordered.MonitorPage = false;
        var odd = JsonSerializer.Deserialize<DeckSettings>("""{"PageOrder":[2,9,2]}""")!;
        var copy = ordered.Copy(); copy.PageOrder = [.. DeckPages.Order];
        var orderRead = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(ordered))!;
        check("Pages: custom PageOrder resolves fallbacks, deduplicates unknown entries, deep-copies and round-trips",
            followsOrder && DeckPages.Resolve(ordered, DeckPage.Monitor) == DeckPage.Devices
            && odd.PageOrder.SequenceEqual([DeckPage.Monitor, DeckPage.Usage, DeckPage.Music, DeckPage.Clipboard, DeckPage.Devices, DeckPage.Weather, DeckPage.Notices, DeckPage.Agenda])
            && ordered.PageOrder[0] == DeckPage.Devices && orderRead.PageOrder.SequenceEqual(ordered.PageOrder));

        var wheelOff = JsonSerializer.Deserialize<DeckSettings>("""{"MouseWheelPages":false}""")!; wheelOff.Normalize();
        var wheelOn = JsonSerializer.Deserialize<DeckSettings>("""{"MouseWheelPages":true}""")!; wheelOn.Normalize();
        check("Pages: legacy MouseWheelPages switch migrates to MouseWheel and is not re-serialized",
            wheelOff.MouseWheel == MouseWheelAction.None && wheelOn.MouseWheel == MouseWheelAction.Pages
            && !JsonSerializer.Serialize(wheelOff).Contains("MouseWheelPages"));
        check("Saved enum numbers stay as before: wheel actions, pages and opening choices",
            (int)MouseWheelAction.None == 0 && (int)MouseWheelAction.Pages == 1 && (int)MouseWheelAction.Volume == 2
            && (int)DeckPage.Usage == 0 && (int)DeckPage.Music == 1 && (int)DeckPage.Monitor == 2
            && (int)DefaultDeckPage.Monitor == 3 && (int)DefaultDeckPage.Hover == 6);

        var sizes = new DeckSettings { Width = 500, Height = 150, MusicWidth = 700, MusicHeight = 180, MonitorWidth = 600, MonitorHeight = 300, ClipboardWidth = 480, ClipboardHeight = 160, AgendaWidth = 640, AgendaHeight = 260, WeatherPage = false };
        bool largestAll = DeckPages.Largest(sizes) == (700, 300);
        sizes.MusicPage = sizes.MonitorPage = sizes.ClipboardPage = sizes.DevicesPage = sizes.NoticesPage = sizes.AgendaPage = sizes.WeatherPage = false;
        check("Pages: Largest considers only visible pages and Opening maps defaults",
            largestAll && DeckPages.Largest(sizes) == (Math.Max(500, sizes.MinimumWidth), 150)
            && DeckPages.Opening(DefaultDeckPage.Monitor) == DeckPage.Monitor && DeckPages.Opening(DefaultDeckPage.Last) is null && DeckPages.Opening(DefaultDeckPage.Hover) is null);

        var saved = new DeckSettings { MonitorWidth = 5000, MonitorHeight = double.NaN, MonitorPalette = (MonitorPalette)42, MonitorSort = (ProcessSort)7, LastPage = (DeckPage)9 };
        saved.Normalize();
        check("Pages: monitor settings normalize out-of-range and invalid values",
            saved is { MonitorWidth: 1200, MonitorPalette: MonitorPalette.Theme, MonitorSort: ProcessSort.Cpu, LastPage: DeckPage.Usage }
            && saved.MonitorHeight == MonitorSizes.Default.Height);
    }

    private static void Motion(Action<string, bool> check)
    {
        const double t0 = 1000;
        var eased = new Eased(0);
        bool instant = !eased.Set(.5, false, t0) && eased.At(t0) == .5;
        eased.Set(1, true, t0);
        double current = eased.At(t0 + .1);
        eased.Set(.2, true, t0 + .1);
        check("Motion: Eased snaps without motion and retargets seamlessly from current value",
            instant && Math.Abs(eased.At(t0 + .1) - current) < 1e-9);

        var spring = new Spring(100) { Target = 200 };
        for (int frame = 0; frame < 1000 && spring.Step(1 / 144.0); frame++) { }
        bool settled = spring.Value == 200 && spring.Velocity == 0;
        spring = new Spring(100) { Target = 200 };
        spring.Step(5);
        check("Motion: Spring settles on target, survives stalled frames, and Resist clamps fixed/overstretched ranges",
            settled && double.IsFinite(spring.Value) && Math.Abs(spring.Value - 200) < 120
            && Spring.Resist(300, 100, 500) == 300 && Spring.Resist(900, 100, 500) < 500 && Spring.Resist(300, 200, 200) == 200);
    }

    private static void Grips(Action<string, bool> check)
    {
        var panel = new DipRect(100, 0, 500, 260);
        ResizeEdges At(double x, double y) => ResizeGrips.Panel(x, y, panel, 36);
        var capsule = new DipRect(1000, 5, 300, 32);
        var line = new DipRect(1250, 4, 56, 4);
        check("Grips: panel edges/corners resize without intercepting header, and collapsed capsule/line grips grab ends only",
            At(610, 120) == ResizeEdges.Right && At(590, 245) == (ResizeEdges.Bottom | ResizeEdges.Right) && At(598, 20) == ResizeEdges.None
            && ResizeGrips.Compact(1310, 20, capsule, false) == ResizeEdges.Right && ResizeGrips.Compact(1150, 20, capsule, false) == ResizeEdges.None
            && ResizeGrips.Compact(1310, 14, line, true) == ResizeEdges.Right);
        check("Grips: the handle above the clock takes the middle of the panel's top edge only",
            At(350, 5) == ResizeEdges.Top && At(380, 0) == ResizeEdges.Top && At(350, 20) == ResizeEdges.None && At(200, 5) == ResizeEdges.None
            && ResizeGrips.PanelStrips(panel, 36).Contains(ResizeGrips.PanelTop(panel)));
    }

    private static void Colors(Action<string, bool> check)
    {
        var palette = MonitorColors.For(MonitorPalette.Sea);
        var flat = MonitorColors.FromTheme("#808080", ["#808081", "#808082"], "#808080", "#808080");
        check("Colors: critical readings use alert color, normal keep their own, and flat themes still yield hex colors",
            palette.Level(MemoryLevel.Critical, palette.Memory) == palette.Critical
            && palette.Level(MemoryLevel.Normal, palette.Memory) == palette.Memory
            && flat.Efficiency.Length == 7 && flat.Gpu.Length == 7);
    }

    // Swallowed startup failures noted once per quiet period, early snapshot without windowed rates, and bounded process name cache.
    private static void Startup(Action<string, bool> check)
    {
        double clock = 0;
        var lines = new List<string>();
        var notes = new FailureNotes(() => clock, lines.Add, 600);
        var error = new InvalidOperationException("boom");
        bool first = notes.Note("battery", error) && lines.Count == 1 && lines[0].StartsWith("battery: System.InvalidOperationException: boom");
        clock = 5;
        bool quiet = !notes.Note("battery", new InvalidOperationException("again")) && notes.Note("battery", new IOException("io")) && notes.Note("storage", error) && lines.Count == 3;
        clock = 700;
        bool afterQuiet = notes.Note("battery", error) && lines.Count == 4;
        check("Failure notes: deduplicates within quiet time, separates kinds/sources, and logs again after quiet time", first && quiet && afterQuiet);

        for (int i = 0; i < 200; i++) notes.Note("flood", "kind " + i, "x");
        double later = 5000;
        var full = new FailureNotes(() => later, lines.Add, 600);
        for (int i = 0; i < 64; i++) full.Note("full", "kind " + i, "x");
        later = 5700;
        int before = lines.Count;
        check("Failure notes: caps tracked kinds and evicts expired entries when full",
            lines.Count(line => line.StartsWith("flood")) <= 64 && full.Note("full", "kind 3", "again") && lines.Count == before + 1);

        var snapshot = new MonitorSnapshot(DateTimeOffset.Now, 4, Reading<CpuSample>.Of(new CpuSample([], Reading<double>.Unavailable("x"))), Reading<MemorySample>.Of(new MemorySample(8, 4, 1, 2, 0)),
            Reading<NetworkSample>.Of(new NetworkSample(1, 1)), Reading<GpuSample>.Unavailable("x"), Reading<ProcessList>.Unavailable("x"))
        { DownHistory = [1, 2], CpuHistory = [.5], PowerHistory = [10], Power = Reading<PowerSample>.Unavailable("x") };
        var early = snapshot.WithoutWindowed("waiting");
        check("Early snapshot: keeps memory while windowed rates and histories wait",
            early.Memory.HasValue && !early.Cpu.HasValue && !early.Network.HasValue && !early.Gpu.HasValue && !early.Processes.HasValue
            && !early.Power.HasValue && early.Cpu.Reason == "waiting" && early.DownHistory.Count == 0 && early.CpuHistory.Count == 0 && early.PowerHistory.Count == 0);

        var cache = Enumerable.Range(0, 300).ToDictionary(i => "app" + i + ".exe", i => i, StringComparer.OrdinalIgnoreCase);
        bool underLimit = NameCache.Trim(cache, ["APP1.EXE"], 300) == 0 && cache.Count == 300;
        int dropped = NameCache.Trim(cache, ["APP1.EXE", "app2.exe"], 256);
        check("Name cache: retains under limit and trims to running apps past limit",
            underLimit && dropped == 298 && cache.Count == 2 && cache.ContainsKey("app1.exe") && cache.ContainsKey("app2.exe"));
    }

    private static void Speech(Action<string, bool> check)
    {
        var usage = MonitorSpeech.GpuBlock(.12, .18, "unavailable", "switch");
        var missing = MonitorSpeech.GpuBlock(null, .5, "counter unavailable", "switch");
        check("GPU accessibility reports usage/memory, distinguishes 0% from missing, and omits stale percentages when missing",
            usage.Contains("12%") && usage.Contains("18%")
            && MonitorSpeech.GpuBlock(0, null, "unavailable", "switch").Contains("0%")
            && missing.Contains("counter unavailable") && !missing.Contains('%'));
    }
}
