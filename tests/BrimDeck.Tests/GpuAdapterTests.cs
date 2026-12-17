using BrimDeck.Core;

// Every graphics adapter read on its own, and the one the monitor shows (issue #80).
internal static class GpuAdapterTests
{
    private const ulong Nvidia = 0x1795E, Intel = 0xC5E2, Warp = 0x1A557, Npu = 0x2B001;

    public static void Run(string root, Action<string, bool> check)
    {
        Parsing(check);
        Totals(check);
        Drivers(check);
        Choice(check);
        Settings(root, check);
    }

    private static void Parsing(Action<string, bool> check)
    {
        check("GPU PID and LUID parsing handle engine/memory instances, high/low parts, round-trips and malformed names",
            GpuReadings.Pid("pid_11904_luid_0x00000000_0x0001795E_phys_0_eng_0_engtype_3D") == 11904
            && GpuReadings.Pid("luid_0x00000000_0x0000C5E2_phys_0") is null && GpuReadings.Pid("_Total") is null && GpuReadings.Pid("pid_x_luid_0x0") is null
            && GpuReadings.Luid("pid_11904_luid_0x00000000_0x0001795E_phys_0_eng_0_engtype_3D") == Nvidia
            && GpuReadings.Luid("luid_0x00000000_0x0000C5E2") == Intel
            && GpuReadings.Luid("luid_0x00000001_0x00000002_phys_0") == (1UL << 32 | 2)
            && GpuReadings.Luid("_Total") is null && GpuReadings.Luid("luid_0xZZ_0x01") is null && GpuReadings.Luid("luid_0x00000000") is null
            && GpuReadings.LuidText(Nvidia) == "luid_0x00000000_0x0001795E" && GpuReadings.Luid(GpuReadings.LuidText(1UL << 40 | 7)) == (1UL << 40 | 7));

        var keyed = GpuReadings.Keyed([
            new GpuAdapter(9, "NVIDIA GeForce RTX 4090", 0x10DE, 0x2684, 0x16F310DE, 24UL << 30, GpuKind.Discrete),
            new GpuAdapter(5, "NVIDIA GeForce RTX 4090", 0x10DE, 0x2684, 0x16F310DE, 24UL << 30, GpuKind.Discrete),
            new GpuAdapter(7, "Virtual GPU", 0, 0, 0, 0, GpuKind.Integrated), new GpuAdapter(8, "", 0, 0, 0, 0, GpuKind.Unknown)]);
        check("GPU kind classification and stable adapter keys (PCI IDs, duplicate suffix, name/LUID fallback)",
            GpuReadings.KindOf(true, 8UL << 30) == GpuKind.Integrated && GpuReadings.KindOf(false, 128UL << 20) == GpuKind.Discrete
            && GpuReadings.KindOf(null, 512UL << 20) == GpuKind.Integrated && GpuReadings.KindOf(null, 8UL << 30) == GpuKind.Discrete
            && keyed.First(a => a.Luid == 5).Key == "10DE:2684:16F310DE" && keyed.First(a => a.Luid == 9).Key == "10DE:2684:16F310DE#2"
            && keyed.First(a => a.Luid == 7).Key == "Virtual GPU" && keyed.First(a => a.Luid == 8).Key == GpuReadings.LuidText(8));
    }

    private static Dictionary<ulong, GpuTotals> Counters(GpuCounters counters, double nvidia3D = 30, double intel3D = 55, bool includeProcesses = true) => counters.Sum(
        [
            ("pid_100_luid_0x00000000_0x0001795E_phys_0_eng_0_engtype_3D", nvidia3D / 2), ("pid_200_luid_0x00000000_0x0001795E_phys_0_eng_0_engtype_3D", nvidia3D / 2),
            ("pid_100_luid_0x00000000_0x0001795E_phys_0_eng_2_engtype_VideoDecode", 40), ("pid_100_luid_0x00000000_0x0001795E_phys_0_eng_3_engtype_Compute_0", 5),
            ("pid_100_luid_0x00000000_0x0001795E_phys_0_eng_4_engtype_Compute_1", 10), ("pid_300_luid_0x00000000_0x0000C5E2_phys_0_eng_0_engtype_3D", intel3D),
            ("pid_300_luid_0x00000000_0x0000C5E2_phys_0_eng_1_engtype_Copy", 3), ("pid_300_luid_0x00000000_0x0001A557_phys_0_eng_0_engtype_3D", 90),
            ("pid_400_luid_0x00000000_0x0002B001_phys_0_eng_0_engtype_Compute", 70), ("_Total", 12)
        ],
        [("luid_0x00000000_0x0001795E_phys_0", 1_180_934_144), ("luid_0x00000000_0x0000C5E2_phys_0", 0), ("luid_0x00000000_0x0001A557_phys_0", 0)],
        [("luid_0x00000000_0x0001795E_phys_0", 142_532_608), ("luid_0x00000000_0x0000C5E2_phys_0", 600_000_000)], includeProcesses);

