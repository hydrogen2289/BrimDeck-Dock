using System.Text.Json;
using BrimDeck.Core;

// The collapsed readings' table: migration from old modes/colors/part orders, presets, widths, level colors, and panel-child safety.
internal static class CompactReadingTests
{
    private const CompactMonitorItems Cpu = CompactMonitorItems.Cpu, Memory = CompactMonitorItems.Memory, Gpu = CompactMonitorItems.Gpu,
        Columns = CompactMonitorItems.Columns, Download = CompactMonitorItems.Download, Upload = CompactMonitorItems.Upload, All = CompactMonitorItems.All;

    internal static void Run(Action<string, bool> check)
    {
        Migration(check);
        Presets(check);
        Layout(check);
        LevelColors(check);
        ReplacedChildren(check);
        Copies(check);
        PartOrder(check);
    }

    private static DeckSettings Read(string json) => SettingsMigrations.Read(json);
    private static DeckSettings Upgraded(string json) => SettingsMigrations.Read(json, new Version(1, 2, 3), out _);
    private static bool Same(IEnumerable<CompactReading> readings, params CompactMonitorItems[] order) => readings.Select(r => r.Item).SequenceEqual(order);

    private static void Migration(Action<string, bool> check)
    {
        var full = Read("""{"AppVersion":"0.1.0","CompactMonitor":0,"CompactMonitorItems":3}""");
        check("Compact readings: old Full shows every usage reading with figures in the default order",
            Same(full.CompactReadings, [.. CompactMonitor.Order]) && full.CompactReadings.All(r => r.Visible == ((All & r.Item) != 0) && r.ShowValue && r.Color is null)
            && full.CompactMonitor == CompactMonitorMode.Custom && full.CompactMonitorItems == All);
        var brief = Read("""{"AppVersion":"0.1.0","CompactMonitor":1,"CompactMonitorItems":63}""");
        check("Compact readings: old Brief shows the three rings without figures",
            CompactMonitor.Visible(brief.CompactReadings) == CompactMonitor.Rings && CompactMonitor.Values(brief.CompactReadings) == CompactMonitorItems.None
            && brief.CompactMonitor == CompactMonitorMode.Brief && brief.CompactMonitorItems == CompactMonitor.Rings);
        var custom = Read("""{"AppVersion":"0.1.0","CompactMonitor":2,"CompactMonitorItems":62}""");
        check("Compact readings: old Custom keeps its readings with figures",
            CompactMonitor.Visible(custom.CompactReadings) == (All & ~Columns) && CompactMonitor.Values(custom.CompactReadings) == CompactMonitor.Rings
            && custom.CompactMonitor == CompactMonitorMode.Custom && custom.CompactMonitorItems == (All & ~Columns) && CompactMonitor.Preset(custom.CompactReadings) is null);
        var empty = Read("""{"AppVersion":"0.1.0","CompactMonitor":2,"CompactMonitorItems":0}""");
        var unknownMode = Read("""{"AppVersion":"0.1.0","CompactMonitor":9}""");
        var defaults = new DeckSettings(); defaults.Normalize();
        check("Compact readings: empty Custom falls back to CPU, unknown mode to old Full, and defaults show All with ring figures",
            CompactMonitor.Visible(empty.CompactReadings) == Cpu && empty.CompactMonitorItems == Cpu
            && CompactMonitor.Visible(unknownMode.CompactReadings) == All
            && CompactMonitor.Visible(defaults.CompactReadings) == All && CompactMonitor.Values(defaults.CompactReadings) == CompactMonitor.Rings
            && Same(defaults.CompactReadings, [.. CompactMonitor.Order]));

        var odd = Read("""{"AppVersion":"0.1.0","CompactMonitor":0,"CompactReadings":[{"Item":65536,"Visible":true},null,{"Item":16,"Visible":true,"ShowValue":false,"Color":"#12ab3c"},{"Item":2,"Visible":false,"Color":"red"},{"Item":16,"Visible":false}]}""");
        check("Compact readings: unknown and repeated readings are dropped, missing ones join hidden",
            Same(odd.CompactReadings, Download, CompactMonitorItems.DownloadTotal, Cpu, Columns, Memory, Gpu, CompactMonitorItems.Storage, Upload, CompactMonitorItems.UploadTotal, CompactMonitorItems.Power, CompactMonitorItems.Charge, CompactMonitorItems.Frames) && odd.CompactReadings[0].Visible && !odd.CompactReadings[1].Visible
            && odd.CompactReadings.Skip(2).All(r => !r.Visible) && odd.CompactMonitorItems == Download && odd.CompactMonitor == CompactMonitorMode.Custom);
        check("Compact readings: an older own color moves into the custom scheme, normalized", odd.MonitorPalette == MonitorPalette.Custom
            && odd.MonitorCustomColors is { Base: MonitorPalette.Theme, Download: "#12AB3C", Cpu: null } && odd.CompactReadings.All(r => !r.HasOwnColors));
        var none = Read("""{"AppVersion":"0.1.0","CompactReadings":[{"Item":2,"Visible":false}]}""");
        var broken = Read("""{"AppVersion":"0.1.0","CompactReadings":null}""");
        check("Compact readings: all-off keeps CPU fallback in old bitmask and null table reads as defaults",
            none.CompactMonitorItems == Cpu && CompactMonitor.Visible(none.CompactReadings) == CompactMonitorItems.None
            && Same(broken.CompactReadings, [.. CompactMonitor.Order]));
    }

