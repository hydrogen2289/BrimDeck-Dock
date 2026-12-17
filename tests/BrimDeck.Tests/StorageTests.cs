using BrimDeck.Core;

// System monitor drives: physical grouping, bus/size exclusions, row folding, disk activity counters, NVMe health log, missing sensors, compact strip and migration.
static class StorageTests
{
    private const ulong G = 1UL << 30;
    private static StorageVolume Volume(string letter, double total, double free, string label = "") => new(letter, label, (ulong)(total * G), (ulong)(free * G));
    private static readonly Dictionary<int, StorageDisk> Disks = new()
    {
        [0] = new("YMTC YMSS2ED06D25MC", 17, false), [1] = new("Lecoo L700 1T", 17, false), [2] = new("WD Blue", 11, false),
        [3] = new("Ventoy", 7, true), [4] = new("Msft Virtual Disk", 15, false), [7] = new("Virtual adapter", 14, false), [8] = new("Mounted VHD to remove", 15, true), [5] = new("SD card", 12, false), [6] = new("USB SSD", 7, false)
    };

    public static void Run(Action<string, bool> check)
    {
        Grouping(check);
        Exclusions(check);
        Lines(check);
        Activity(check);
        Figures(check);
        Temperatures_(check);
        Missing(check);
        Strip(check);
        Colors(check);
    }

    private static void Grouping(Action<string, bool> check)
    {
        var drives = Storage.Group([(Volume("D:", 174.7, 55.4, "Data"), 0), (Volume("E:", 953.9, 170.3), 1), (Volume("C:", 300, 54.5, "Windows-SSD"), 0)], Disks);
        var spanned = Storage.Group([(Volume("F:", 2000, 1000), null), (Volume("C:", 300, 50), 0)], Disks);
        check("Storage grouping: groups volumes by physical drive summing capacity, isolates spanned volumes, and orders case-insensitively",
            drives.Count == 2 && drives[0] is { Number: 0, Letters: "C: D:", Model: "YMTC YMSS2ED06D25MC" } && drives[1] is { Number: 1, Letters: "E:", Model: "Lecoo L700 1T" }
            && drives[0].Total == (ulong)(300 * G) + (ulong)(174.7 * G) && drives[0].Used == drives[0].Volumes[0].Used + drives[0].Volumes[1].Used
            && spanned.Count == 2 && spanned[1] is { Number: -1, Model: "", Letters: "F:" } && Storage.Group([], Disks).Count == 0
            && Storage.Group([(Volume("G:", 100, 50), 2), (Volume("C:", 300, 50), 0), (Volume("B:", 100, 50), 1)], Disks).Select(d => d.Letters).SequenceEqual(["B:", "C:", "G:"])
            && Storage.Group([(Volume("d:", 100, 50), 0), (Volume("C:", 100, 50), 0)], Disks)[0].Letters == "C: d:");
    }

    private static void Exclusions(Action<string, bool> check)
    {
        var drives = Storage.Group([(Volume("C:", 300, 50), 0), (Volume("R:", .5, .1, "Recovery"), 0), (Volume("V:", 64, 1, "Ventoy"), 3), (Volume("X:", 40, 10), 4),
            (Volume("S:", 32, 16), 5), (Volume("U:", 1000, 500), 6), (Volume("H:", 2000, 1500), 2), (Volume("Z:", 100, 50), 9), (Volume("Q:", 50, 10), 7), (Volume("W:", 50, 10), 8)], Disks);
        check("Storage exclusions: excludes removable/USB/SD/virtual/unknown/small partitions while keeping fixed Dev Drive, HDD and >=1GB",
            drives.SelectMany(drive => drive.Volumes).All(volume => volume.Letter is not ("V:" or "S:" or "U:" or "Q:" or "W:" or "Z:" or "R:"))
            && drives.Any(drive => drive.Letters == "X:") && drives.Any(drive => drive.Letters == "H:") && drives[0].Letters == "C:"
            && Storage.Group([(new StorageVolume("C:", "", G, 0), 0)], Disks).Count == 1 && Storage.Group([(new StorageVolume("C:", "", G - 1, 0), 0)], Disks).Count == 0);

        check("Storage buses: Internal and AsksTemperature rules including RAID and file-backed virtual drives",
            Storage.Internal(new("", 17, false)) && Storage.Internal(new("", 11, false)) && Storage.Internal(new("", 16, false))
            && Storage.Internal(new("", Storage.BusFileBackedVirtual, false)) && !Storage.Internal(new("", Storage.BusFileBackedVirtual, true))
            && !Storage.Internal(new("", 17, true)) && !Storage.Internal(new("", Storage.BusUsb, false)) && !Storage.Internal(new("", Storage.BusVirtual, false))
            && !Storage.Internal(new("", Storage.BusSd, false)) && !Storage.Internal(new("", Storage.BusMmc, false))
            && Storage.Internal(new("", Storage.BusRaid, false)) && !Storage.AsksTemperature(new("", Storage.BusRaid, false))
            && Storage.AsksTemperature(new("", 17, false)) && Storage.AsksTemperature(new("", 11, false)));
    }

