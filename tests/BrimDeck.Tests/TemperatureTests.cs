using BrimDeck.Core;

// The system monitor's temperatures: conversions, thermal zones & SteadyZones, drives, LUIDs, levels, and compact figures.
static class TemperatureTests
{
    public static void Run(Action<string, bool> check)
    {
        Conversions(check);
        Zones(check);
        Drives(check);
        Luids(check);
        Levels(check);
        Snapshots(check);
        Strip(check);
    }

    private static bool Near(double? value, double expected) => value is { } v && Math.Abs(v - expected) < 1e-9;

    private static void Conversions(Action<string, bool> check)
    {
        check("Temperatures: Kelvin/deci-Kelvin/deci-Celsius conversions and boundary plausibility",
            Near(Temperatures.FromKelvin(320.15), 47) && Near(Temperatures.FromDeciKelvin(3231.5), 50) && Near(Temperatures.FromDeciCelsius(473), 47.3)
            && Near(Temperatures.Plausible(Temperatures.Lowest), 1) && Near(Temperatures.Plausible(Temperatures.Highest), 125)
            && Temperatures.Format(47.3) == "47" && Temperatures.Format(47.5) == "48" && Temperatures.Format(99.96) == "100");
        check("Temperatures: zero, freezing, and implausible readings are rejected",
            Temperatures.FromDeciCelsius(0) is null && Temperatures.FromDeciCelsius(uint.MaxValue) is null
            && Temperatures.FromKelvin(0) is null && Temperatures.FromKelvin(273.15) is null && Temperatures.FromDeciKelvin(0) is null
            && Temperatures.Plausible(-273) is null && Temperatures.Plausible(200) is null
            && Temperatures.Plausible(double.NaN) is null && Temperatures.Plausible(double.PositiveInfinity) is null);
    }

    private static void Zones(Action<string, bool> check)
    {
        var hottest = Temperatures.Cpu([], [(@"\_TZ.TZ00", 300.15), (@"\_TZ.TZ01", 335.15)]);
        var named = Temperatures.Cpu([], [(@"\_TZ.TZ00", 345.15), (@"\_TZ.CPUZ", 330.15)]);
        var precise = Temperatures.Cpu([(@"\_TZ.TZ00", 3254.5)], [(@"\_TZ.TZ00", 325)]);
        var mixed = Temperatures.Cpu([(@"\_TZ.TZ00", 0)], [(@"\_TZ.TZ00", 320.15)]);
        var ties = Temperatures.Cpu([], [(@"\_TZ.TZ01", 320.15), (@"\_TZ.TZ00", 320.15)]);
        check("Thermal zones: prefers CPU-named, high-precision, hottest, deterministic tie-break, and rejects empty/zero zones",
            Temperatures.Cpu([], []) is null && Temperatures.Cpu([(@"\_TZ.TZ00", 0)], [(@"\_TZ.TZ00", 0)]) is null
            && Temperatures.Pick([]) is null && Temperatures.Zones([], []).Count == 0
            && hottest is { Zone: @"\_TZ.TZ01" } && Near(hottest?.Celsius, 62)
            && named is { Zone: @"\_TZ.CPUZ" } && Near(named?.Celsius, 57)
            && Near(precise?.Celsius, 52.3) && Near(mixed?.Celsius, 47) && ties is { Zone: @"\_TZ.TZ00" });

        // Fixed firmware zones never show until they move, and drop out after SteadySeconds without change.
        var steady = new SteadyZones();
        Dictionary<string, double> Read(double fixedZone, double moving) => new() { [@"\_TZ.TZ00"] = fixedZone, [@"\_TZ.TZ01"] = moving };
        check("Steady zones: hides unmoved zones, promotes moving zones, and drops zones stalled for ten minutes",
            steady.Choose(Read(27.8, 25), 0) is null
            && steady.Choose(Read(27.8, 25.1), 1) is { Zone: @"\_TZ.TZ01", Celsius: 25.1 }
            && steady.Choose(Read(27.8, 25.2), SteadyZones.SteadySeconds + 5) is { Zone: @"\_TZ.TZ01", Celsius: 25.2 }
            && steady.Choose(Read(28.1, 25.3), SteadyZones.SteadySeconds + 6) is { Zone: @"\_TZ.TZ00", Celsius: 28.1 }
            && steady.Choose(Read(28.1, 25.4), 2 * SteadyZones.SteadySeconds + 6) is { Zone: @"\_TZ.TZ01", Celsius: 25.4 });
        var only = new SteadyZones();
        only.Choose(new Dictionary<string, double> { [@"\_TZ.TZ00"] = 27.8 }, 0);
        check("Steady zones: fixed-only zone never shows and a returning zone restarts unmoved",
            only.Choose(new Dictionary<string, double> { [@"\_TZ.TZ00"] = 27.8 }, 10 * SteadyZones.SteadySeconds) is null
            && only.Choose(new Dictionary<string, double>(), 11 * SteadyZones.SteadySeconds) is null
            && only.Choose(new Dictionary<string, double> { [@"\_TZ.TZ00"] = 27.8 }, 11 * SteadyZones.SteadySeconds + 1) is null
            && only.Choose(new Dictionary<string, double> { [@"\_TZ.TZ00"] = 28 }, 11 * SteadyZones.SteadySeconds + 2) is { Celsius: 28 });
    }