    private static void Presets(Action<string, bool> check)
    {
        var readings = CompactMonitor.Normalize([
            new() { Item = Upload, Color = "#112233" }, new() { Item = Gpu }, new() { Item = Columns, Visible = false },
            new() { Item = Cpu, ShowValue = false }, new() { Item = Download }, new() { Item = Memory, Color = "#445566" }]);
        var order = readings.Select(r => r.Item).ToArray();
        bool customInitially = CompactMonitor.Preset(readings) is null
            && CompactMonitor.Preset(CompactMonitor.Readings(CompactMonitorMode.Full, CompactMonitorItems.None)) is null;

        CompactMonitor.Apply(readings, CompactMonitorMode.Brief);
        bool briefOk = readings.Select(r => r.Item).SequenceEqual(order) && readings[0].Color == "#112233" && readings.First(r => r.Item == Memory).Color == "#445566"
            && CompactMonitor.Preset(readings) == CompactMonitorMode.Brief
            && CompactMonitor.Visible(readings) == CompactMonitor.Rings && CompactMonitor.Values(readings) == CompactMonitorItems.None;
        readings.First(r => r.Item == Columns).ShowValue = true;
        bool hiddenIgnored = CompactMonitor.Preset(readings) == CompactMonitorMode.Brief;
        readings.First(r => r.Item == Download).Visible = true;
        bool briefBroken = CompactMonitor.Preset(readings) is null;
        check("Compact readings: Brief preserves order/colors, ignores hidden figures, and breaks on added readings",
            customInitially && briefOk && hiddenIgnored && briefBroken);

        CompactMonitor.Apply(readings, CompactMonitorMode.Full);
        bool fullOk = readings.Select(r => r.Item).SequenceEqual(order) && readings[0].Color == "#112233"
            && CompactMonitor.Preset(readings) == CompactMonitorMode.Full && CompactMonitor.Visible(readings) == (CompactMonitor.Every & ~CompactMonitor.Traffic)
            && CompactMonitor.Values(readings) == CompactMonitor.Rings && readings.Where(r => CompactFigures.Has(r.Item)).All(r => CompactFigures.Of(r).SequenceEqual(r.Item == CompactMonitorItems.Storage
                ? [CompactFigures.Speed] : [CompactFigures.Usage, CompactFigures.Temperature]));
        var before = readings.Select(r => (r.Item, r.Visible, r.ShowValue, r.Color)).ToArray();
        CompactMonitor.Apply(readings, CompactMonitorMode.Custom);
        bool customNoop = readings.Select(r => (r.Item, r.Visible, r.ShowValue, r.Color)).SequenceEqual(before);
        readings.First(r => r.Item == Gpu).ShowValue = false;
        var settings = new DeckSettings { CompactReadings = readings }; settings.Normalize();
        bool savedCustom = CompactMonitor.Preset(readings) is null && settings.CompactMonitor == CompactMonitorMode.Custom;
        CompactMonitor.Apply(settings.CompactReadings, CompactMonitorMode.Full); settings.Normalize();
        check("Compact readings: Full applies all non-traffic readings, Custom is no-op, and Normalize syncs old CompactMonitor key",
            fullOk && customNoop && savedCustom
            && settings.CompactMonitor == CompactMonitorMode.Full && settings.CompactMonitorItems == (CompactMonitor.Every & ~CompactMonitor.Traffic));

        check("Compact readings: only the rings have a figure choice",
            CompactMonitor.HasValueChoice(Cpu) && CompactMonitor.HasValueChoice(Memory) && CompactMonitor.HasValueChoice(Gpu)
            && !CompactMonitor.HasValueChoice(Columns) && !CompactMonitor.HasValueChoice(Download) && !CompactMonitor.HasValueChoice(Upload));
    }