    private static IReadOnlyDictionary<ulong, GpuAdapter> Described(ulong nvidia = Nvidia, ulong intel = Intel) => GpuReadings.Keyed([
        new GpuAdapter(nvidia, "NVIDIA GeForce RTX 4060 Laptop GPU", 0x10DE, 0x28E0, 0x3D6217AA, 7956UL << 20, GpuKind.Discrete),
        new GpuAdapter(intel, "Intel(R) UHD Graphics", 0x8086, 0xA788, 0x3D6217AA, 128UL << 20, GpuKind.Integrated),
        new GpuAdapter(Warp, "Microsoft Basic Render Driver", 0x1414, 0x008C, 0, 0, GpuKind.Integrated, Software: true)]).ToDictionary(a => a.Luid);

    private static void Totals(Action<string, bool> check)
    {
        var counters = new GpuCounters();
        var totals = Counters(counters);
        var usage = counters.ProcessUsage!;
        var compact = Counters(counters, includeProcesses: false);
        bool noProcessDropped = counters.ProcessUsage is null && compact[Nvidia].Usage == totals[Nvidia].Usage && compact[Intel].Shared == totals[Intel].Shared;
        Counters(counters);
        check("GPU totals: sums per-adapter engines/memory, takes busiest engine, and toggles process shares cleanly",
            totals.Count == 4 && totals[Nvidia].Engines["3D"] == 30 && totals[Nvidia].Usage == 40 && totals[Intel].Usage == 55
            && totals[Nvidia].Dedicated == 1_180_934_144 && totals[Intel].Shared == 600_000_000 && totals[Warp].Shared is null
            && noProcessDropped && counters.ProcessUsage?.Of(100) == 40);

        check("GPU process usage: takes busiest engine per process/app without summing across engines or adapters",
            usage.Of(100) == 40 && usage.Of(200) == 15 && usage.Of(300) == 90 && usage.Of(999) == 0
            && usage.Of([100, 200]) == 40 && usage.Of([300]) == 90 && usage.Of([100, 300]) == 90
            && usage.Of([998, 999]) == 0 && GpuProcessUsage.None.Of(1) == 0
            && new GpuProcessUsage([(1, 0, 10), (1, 0, 5), (1, 1, 12), (2, 0, 30)]).Of(1) == 15
            && new GpuProcessUsage([(1, 0, 10), (1, 0, 5), (1, 1, 12), (2, 0, 30)]).Of([1, 2]) == 45);

        counters.ForgetProcessUsage();
        bool forgotten = counters.ProcessUsage is null;
        var again = Counters(counters, nvidia3D: 80);
        var copies = counters.Sum([("pid_1_luid_0x00000000_0x0001795E_phys_0_eng_3_engtype_Copy", 35), ("pid_2_luid_0x00000000_0x0001795E_phys_0_eng_3_engtype_Copy", 25),
            ("pid_1_luid_0x00000000_0x0001795E_phys_0_eng_4_engtype_Copy", 50), ("pid_1_luid_0x00000000_0x0001795E_phys_1_eng_3_engtype_Copy", 20)], [], []);
        check("GPU totals: resets between ticks, forgets stale process shares, and takes busiest instance per engine type",
            forgotten && again[Nvidia].Usage == 80 && counters.ProcessUsage is not null
            && copies[Nvidia].Engines["Copy"] == 60 && copies[Nvidia].Usage == 60);

        var samples = GpuReadings.Samples(totals, Described(), described: true, "no memory");
        var nvidia = samples[0];
        var unnamed = GpuReadings.Samples(totals, new Dictionary<ulong, GpuAdapter>(), described: false, "no memory");
        var partial = Counters(new GpuCounters());
        partial[Nvidia].Dedicated = null;
        check("GPU samples: filters software/NPU when described, orders discrete first, folds engines, and preserves missing memory",
            samples.Count == 2 && nvidia.Kind == GpuKind.Discrete && samples[1].Kind == GpuKind.Integrated
            && nvidia.Key == "10DE:28E0:3D6217AA" && nvidia.Usage == .4 && nvidia.Engines.Select(e => e.Kind).SequenceEqual(["3D", "Compute", "VideoDecode"])
            && nvidia.DedicatedBytes.OrDefault == 1_180_934_144 && samples[1].SharedBytes.OrDefault == 600_000_000
            && unnamed.Count == 4 && unnamed.All(s => s.Name is null && s.Kind == GpuKind.Unknown)
            && !GpuReadings.Samples(partial, Described(), true, "no memory")[0].DedicatedBytes.HasValue);
    }