    private static void Drives(Action<string, bool> check)
    {
        var nvme = Temperatures.Disk(" YMTC YMSS2ED06D25MC ", 44, 80, 85);
        check("Drives: trims name, rejects 0/-273 readings, and clears missing or inverted thresholds",
            nvme is { Name: "YMTC YMSS2ED06D25MC", Celsius: 44, Warning: 80, Critical: 85 }
            && Temperatures.Disk("SSD", 0, 80, 85) is null && Temperatures.Disk("SSD", -273, 0, 0) is null
            && Temperatures.Disk("SSD", 40, 0, -274) is { Warning: null, Critical: null }
            && Temperatures.Disk("SSD", 40, 90, 70) is { Warning: null, Critical: null });
    }

    private static void Luids(Action<string, bool> check)
    {
        check("Adapter LUID: parses low/high/sign-bit and rejects invalid formats",
            AdapterLuid.Parse("luid_0x00000000_0x00017550") == (0x17550u, 0)
            && AdapterLuid.Parse("luid_0x00000001_0x0000C5E2") == (0xC5E2u, 1)
            && AdapterLuid.Parse("luid_0xFFFFFFFF_0x00000001") == (1u, -1)
            && AdapterLuid.Parse(null) is null && AdapterLuid.Parse("") is null && AdapterLuid.Parse("luid_0x12") is null
            && AdapterLuid.Parse("pid_12_luid_0x0_0x1") is null && AdapterLuid.Parse("luid_0xZZ_0x01") is null && AdapterLuid.Parse("luid_00000000_00017550") is null);
    }

    private static void Levels(Action<string, bool> check)
    {
        check("Temperature levels: CPU, GPU, and disk thresholds (own, default, and single-threshold derivation)",
            Temperatures.OfCpu(84.9) == MemoryLevel.Normal && Temperatures.OfCpu(85) == MemoryLevel.Elevated && Temperatures.OfCpu(95) == MemoryLevel.Critical
            && Temperatures.OfGpu(79) == MemoryLevel.Normal && Temperatures.OfGpu(80) == MemoryLevel.Elevated && Temperatures.OfGpu(90) == MemoryLevel.Critical
            && Temperatures.OfDisk(new("SSD", 79, 80, 85)) == MemoryLevel.Normal && Temperatures.OfDisk(new("SSD", 80, 80, 85)) == MemoryLevel.Elevated && Temperatures.OfDisk(new("SSD", 85, 80, 85)) == MemoryLevel.Critical
            && Temperatures.OfDisk(new("SSD", 59)) == MemoryLevel.Normal && Temperatures.OfDisk(new("SSD", 60)) == MemoryLevel.Elevated && Temperatures.OfDisk(new("SSD", 70)) == MemoryLevel.Critical
            && Temperatures.OfDisk(new("SSD", 85, Warning: 80)) == MemoryLevel.Elevated && Temperatures.OfDisk(new("SSD", 90, Warning: 80)) == MemoryLevel.Critical && Temperatures.OfDisk(new("SSD", 75, Critical: 80)) == MemoryLevel.Elevated);
    }