    private static void Layout(Action<string, bool> check)
    {
        // On many-core machines the last columns used to be clipped, especially at fractional DPI.
        bool coresFit = new[] { (8, 1d), (64, 1.25) }.All(pair =>
        {
            var (column, gap, room) = CompactMonitor.CoreColumns(pair.Item1, pair.Item2);
            return column > 0 && gap >= 0 && Math.Abs(pair.Item1 * column + (pair.Item1 - 1) * gap - room) < 1e-9;
        });
        check("Compact readings: core columns fit measured width at 100%/125% and 64 cores request extra space",
            coresFit && CompactMonitor.CoreColumnsFit(32, 1) && !CompactMonitor.CoreColumnsFit(64, 1));

        CompactMonitorItems[] order = [Upload, Gpu, Cpu, Columns, Download, Memory];
        var width = CompactMonitor.Widths(CompactMonitor.Rings, 12, _ => 30, 14, 20, 50);
        var arranged = CompactMonitor.Arrange(order, All & ~Download, width, 10, _ => 1);
        var fitted = CompactMonitor.Fit(All, width, 10, 200);
        check("Compact readings: strip follows table order and arranged width matches measured width regardless of order",
            arranged.Items.Select(i => i.Item).SequenceEqual([Upload, Gpu, Cpu, Columns, Memory])
            && Math.Abs(CompactMonitor.Arrange(order, fitted, width, 10, _ => 1).Total - CompactMonitor.Width(fitted, width, 10)) < 1e-9
            && Math.Abs(CompactMonitor.Arrange(CompactMonitor.Order, fitted, width, 10, _ => 1).Total - CompactMonitor.Width(fitted, width, 10)) < 1e-9);

        var bare = CompactMonitor.Widths(CompactMonitorItems.None, 12, _ => 30, 14, 20, 50);
        var some = CompactMonitor.Widths(Cpu, 12, _ => 30, 14, 20, 50);
        check("Compact readings: hiding figures shrinks width, fits more items, and enables RingsOnly",
            CompactMonitor.Width(All, bare, 10) < CompactMonitor.Width(All, some, 10) && CompactMonitor.Width(All, some, 10) < CompactMonitor.Width(All, width, 10)
            && CompactMonitor.Fit(All, bare, 10, 200) == (All & ~Upload) && CompactMonitor.Fit(All, width, 10, 200) == (Cpu | Memory | Columns | Download)
            && CompactMonitor.RingsOnly(CompactMonitor.Rings, CompactMonitorItems.None) && !CompactMonitor.RingsOnly(CompactMonitor.Rings, Cpu) && !CompactMonitor.RingsOnly(All, CompactMonitorItems.None));
    }