    private static List<StorageDrive> Machine(int count) => Storage.Group(
        Enumerable.Range(0, count).Select(i => (Volume(((char)('C' + i)).ToString() + ":", 100 * (i + 1), 10 * (i + 1)), (int?)(i % 3))), Disks);

    private static void Lines(Action<string, bool> check)
    {
        var split = Storage.Group([(Volume("C:", 300, 50), 0), (Volume("D:", 100, 50), 0)], Disks);
        var mixed = Storage.Group([(Volume("E:", 100, 50), 0), (Volume("C:", 300, 50), 0), (Volume("D:", 100, 50), 1)], Disks);
        check("Storage lines: layout adapts columns/visibility and rows preserve physical drive grouping and letter order",
            MonitorLayout.For(440, 110, false, 3).StorageLines == 0 && MonitorLayout.For(1320, 290, true, 2).StorageColumns == 2
            && Storage.Rows(split, 3) is [{ Label: "C: D:", Others: false } entry] && entry.Drives.Single().Number == 0
            && Storage.Rows(mixed, 6).Select(row => row.Label).SequenceEqual(["C: E:", "D:"])
            && Storage.Rows(Machine(3), 3) is { Count: 3 } three && three.All(row => !row.Others) && Storage.Rows([], 3).Count == 0);

        var five = Storage.Group(Enumerable.Range(0, 5).Select(i => (Volume(((char)('C' + i)).ToString() + ":", 100, 50), (int?)(10 + i))),
            Enumerable.Range(10, 5).ToDictionary(i => i, i => new StorageDisk("", 17, false)));
        var busy = DiskActivities.With(five, Enumerable.Range(10, 5).ToDictionary(i => i, i => new DiskActivity((i - 9) / 10.0, 1000 * i, 10 * i)));
        var folded = Storage.Rows(busy, 3);
        check("Storage lines: excess drives fold into +N with max busy share and summed rates, down to 1-slot edge case",
            folded.Count == 3 && folded[2] is { Label: "+3", Others: true, Drives.Count: 3 }
            && folded[2].Activity is { } others && Math.Abs(others.Busy - .5) < 1e-9
            && others.ReadBytesPerSecond == 1000 * (12 + 13 + 14) && others.WriteBytesPerSecond == 10 * (12 + 13 + 14)
            && Storage.Rows(five, 2) is [{ Label: "C:" }, { Label: "+4", Others: true, Activity: null }]
            && Storage.Rows(five, 1) is [{ Label: "C: +4", Others: true }] && Storage.Rows(five, 0).Count == 1);
    }