    private static MonitorSnapshot Snapshot(double? cpu, double? gpu, bool gpuRead = true) =>
        MonitorSnapshot.Empty(8, "test") with
        {
            Cpu = new CpuSample([new CoreSample(0, 0, CoreTier.Unknown, 1, .2, Reading<double>.Unavailable(""), null)], Reading<double>.Unavailable("")) { Temperature = cpu },
            Gpu = gpuRead ? new GpuSample(.1, Reading<ulong>.Unavailable("")) { Temperature = gpu } : Reading<GpuSample>.Unavailable("no counters")
        };

    private static void Snapshots(Action<string, bool> check)
    {
        check("Ring temperatures: returns null when absent and reads CPU/GPU temperatures with their own levels",
            CompactFigures.Heat(CompactMonitorItems.Cpu, null) is null && CompactFigures.Heat(CompactMonitorItems.Cpu, Snapshot(null, null)) is null
            && CompactFigures.Heat(CompactMonitorItems.Gpu, MonitorSnapshot.Empty(4, "waiting")) is null && CompactFigures.Heat(CompactMonitorItems.Memory, Snapshot(60, 60)) is null
            && CompactFigures.Heat(CompactMonitorItems.Cpu, Snapshot(61, null, gpuRead: false)) is { Celsius: 61, Level: MemoryLevel.Normal }
            && CompactFigures.Heat(CompactMonitorItems.Gpu, Snapshot(null, 47.3)) is { Celsius: 47.3 }
            && CompactFigures.Heat(CompactMonitorItems.Cpu, Snapshot(96, 40)) is { Level: MemoryLevel.Critical }
            && CompactFigures.Heat(CompactMonitorItems.Gpu, Snapshot(96, 82)) is { Level: MemoryLevel.Elevated });
    }

    private static void Strip(Action<string, bool> check)
    {
        const CompactMonitorItems Temperature = CompactMonitorItems.Temperature, Cpu = CompactMonitorItems.Cpu, Gpu = CompactMonitorItems.Gpu, Storage_ = CompactMonitorItems.Storage;
        var settings = SettingsMigrations.Read("""{"AppVersion":"1.2.0","CompactReadings":[{"Item":64,"Visible":true},{"Item":2,"Visible":true}]}""");
        check("Compact temperature migration: legacy standalone item 64 is dropped while remaining order stays",
            settings.CompactReadings.All(r => r.Item != Temperature) && settings.CompactReadings[0] is { Item: Cpu, Visible: true }
            && CompactMonitor.Visible(settings.CompactReadings) == Cpu);

        var saved = SettingsMigrations.Read("""{"AppVersion":"1.2.0","CompactReadings":[{"Item":2,"Figures":["Temperature","Usage"]},{"Item":4,"Figures":["Temperature"]}]}""");
        var copy = saved.CompactReadings.Single(r => r.Item == Cpu).Copy();
        copy.Figures!.Clear();
        var inLine = SettingsMigrations.Read("""{"AppVersion":"1.2.0","CompactReadings":[{"Item":2,"FiguresInLine":true},{"Item":4,"FiguresInLine":true},{"Item":128}]}""");
        check("Compact figures: eligible items, normalization, deep copy, FiguresInLine, and MonitorTemperatures setting",
            CompactFigures.Has(Cpu) && CompactFigures.Has(Gpu) && CompactFigures.Has(Storage_) && !CompactFigures.Has(CompactMonitorItems.Memory)
            && CompactFigures.Of(new CompactReading { Item = Cpu }).SequenceEqual([CompactFigures.Usage])
            && CompactFigures.Normalize(Gpu, ["temperature", "Usage", "x", null, "Temperature"])!.SequenceEqual([CompactFigures.Usage, CompactFigures.Temperature])
            && CompactFigures.Normalize(Cpu, ["x"]) is null && CompactFigures.Normalize(CompactMonitorItems.Memory, ["Temperature"]) is null
            && saved.CompactReadings.Single(r => r.Item == Cpu).Figures!.SequenceEqual([CompactFigures.Usage, CompactFigures.Temperature])
            && saved.CompactReadings.Single(r => r.Item == CompactMonitorItems.Memory).Figures is null
            && inLine.CompactReadings.Single(r => r.Item == Cpu).FiguresInLine && !inLine.CompactReadings.Single(r => r.Item == CompactMonitorItems.Memory).FiguresInLine
            && !inLine.CompactReadings.Single(r => r.Item == Storage_).FiguresInLine
            && SettingsMigrations.Read("""{"AppVersion":"1.2.0","MonitorTemperatures":true}""").MonitorTemperatures);
    }
}