    // Custom colors, reading levels and older saved palettes.
    private static void LevelColors(Action<string, bool> check)
    {
        const MemoryLevel Normal = MemoryLevel.Normal, Elevated = MemoryLevel.Elevated, Critical = MemoryLevel.Critical;
        var warm = MonitorColors.For(MonitorPalette.Warm);
        var custom = new MonitorCustomColors { Base = MonitorPalette.Warm, Memory = "#123456", Upload = "#ABCDEF" };
        var over = custom.Over(warm);
        var strip = new StripColors(over with { Warning = "#111111" });
        var odd = new MonitorCustomColors { Base = MonitorPalette.Custom, Cpu = "12ab3c", Gpu = "red" }; odd.Normalize();
        var unknown = new MonitorCustomColors { Base = (MonitorPalette)42 }; unknown.Normalize();
        check("Custom colors: overrides base, applies custom drawer/strip levels, and normalizes invalid values",
            over.Memory == "#123456" && over.Upload == "#ABCDEF" && over.Performance == warm.Performance && custom.Changed && !new MonitorCustomColors().Changed
            && custom.Over(warm, _ => "#000000") is { Memory: "#000000", Upload: "#000000" } drawn && drawn.Gpu == warm.Gpu
            && strip.Memory(Normal) == "#123456" && strip.Normal(Upload) == "#ABCDEF" && strip.Memory(Elevated) == "#111111" && strip.At(Cpu, Elevated) == "#111111"
            && odd is { Base: MonitorPalette.Theme, Cpu: "#12AB3C", Gpu: null } && unknown.Base == MonitorPalette.Theme);

        var core = new CoreSample(0, 0, CoreTier.Performance, 1, .95, 2000d, 4000);
        var snapshot = new MonitorSnapshot(DateTimeOffset.Now, 2, new CpuSample([core, core with { Id = 1, Usage = .1 }], 3000d), new MemorySample(100, 85, 10, 100),
            new NetworkSample(60_000_000, 1_000), new GpuSample(.5, 0UL), Reading<ProcessList>.Unavailable("test"));
        check("Level of each reading from a snapshot", ReadingLevels.Of(Cpu, snapshot) == Normal && ReadingLevels.Of(Columns, snapshot) == Critical
            && ReadingLevels.Of(Memory, snapshot) == Elevated && ReadingLevels.Of(Gpu, snapshot) == Normal && ReadingLevels.Of(Download, snapshot) == Critical
            && ReadingLevels.Of(Upload, snapshot) == Normal && ReadingLevels.Of(Cpu, null) == Normal && ReadingLevels.Of(Memory, MonitorSnapshot.Empty(2, "test")) == Normal);

        // Migration from pre-custom-scheme files: reading colors move to MonitorCustomColors, level colors to CompactWarning/CriticalColor.
        var read = Read("""{"AppVersion":"0.1.0","MonitorPalette":2,"CompactReadings":[{"Item":4,"Color":"#7fd1c4","WarningColor":"#aabbcc","CriticalColor":"nope"},{"Item":2,"WarningColor":"#112233","CriticalColor":"#445566","ExtraColors":["#000000"]},{"Item":1,"Color":"#ff0000","ExtraColors":["#0000ff","#00ff00"],"Visible":false},{"Item":16,"Color":"#010101"}]}""");
        check("Older colors: reading own colors migrate to custom scheme and level colors to strip level properties",
            read.MonitorPalette == MonitorPalette.Custom
            && read.MonitorCustomColors is { Base: MonitorPalette.Warm, Memory: "#7FD1C4", Cpu: "#FF0000", Efficiency: "#0000FF", Download: "#010101", Gpu: null, Upload: null }
            && read is { CompactWarningColor: "#AABBCC", CompactCriticalColor: "#445566" });
        check("Older colors: migrated own colors are stripped from readings and not re-serialized",
            read.CompactReadings.All(r => !r.HasOwnColors) && !read.CompactReadings.First(r => r.Item == Columns).Visible
            && Same(read.CompactReadings, Memory, Cpu, Columns, Download, CompactMonitorItems.DownloadTotal, Gpu, CompactMonitorItems.Storage, Upload, CompactMonitorItems.UploadTotal, CompactMonitorItems.Power, CompactMonitorItems.Charge, CompactMonitorItems.Frames)
            && !JsonSerializer.Serialize(read.CompactReadings).Contains("Color"));
        var levelsOnly = Read("""{"AppVersion":"0.1.0","MonitorPalette":1,"CompactReadings":[{"Item":2,"WarningColor":"#112233"}]}""");
        var plain = Read("""{"AppVersion":"0.1.0","MonitorPalette":1,"CompactReadings":[{"Item":4}]}""");
        check("Older colors: level colors alone or plain readings keep the base palette",
            levelsOnly is { MonitorPalette: MonitorPalette.Graphite, CompactWarningColor: "#112233", CompactCriticalColor: null } && !levelsOnly.MonitorCustomColors.Changed
            && plain.MonitorPalette == MonitorPalette.Graphite && !plain.MonitorCustomColors.Changed);

        var levels = Read("""{"AppVersion":"0.1.0","CompactWarningColor":"abcdef","CompactCriticalColor":"nope"}""");
        check("Level colors normalize invalid values and round-trip",
            levels is { CompactWarningColor: "#ABCDEF", CompactCriticalColor: null }
            && SettingsMigrations.Read(JsonSerializer.Serialize(levels)).CompactWarningColor == "#ABCDEF");

        var again = SettingsMigrations.Read(JsonSerializer.Serialize(read));
        var copy = read.Copy(); copy.MonitorCustomColors.Memory = "#000000";
        var missing = Read("""{"AppVersion":"0.1.0","MonitorCustomColors":null}""");
        check("Custom colors: round-trip, deep copy, and null reads as unchanged",
            again.MonitorPalette == MonitorPalette.Custom && again.MonitorCustomColors.Key == read.MonitorCustomColors.Key
            && read.MonitorCustomColors.Memory == "#7FD1C4"
            && missing.MonitorCustomColors is { Base: MonitorPalette.Theme, Changed: false });
    }