    private static void Drivers(Action<string, bool> check)
    {
        var discrete = new GpuSample(.05, 0UL) { EngineUsage = .05, VendorId = GpuDriverReadings.Nvidia, Kind = GpuKind.Discrete, Luid = Nvidia };
        var read = GpuDriverReadings.Apply(discrete, 31, 42.5);
        var windows = GpuDriverReadings.Apply(discrete, 31, 42.5, 61, GpuUsageSource.Windows);
        var integrated = discrete with { VendorId = GpuDriverReadings.Amd, Kind = GpuKind.Integrated };
        check("GPU driver: applies usage/power/temp, honors Windows-source and power toggles, excludes integrated power, and clamps invalid values",
            read.Usage == .31 && read.EngineUsage == .05 && read.UsageSource is not null && read.DriverWatts == 42.5
            && GpuDriverReadings.Apply(discrete, null, null) == discrete && GpuDriverReadings.Apply(discrete, 250, null).Usage == 1
            && windows.Usage == .05 && windows.UsageSource is null && windows.DriverWatts == 42.5 && windows.DriverTemperature == 61
            && GpuDriverReadings.Apply(integrated, 12, 8).DriverWatts is null
            && GpuDriverReadings.Apply(discrete, null, null, 0).DriverTemperature is null && GpuDriverReadings.Apply(discrete, null, null, 900).DriverTemperature is null
            && GpuDriverReadings.Apply(discrete, 31, 42.5, 61, power: false) is { DriverWatts: null, Usage: .31, DriverTemperature: 61 });

        check("GPU driver: counter rate and PCI bus parsing",
            GpuDriverReadings.Rate(10, 100, 10.5, 101) == .5 && GpuDriverReadings.Rate(10, 100, 9, 101) is null && GpuDriverReadings.Rate(10, 100, 11, 100) is null
            && GpuDriverReadings.Bus("1:0.0") == 1 && GpuDriverReadings.Bus("10:2.1") == 10 && GpuDriverReadings.Bus(null) is null && GpuDriverReadings.Bus("x") is null);

        var gate = new GpuDriverGate();
        var idle = discrete with { EngineUsage = 0 };
        bool asleepFirst = !gate.Awake(idle, 0) && !gate.Awake(discrete with { NoReadings = true }, 0);
        bool awakeWindow = gate.Awake(discrete, 1) && gate.Awake(idle, 1 + GpuDriverGate.AwakeSeconds) && !gate.Awake(idle, 2 + GpuDriverGate.AwakeSeconds);
        gate.Awake(discrete, 50);
        gate.Keep([]);
        check("GPU driver gate: never wakes idle/unreadable adapters, stays awake for grace period, and forgets removed adapters",
            asleepFirst && awakeWindow && !gate.Awake(idle, 51));
    }

    private static List<GpuSample> Laptop(double nvidia3D = 30, double intel3D = 55, ulong nvidia = Nvidia, ulong intel = Intel)
    {
        var totals = new GpuCounters().Sum(
            [($"pid_1_{GpuReadings.LuidText(nvidia)}_phys_0_eng_0_engtype_3D", nvidia3D), ($"pid_2_{GpuReadings.LuidText(intel)}_phys_0_eng_0_engtype_3D", intel3D)], [], []);
        return GpuReadings.Samples(totals, Described(nvidia, intel), true, "");
    }