    private static void Activity(Action<string, bool> check)
    {
        var read = DiskActivities.FromCounters([("0 C: D:", 80), ("1 E:", 250), ("_Total", 90)], [("0 C: D:", 1000), ("_Total", 1000)], [("0 C: D:", 500), ("1 E:", 7)]);
        var low = DiskActivities.FromCounters([("0 C:", -5)], [("0 C:", -1)], []);
        check("Drive activity: parses instance numbers, clamps idle/negative bounds, and skips empty collections",
            DiskActivities.Number("0 C: D:") == 0 && DiskActivities.Number("12") == 12 && DiskActivities.Number("_Total") is null && DiskActivities.Number("1x C:") is null && DiskActivities.Number("") is null
            && read.Count == 2 && Math.Abs(read[0].Busy - .2) < 1e-9 && read[0].ReadBytesPerSecond == 1000 && read[0].WriteBytesPerSecond == 500
            && read[1] is { Busy: 0, ReadBytesPerSecond: 0, WriteBytesPerSecond: 7 }
            && DiskActivities.FromCounters([], [], []).Count == 0 && DiskActivities.FromCounters([], [("0 C:", 5)], []).Count == 0
            && low[0].Busy == 1 && low[0].ReadBytesPerSecond == 0);

        var repeated = DiskActivities.FromCounters([("0 C:", 80), ("0 D:", 70)], [("0", 5), ("0 C:", 9), ("0", double.NaN)], [("1 E:", 500), ("0", -4)]);
        var reordered = DiskActivities.FromCounters([("0 C:", 80), ("1 D:", 60)], [("1 D:", 20), ("0 C:", 10)], [("0 C:", 30), ("1 D:", 40)]);
        var drives = new List<StorageDrive> { new(0, "A", [new StorageVolume("C:", "", 1, 0)]), new(-1, "", [new StorageVolume("D:", "", 1, 0)]) };
        var with = DiskActivities.With(drives, new Dictionary<int, DiskActivity> { [0] = new(.5, 1, 2) });
        check("Drive activity: handles duplicate/reordered counter arrays and joins/clears by physical drive number",
            repeated.Count == 1 && Math.Abs(repeated[0].Busy - .3) < 1e-9 && repeated[0] is { ReadBytesPerSecond: 9, WriteBytesPerSecond: 0 }
            && reordered[0] is { ReadBytesPerSecond: 10, WriteBytesPerSecond: 30 } && reordered[1] is { ReadBytesPerSecond: 20, WriteBytesPerSecond: 40 }
            && ReferenceEquals(drives, DiskActivities.With(drives, null))
            && with[0].Activity == new DiskActivity(.5, 1, 2) && with[1].Activity is null && DiskActivities.With(with, null).All(d => d.Activity is null));
    }

    private static void Figures(Action<string, bool> check)
    {
        var drives = Storage.Group([(Volume("C:", 300, 50), 0), (Volume("E:", 900, 100), 1)], Disks);
        check("Storage figures: GB/TB formatting, used-space clamping, WindowsLetter, and system drive lookup",
            Storage.Sizes(212 * G, 477 * G) == ("212", "477", "GB") && Storage.Sizes((ulong)(5.5 * G), 64 * G) == ("5.5", "64", "GB")
            && Storage.Sizes(400 * G, 1863 * G) == ("0.4", "1.8", "TB") && Storage.Sizes(0, 999 * G) == ("0.0", "999", "GB")
            && new StorageVolume("C:", "", 10, 20) is { Used: 0, UsedFraction: 0 }
            && Storage.WindowsLetter is { Length: 2 } letter && letter[1] == ':'
            && Storage.System(drives, "E:")?.Number == 1 && Storage.System(drives, "Q:")?.Number == 0 && Storage.System([], "C:") is null);
    }

    private static void Temperatures_(Action<string, bool> check)
    {
        var heat = new Dictionary<int, DiskTemperature> { [0] = new DiskTemperature("YMTC", 44, 80, 85) { Number = 0 } };
        var drives = Storage.Group([(Volume("C:", 300, 50), 0), (Volume("D:", 100, 50), 0), (Volume("E:", 900, 100), 1)], Disks, heat);
        byte[] Log(int kelvin, int version = 48, int offset = 40, int length = 512)
        {
            var reply = new byte[1024];
            BitConverter.TryWriteBytes(reply.AsSpan(0), version); BitConverter.TryWriteBytes(reply.AsSpan(4), version);
            BitConverter.TryWriteBytes(reply.AsSpan(24), offset); BitConverter.TryWriteBytes(reply.AsSpan(28), length);
            if (8 + offset + 2 < reply.Length) BitConverter.TryWriteBytes(reply.AsSpan(8 + offset + 1), (ushort)kelvin);
            return reply;
        }
        // Regression #151: NVMe health log parsing fallback for drives whose standard temperature query fails.
        check("Storage temperatures: shared across split volumes and NVMe health log converts valid Kelvin while rejecting malformed/implausible logs",
            drives[0].Temperature?.Celsius == 44 && drives[0].Letters == "C: D:" && drives[1].Temperature is null
            && Storage.HealthLogCelsius(Log(309)) == 36 && Storage.HealthLogCelsius(Log(0)) is null
            && Storage.HealthLogCelsius(Log(309, version: 40)) is null && Storage.HealthLogCelsius(Log(309, length: 256)) is null
            && Storage.HealthLogCelsius(Log(309, offset: 600)) is null && Storage.HealthLogCelsius(new byte[20]) is null
            && Storage.HealthLogCelsius(Log(1000)) is null);
    }