    // WPF throws when a panel's child is replaced through its indexer ("指定的索引已经在使用"), which once left the collapsed
    // readings' table empty; the app's code removes the old child and inserts the new one instead.
    private static void ReplacedChildren(Action<string, bool> check)
    {
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (source is not null && !File.Exists(Path.Combine(source.FullName, "BrimDeck.sln"))) source = source.Parent;
        if (source is null) { check("Panel children: the source tree is found", false); return; }
        var replaced = Directory.EnumerateFiles(Path.Combine(source.FullName, "src", "BrimDeck"), "*.cs", SearchOption.AllDirectories)
            .Where(file => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(file), @"\.Children\[[^\]]+\]\s*=(?!=)")).Select(Path.GetFileName).ToList();
        check("Panel children: none is replaced through the indexer" + (replaced.Count > 0 ? " (" + string.Join(", ", replaced) + ")" : ""), replaced.Count == 0);
    }

    private static void Copies(Action<string, bool> check)
    {
        var settings = new DeckSettings
        {
            CompactReadings = CompactMonitor.Normalize([new() { Item = Gpu, ShowValue = false }, new() { Item = Upload }, new() { Item = Cpu }])
        };
        settings.Normalize();
        var copy = settings.Copy();
        copy.CompactReadings[0].ShowValue = true; copy.CompactReadings.Reverse();
        var read = SettingsMigrations.Read(JsonSerializer.Serialize(settings));
        var untouched = new DeckSettings { CompactMonitor = CompactMonitorMode.Brief }.Copy();
        check("Compact readings: deep copy, JSON round-trip, and unbuilt Brief copy",
            settings.CompactReadings[0].Item == Gpu && !settings.CompactReadings[0].ShowValue
            && read.CompactReadings.Select(r => (r.Item, r.Visible, r.ShowValue)).SequenceEqual(settings.CompactReadings.Select(r => (r.Item, r.Visible, r.ShowValue)))
            && read.CompactMonitor == CompactMonitorMode.Custom && read.CompactMonitorItems == (Gpu | Upload | Cpu)
            && CompactMonitor.Preset(untouched.CompactReadings) == CompactMonitorMode.Brief);
    }

    // The order of the collapsed parts: defaults, migrations from pre-equalizer/clock files, per-style copies and round-trips.
    private static void PartOrder(Action<string, bool> check)
    {
        CompactPart[] standard = [CompactPart.Rings, CompactPart.Music, CompactPart.Monitor, CompactPart.Transfer, CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather, CompactPart.Equalizer, CompactPart.Clock];
        var fresh = new DeckSettings();
        check("Compact parts: default order and default visibility for notch and capsule",
            fresh.NotchOrder.SequenceEqual(standard) && fresh.CapsuleOrder.SequenceEqual(standard) && CompactParts.Default.SequenceEqual(standard)
            && new[] { CompactStyle.Notch, CompactStyle.Capsule }.All(style => (fresh.NotchSummary, fresh.CapsuleSummary, fresh.NotchMusic, fresh.CapsuleMusic) == (true, true, true, true)
                && fresh.ShowsWeather(style) && fresh.ShowsEqualizer(style) && fresh.ShowsClock(style) && !fresh.ShowsMonitor(style) && !fresh.ShowsDevices(style)
                && (style == CompactStyle.Notch ? (fresh.NotchTransfer, fresh.NotchNotices, fresh.NotchAgenda) : (fresh.CapsuleTransfer, fresh.CapsuleNotices, fresh.CapsuleAgenda)) == (false, false, false)));

        var odd = Read("""{"AppVersion":"0.1.0","NotchOrder":[2,99,2,0]}""");
        var older = Read("""{"AppVersion":"1.2.2","NotchOrder":[1,2,0]}""");
        var moved = Read("""{"AppVersion":"1.2.3","NotchOrder":[4,0,3,1,2]}""");
        check("Compact order: drops unknown/duplicate parts, appends equalizer before clock for older files, and preserves explicit order",
            odd.NotchOrder.SequenceEqual([CompactPart.Monitor, CompactPart.Rings, CompactPart.Music, CompactPart.Equalizer, CompactPart.Clock, CompactPart.Transfer, CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather])
            && odd.CapsuleOrder.SequenceEqual(standard)
            && older.NotchOrder.SequenceEqual([CompactPart.Music, CompactPart.Monitor, CompactPart.Rings, CompactPart.Equalizer, CompactPart.Clock, CompactPart.Transfer, CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather])
            && moved.NotchOrder.SequenceEqual([CompactPart.Clock, CompactPart.Rings, CompactPart.Equalizer, CompactPart.Music, CompactPart.Monitor, CompactPart.Transfer, CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather]));

        var musicOff = Upgraded("""{"AppVersion":"1.2.2","NotchMusic":false}""");
        var split = Upgraded("""{"AppVersion":"0.0.9","CompactMusic":false}""");
        var chosen = Upgraded("""{"AppVersion":"1.2.2","NotchMusic":false,"NotchEqualizer":true}""");
        check("Compact equalizer: migrates switch from NotchMusic/CompactMusic while preserving explicit choices",
            !musicOff.NotchEqualizer && musicOff.CapsuleEqualizer && !musicOff.EqualizerAlways && Upgraded("""{"AppVersion":"1.2.2"}""").NotchEqualizer
            && !split.NotchEqualizer && !split.CapsuleEqualizer && chosen.NotchEqualizer);
        check("Compact equalizer: migrates color from MusicCoverColor and keeps MediaWanted rules",
            Upgraded("""{"AppVersion":"1.2.2","MusicCoverColor":false}""").EqualizerColor == ClockColor.White
            && Upgraded("""{"AppVersion":"1.2.2","MusicCoverColor":true}""").EqualizerColor == ClockColor.Cover
            && Upgraded("""{"AppVersion":"1.2.2"}""").EqualizerColor == ClockColor.Cover && new DeckSettings().EqualizerColor == ClockColor.Cover
            && Upgraded("""{"AppVersion":"1.2.3","EqualizerColor":2}""").EqualizerColor == ClockColor.Cyan
            && new DeckSettings { MusicPage = false, NotchMusic = false, MusicIndicatorProgress = false }.MediaWanted
            && !new DeckSettings { MusicPage = false, NotchMusic = false, NotchEqualizer = false, MusicIndicatorProgress = false }.MediaWanted
            && !new DeckSettings().ShowsEqualizer(CompactStyle.Line));

        var settings = new DeckSettings();
        settings.SetCompactOrder(CompactStyle.Capsule, [CompactPart.Music, CompactPart.Monitor, CompactPart.Rings]);
        var copy = settings.Copy(); copy.SetCompactOrder(CompactStyle.Capsule, standard);
        var read = SettingsMigrations.Read(JsonSerializer.Serialize(settings));
        check("Compact order: per-style deep copy and JSON round-trip",
            settings.CompactOrder(CompactStyle.Capsule)[0] == CompactPart.Music && settings.CompactOrder(CompactStyle.Notch).SequenceEqual(standard)
            && read.CapsuleOrder.SequenceEqual([CompactPart.Music, CompactPart.Monitor, CompactPart.Rings, CompactPart.Equalizer, CompactPart.Clock, CompactPart.Transfer, CompactPart.Devices, CompactPart.Notices, CompactPart.Agenda, CompactPart.Weather]));
    }
}