    private static void Choice(Action<string, bool> check)
    {
        bool steady = true;
        ulong shown = 0;
        foreach (var (n, i) in new[] { (0.0, 80.0), (90, 5), (1, 99), (0, 0) })
        {
            var gpu = GpuChoice.Auto(Laptop(n, i), shown)!;
            steady &= gpu.Luid == Nvidia; shown = gpu.Luid;
        }
        var integrated = GpuReadings.Samples(new GpuCounters().Sum([("pid_1_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D", 10),
            ("pid_1_luid_0x00000000_0x00000002_phys_0_eng_0_engtype_3D", 50)], [], []), new Dictionary<ulong, GpuAdapter>
        {
            [1] = new(1, "Intel(R) Arc(TM) Graphics", 0x8086, 1, 0, 128UL << 20, GpuKind.Integrated) { Key = "a" },
            [2] = new(2, "Microsoft Hyper-V Video", 0x1414, 2, 0, 0, GpuKind.Integrated) { Key = "b" }
        }, true, "");
        var first = GpuChoice.Auto(integrated, 0);
        var later = GpuReadings.Samples(new GpuCounters().Sum([("pid_1_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D", 90),
            ("pid_1_luid_0x00000000_0x00000002_phys_0_eng_0_engtype_3D", 1)], [], []), integrated.ToDictionary(s => s.Luid, s => new GpuAdapter(s.Luid, s.Name!, 0, 0, 0, 0, s.Kind) { Key = s.Key }), true, "");
        check("GPU auto: prefers largest discrete steadily, or sticks to initial busiest integrated, and handles empty list",
            steady && first?.Luid == 2 && GpuChoice.Auto(later, first!.Luid)?.Luid == 2
            && GpuChoice.Auto([new GpuSample(0, 0UL) { Luid = 1, Kind = GpuKind.Discrete, DedicatedTotal = 8 },
                new GpuSample(.9, 0UL) { Luid = 2, Kind = GpuKind.Discrete, DedicatedTotal = 24 }, new GpuSample(1, 0UL) { Luid = 3, Kind = GpuKind.Integrated }], 1)?.Luid == 2
            && GpuChoice.Auto([], 0) is null && GpuChoice.Resolve([], "10DE:28E0:3D6217AA", null, 0, out _) is null);

        const string IntelKey = "8086:A788:3D6217AA";
        var rebooted = Laptop(nvidia: 0x2A001, intel: 0x2A002);
        var both = Laptop();
        check("GPU choice: resolves saved adapter by key/LUID/name across reboots, falls back to auto when missing, and cycles Next",
            GpuChoice.Resolve(Laptop(90, 0), IntelKey, "Intel(R) UHD Graphics", Nvidia, out bool kept)?.Luid == Intel && !kept
            && GpuChoice.Saved(rebooted, IntelKey, null)?.Luid == 0x2A002
            && GpuChoice.Saved(both, GpuReadings.LuidText(Intel), null)?.Luid == Intel
            && GpuChoice.Saved(both, "8086:FFFF:00000000", "Intel(R) UHD Graphics")?.Luid == Intel
            && GpuChoice.Resolve(Laptop(0, 99), "1002:73BF:00000000", "AMD Radeon RX 6800 XT", 0, out bool missing)?.Luid == Nvidia && missing
            && GpuChoice.Resolve(Laptop(0, 99), null, null, 0, out bool automatic)?.Luid == Nvidia && automatic
            && GpuChoice.Next(both, both[0])?.Luid == Intel && GpuChoice.Next(both, both[1])?.Luid == Nvidia && GpuChoice.Next(both, new GpuSample(0, 0UL) { Luid = 42 })?.Luid == Nvidia);
    }

    private static void Settings(string root, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "gpu-choice");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "settings.json"), "{ \"AppVersion\": \"1.2.0\", \"MonitorMain\": 1 }");
        var store = new SettingsStore(folder, "1.2.0");
        var old = store.Load();
        old.MonitorGpu = "8086:A788:3D6217AA"; old.MonitorGpuName = "Intel(R) UHD Graphics";
        store.Save(old);
        var read = new SettingsStore(folder, "1.2.0").Load();
        var blank = new DeckSettings { MonitorGpu = "  ", MonitorGpuName = "Intel(R) UHD Graphics" };
        blank.Normalize();
        check("GPU settings: legacy files default to auto, explicit choice round-trips/copies, and blank normalizes to auto",
            old.MonitorMain == MonitorMain.Gpu && read.MonitorGpu == "8086:A788:3D6217AA" && read.MonitorGpuName == "Intel(R) UHD Graphics"
            && read.Copy() is { MonitorGpu: "8086:A788:3D6217AA", MonitorGpuName: "Intel(R) UHD Graphics" }
            && blank.MonitorGpu is null && blank.MonitorGpuName is null);
    }
}