    private static void Missing(Action<string, bool> check)
    {
        foreach (var (name, cpu, gpu, withDrives, count) in new (string, double?, double?, bool, int)[]
            { ("all", 61, 48, true, 5), ("GPU only", null, 48, false, 1), ("none", null, null, false, 2) })
        {
            var heat = withDrives ? Enumerable.Range(10, count).ToDictionary(i => i, i => new DiskTemperature("SSD", 40 + i, 80, 85) { Number = i }) : null;
            var drives = Storage.Group(Enumerable.Range(0, count).Select(i => (Volume(((char)('C' + i)).ToString() + ":", 100, 50), (int?)(10 + i))),
                Enumerable.Range(10, count).ToDictionary(i => i, i => new StorageDisk("", 17, false)), heat);
            var snapshot = MonitorSnapshot.Empty(4, "test") with
            {
                Cpu = new CpuSample([new CoreSample(0, 0, CoreTier.Unknown, 1, .2, Reading<double>.Unavailable(""), null)], Reading<double>.Unavailable("")) { Temperature = cpu },
                Gpu = new GpuSample(.1, Reading<ulong>.Unavailable("")) { Temperature = gpu }, Storage = drives
            };
            string cpuDetail = Temperatures.Detail(snapshot.Cpu.OrDefault?.Temperature), gpuDetail = Temperatures.Detail(snapshot.Gpu.OrDefault?.Temperature);
            bool ok = snapshot.Storage.All(d => (d.Temperature is not null) == withDrives) && Storage.Rows(snapshot.Storage, 3).Count == Math.Min(count, 3)
                && (cpuDetail.Length > 0) == (cpu is not null) && (gpuDetail.Length > 0) == (gpu is not null)
                && !cpuDetail.Contains('—') && !gpuDetail.Contains('—') && !cpuDetail.StartsWith('0') && !gpuDetail.StartsWith('0')
                && (CompactFigures.Heat(CompactMonitorItems.Cpu, snapshot) is null) == (cpu is null) && (CompactFigures.Heat(CompactMonitorItems.Gpu, snapshot) is null) == (gpu is null);
            check($"Missing temperatures ({name}, {count} drive(s)): absent sensors never produce zero or dash", ok);
        }
        check("Temperature detail: empty when missing, rounded with °C when present", Temperatures.Detail(null) == "" && Temperatures.Detail(47.4) == "47°C");
    }

    private static void Strip(Action<string, bool> check)
    {
        const CompactMonitorItems Storage_ = CompactMonitorItems.Storage;
        var defaults = new DeckSettings(); defaults.Normalize();
        var readings = CompactMonitor.Normalize(defaults.CompactReadings);
        readings.Single(r => r.Item == Storage_).Sources = ["D:"];
        CompactMonitor.Apply(readings, CompactMonitorMode.Full);
        bool fullOk = (CompactMonitor.Shown(readings) & Storage_) != 0 && CompactMonitor.Preset(readings) == CompactMonitorMode.Full
            && readings.Single(r => r.Item == Storage_) is { Figures: [CompactFigures.Speed], Sources: ["D:"], ShowValue: true, Gauge: DriveGauge.Space };
        readings.Single(r => r.Item == Storage_).Figures = [CompactFigures.Speed, CompactFigures.Space];
        bool brokenFull = CompactMonitor.Preset(readings) is null;
        CompactMonitor.Apply(readings, CompactMonitorMode.Brief);
        check("Compact drive: hidden by default, Full shows rates preserving letters, and Brief hides it",
            defaults.CompactReadings.Single(r => r.Item == Storage_) is { Visible: false } && defaults.MonitorStorage && !CompactMonitor.HasValueChoice(Storage_)
            && fullOk && brokenFull && !readings.Single(r => r.Item == Storage_).Visible
            && !SettingsMigrations.Read("""{"AppVersion":"1.2.0","MonitorStorage":false}""").MonitorStorage);

        var width = CompactMonitor.Widths(CompactMonitor.Rings, 12, _ => 30, 14, 20, 50, 40);
        var every = CompactMonitor.Every & ~CompactMonitorItems.Power & ~CompactMonitorItems.Charge & ~CompactMonitorItems.Battery & ~CompactMonitorItems.Frames & ~CompactMonitor.Traffic;
        double full = CompactMonitor.Width(every, width, 10);
        var snapshot = MonitorSnapshot.Empty(4, "test") with { Storage = Storage.Group([(Volume("C:", 100, 5), 0)], Disks) };
        var gauges = CompactMonitor.Normalize([new CompactReading { Item = Storage_, OnlyHighest = true }, new CompactReading { Item = CompactMonitorItems.Cpu, Gauge = DriveGauge.Activity, OnlyHighest = true }]);
        check("Compact drive: width/drop priority, level, figures normalization, gauge defaults, and only-highest kept for drives alone",
            width(Storage_) == 40 && CompactMonitor.Fit(every, width, 10, full) == every && CompactMonitor.Fit(every, width, 10, full - 1) == CompactMonitorItems.All
            && ReadingLevels.Of(Storage_, snapshot) == MemoryLevel.Critical && ReadingLevels.Of(Storage_, null) == MemoryLevel.Normal
            && CompactFigures.Of(new CompactReading { Item = Storage_ }).SequenceEqual([CompactFigures.Speed])
            && CompactFigures.Offered(Storage_).SequenceEqual([CompactFigures.Speed, CompactFigures.Space, CompactFigures.Activity, CompactFigures.Temperature])
            && CompactFigures.Normalize(Storage_, ["Temperature", "Activity", "Space", "Speed"]) is [CompactFigures.Speed, CompactFigures.Space, CompactFigures.Activity, CompactFigures.Temperature]
            && CompactFigures.Normalize(Storage_, ["Usage"]) is null && CompactFigures.Values([CompactFigures.Speed, CompactFigures.Space]) == 3
            && gauges.Single(r => r.Item == Storage_) is { Gauge: DriveGauge.Space, OnlyHighest: true } && gauges.Where(r => r.Item != Storage_).All(r => r.Gauge is null && !r.OnlyHighest));

        // Drive migration: pre-box figures reset to default space boxes + rates with ShowValue=true, a chosen temperature kept beside the
        // rates; converted Gauge persists; profiles migrate too.
        CompactReading Drives(string figures, string extra = "") => SettingsMigrations.Read(
            $$"""{"AppVersion":"1.4.0","CompactReadings":[{"Item":128,"Visible":true,"ShowValue":false{{figures}}{{extra}}}]}""")
            .CompactReadings.Single(r => r.Item == CompactMonitorItems.Storage);
        var profile = SettingsMigrations.Read("""{"AppVersion":"1.4.0","Profiles":[{"Name":"A","Values":{"CompactReadings":[{"Item":128,"Figures":["Activity"]}]}}]}""");
        check("Drive boxes migration: legacy figures reset to defaults keeping the temperature, converted choices stay, and profiles migrate",
            Drives(""","Figures":["Speed","Activity"]""") is { Gauge: DriveGauge.Space, Figures: null, ShowValue: true }
            && Drives(""","Figures":["Usage","Temperature"]""") is { Gauge: DriveGauge.Space, Figures: [CompactFigures.Speed, CompactFigures.Temperature], ShowValue: true } && Drives("") is { Gauge: DriveGauge.Space, Figures: null, ShowValue: true }
            && Drives(""","Figures":["Usage"]""", ""","Gauge":1""") is { Gauge: DriveGauge.Activity, Figures: [CompactFigures.Activity], ShowValue: false }
            && Drives(""","Figures":["Speed","Usage"]""", ""","Gauge":0""") is { Gauge: DriveGauge.Space, Figures: [CompactFigures.Speed, CompactFigures.Space] }
            && Drives(""","Figures":["Space","Activity"]""", ""","Gauge":0""") is { Gauge: DriveGauge.Space, Figures: [CompactFigures.Space, CompactFigures.Activity] }
            && profile.Profiles.Single().Values?["CompactReadings"]?.AsArray().OfType<System.Text.Json.Nodes.JsonObject>()
                .Single() is { } converted && converted["Gauge"]?.GetValue<int>() == (int)DriveGauge.Space && !converted.ContainsKey("Figures"));
    }

    private static void Colors(Action<string, bool> check)
    {
        var custom = new MonitorCustomColors { Base = MonitorPalette.Warm, Memory = "#123456" }.Over(MonitorColors.For(MonitorPalette.Warm));
        check("A custom memory color is used for storage when no drive color is set", custom.Storage == "#123456");
    }
}
