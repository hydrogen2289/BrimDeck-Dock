using BrimDeck.Core;

// Machine power and battery: PowerResolver, counter parsing, multi-package rules, BatteryModel, admission, settings, layout, theme contrast and table formatting.
static class PowerTests
{
    private static Reading<double> W(double watts) => watts;
    private static Reading<double> None_(string why = "none") => Reading<double>.Unavailable(why);
    private static BatteryCell Cell(double remaining, double full, double design, double? rate = null, bool charging = false, bool discharging = false)
        => new("b", remaining, full, design, rate, charging, discharging);

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Resolver(check);
            CountersAndPackages(check);
            MissingPackageText(check);
            Batteries(check);
            AdmissionAndReadings(check);
            Looks(check);
            Texts(check);
        }
        finally { Loc.Use(language); }
    }

    private static void Resolver(Action<string, bool> check)
    {
        var desktop = PowerResolver.Resolve(new PowerInputs { Cpu = W(42.5), Gpus = [new GpuPowerInput("NVIDIA GeForce RTX 4070", W(118.2))] });
        var none = PowerResolver.Resolve(new PowerInputs { NoSourceReason = "no meter" });
        var metered = PowerResolver.Resolve(new PowerInputs { SystemMeter = W(95.5), BatteryDischarge = W(30), Cpu = W(40) });
        var discharging = PowerResolver.Resolve(new PowerInputs { BatteryDischarge = W(23.4), Cpu = W(9.1) });
        check("Power resolver: source precedence (system meter > battery discharge > component estimate) and missing reason",
            desktop.TryGet(out var sum) && Math.Abs(sum.Watts - 160.7) < 1e-9 && sum.Estimated && sum.Source == PowerSource.Components && sum.Parts.Count == 2
            && !none.HasValue && none.Reason == "no meter"
            && metered.TryGet(out var m) && m.Watts == 95.5 && !m.Estimated && m.Source == PowerSource.SystemMeter
            && discharging.TryGet(out var d) && d.Watts == 23.4 && d.Origin == PowerOrigin.Measured && d.Source == PowerSource.Battery && d.Parts.Count == 1);

        // System meter below CPU + discrete GPU board (e.g. PSYS/ACPI omitting GPU rail) falls back to component sum.
        var underGpu = PowerResolver.Resolve(new PowerInputs { SystemMeter = W(53), Cpu = W(12), Gpus = [new GpuPowerInput("NVIDIA GeForce RTX 4060 Ti", W(159.6))] });
        var midLoad = PowerResolver.Resolve(new PowerInputs { SystemMeter = W(60), Cpu = W(15), Gpus = [new GpuPowerInput("GPU", W(50))] });
        check("Power resolver: under-reading system meter falls back to component sum while adequate meter wins",
            underGpu.TryGet(out var ug) && ug.Estimated && ug.Source == PowerSource.Components && Math.Abs(ug.Watts - 171.6) < 1e-9
            && midLoad.TryGet(out var mid) && mid.Estimated && mid.Source == PowerSource.Components && Math.Abs(mid.Watts - 65) < 1e-9
            && PowerResolver.Resolve(new PowerInputs { SystemMeter = W(220), Cpu = W(15), Gpus = [new GpuPowerInput("GPU", W(160))] }).OrDefault is { Source: PowerSource.SystemMeter, Watts: 220 });

        var idle = PowerResolver.Resolve(new PowerInputs { Cpu = W(18), Gpus = [new GpuPowerInput("NVIDIA RTX 4060", None_("空闲，未读取"))] });
        check("Power resolver: ignores NaN/negative/absurd values, excludes sleeping GPU with reason, and skips zero memory meter",
            !PowerResolver.Resolve(new PowerInputs { Cpu = W(double.NaN), SystemMeter = W(-4), BatteryDischarge = W(99999) }).HasValue
            && idle.TryGet(out var i) && i.Watts == 18 && i.Missing.Count == 1 && i.Missing[0].Contains("空闲")
            && PowerResolver.Resolve(new PowerInputs { Cpu = W(10), Memory = W(3) }).OrDefault is { Watts: 13 }
            && PowerResolver.Resolve(new PowerInputs { Cpu = W(10), Memory = W(0) }).OrDefault is { Watts: 10, Parts.Count: 1 });

        (string, double?)[] twins = [("NVIDIA RTX 4090", 210.5), ("NVIDIA RTX 4090", 198.2)];
        (string, double?)[] single = [("NVIDIA RTX 4090", 210.0)];
        (string, double?)[] mixed = [("NVIDIA GeForce RTX 4060 Laptop GPU", 14.5), ("NVIDIA T400", null)];
        check("Power PickGpu: matches identical cards by order without double-counting, falls back to single NVIDIA entry, and rejects null/absurd",
            PowerResolver.PickGpu(twins, "NVIDIA RTX 4090", 0).OrDefault == 210.5 && PowerResolver.PickGpu(twins, "NVIDIA RTX 4090", 1).OrDefault == 198.2
            && !PowerResolver.PickGpu(twins, "NVIDIA RTX 4090", 2).HasValue && !PowerResolver.PickGpu(single, "NVIDIA RTX 4090", 1).HasValue
            && PowerResolver.PickGpu(mixed, "NVIDIA GeForce RTX 4060 Laptop GPU", 0).OrDefault == 14.5 && !PowerResolver.PickGpu(mixed, "NVIDIA T400", 0).HasValue
            && PowerResolver.PickGpu([("NVIDIA GPU", 9.0)], "NVIDIA RTX 3050 Laptop", 0).OrDefault == 9.0
            && !PowerResolver.PickGpu([("NVIDIA GPU", 9.0)], "NVIDIA RTX 3050 Laptop", 1).HasValue
            && !PowerResolver.PickGpu([("NVIDIA X", 99999.0)], "NVIDIA X", 0).HasValue);

        var window = new PowerStats(3);
        window.Add(90, 0); window.Add(12, 2); window.Add(double.NaN, 3); window.Add(18, 4); window.Add(15, 6);
        var twoCards = new PowerSample(80, PowerOrigin.Estimated, PowerSource.Components, [new("cpu", "CPU", 20, "RAPL"), new("gpu", "A", 25, "x"), new("gpu", "B", 35, "x")]);
        var trail = new PowerTrail(3);
        foreach (var (watts, at) in new[] { (10.0, 1.0), (30, 2), (double.NaN, 3), (20, 4), (15, 5) }) trail.Add(watts, at);
        var track = trail.Track(9);
        trail.Clear();
        check("Power helpers: RestartDue, rolling PowerStats, PartWatts summing, and PowerTrail tracking/clear",
            !PowerResolver.RestartDue(true, 10, 0) && PowerResolver.RestartDue(true, PowerResolver.RestartSeconds, 0) && !PowerResolver.RestartDue(false, 1000, 0)
            && window.Summary(6) is { Count: 3, Peak: 18, Average: 15 }
            && PowerResolver.PartWatts(twoCards, "cpu") == 20 && PowerResolver.PartWatts(twoCards, "gpu") == 60 && PowerResolver.PartWatts(twoCards with { Parts = [] }, "gpu") is null
            && track.History.SequenceEqual([30.0, 20, 15]) && track.Summary is { Peak: 30, Count: 3, Seconds: 8 } && Math.Abs(track.Summary.Average - 65.0 / 3) < 1e-9
            && trail.Track(10) == PowerTrack.None);
    }

    private static void CountersAndPackages(Action<string, bool> check)
    {
        var single = PowerResolver.FromCounters([("RAPL_Package0_PKG", 55_089.2), ("RAPL_Package0_PP0", 43_764.3), ("RAPL_Package0_DRAM", 0), ("_Total", 0)], []);
        var two = PowerResolver.FromCounters([("RAPL_Package0_PKG", 100_000), ("RAPL_Package1_PKG", 90_000), ("RAPL_Package0_DRAM", 12_000), ("RAPL_Package1_DRAM", 11_000)], [], 2);
        var partial = PowerResolver.FromCounters([("RAPL_Package0_PKG", 100_000)], [], 2);
        var platform = PowerResolver.FromCounters([("Battery rail", 12_000), ("Board", 8_000), ("_Total", 20_000), ("RAPL_Package0_PKG", 30_000)], [("Power Meter (0)", 5_000), ("_Total", 5_000)]);
        var empty = PowerResolver.FromCounters([], []);
        var broken = PowerResolver.FromCounters([("RAPL_Package0_PKG", double.NaN), ("RAPL_Package0_DRAM", -5)], []);
        check("Counters: RAPL PKG/DRAM multi-socket sum, partial-package rejection, ACPI/non-RAPL/PSYS system meters, and empty/broken guards",
            single.Cpu.TryGet(out var pkg) && Math.Abs(pkg - 55.0892) < 1e-4 && single.Memory.OrDefault == 0 && !single.System.HasValue
            && two.Cpu.OrDefault == 190 && two.Memory.OrDefault == 23 && !partial.Cpu.HasValue && partial.Cpu.Reason.Length > 0
            && platform.System.OrDefault == 5 && platform.Cpu.OrDefault == 30
            && PowerResolver.FromCounters([("Battery rail", 12_000), ("Board", 8_000), ("_Total", 20_000)], []).System.OrDefault == 20
            && PowerResolver.FromCounters([("RAPL_Package0_PSYS", 70_000), ("RAPL_Package0_PKG", 30_000)], []) is { } psys && psys.System.OrDefault == 70 && psys.Cpu.OrDefault == 30
            && !empty.System.HasValue && !empty.Cpu.HasValue && !broken.Cpu.HasValue && !broken.Memory.HasValue);

        // Multi-package machine never substitutes single-package sensor watts for full processor power.
        var counters = Reading<double>.Of(121.5);
        var memory = Reading<double>.Of(24.0);
        var multi = PowerResolver.PackagePower(counters, memory, 2, 60.7, 12.0);
        var one = PowerResolver.PackagePower(counters, memory, 1, 60.7, 12.0);
        var sensorOnly = PowerResolver.PackagePower(Reading<double>.Unavailable("no pkg"), Reading<double>.Unavailable("no dram"), 1, 60.7, 12.0);
        var missing = PowerResolver.PackagePower(Reading<double>.Unavailable("no pkg"), Reading<double>.Unavailable("no dram"), 2, 60.7, 12.0);
        check("PackagePower: single-package prefers sensor CPU and counter memory; multi-package uses counters only",
            multi.Cpu.OrDefault == 121.5 && multi.Memory.OrDefault == 24
            && one.Cpu.OrDefault == 60.7 && one.Memory.OrDefault == 24
            && sensorOnly.Cpu.OrDefault == 60.7 && sensorOnly.Memory.OrDefault == 12
            && !missing.Cpu.HasValue && !missing.Memory.HasValue && missing.Cpu.Reason == "no pkg");
    }

    // Regression: multi-socket incomplete CPU package keeps CPU column as "—" and explains partial estimate until complete.
    private static void MissingPackageText(Action<string, bool> check)
    {
        var counters = PowerResolver.FromCounters([("RAPL_Package0_PKG", 60_000)], [], 2);
        var inputs = new PowerInputs { Cpu = counters.Cpu, ProcessorPackages = 2, Gpus = [new("GPU", 40)] };
        PowerTable Table(PowerInputs sample) => PowerText.Table(PowerResolver.Resolve(sample), null, PowerTrack.None, PowerTrack.None)!;
        var partial = Table(inputs);
        var memory = Table(inputs with { Memory = 8, Gpus = [] });
        var measured = Table(inputs with { SystemMeter = 180 });
        var none = PowerResolver.Resolve(inputs with { Gpus = [] });
        var recovered = Table(inputs with { Cpu = 110 });
        check("Power table: incomplete multi-socket CPU shows placeholder and partial-source notes, clearing once complete",
            partial.Columns.SequenceEqual(["整机", "CPU", "GPU"]) && partial.Rows[0].Cells.SequenceEqual(["40.0 W", "—", "40.0 W"]) && !partial.Sum && partial.Notes.Count == 2
            && memory.Columns.SequenceEqual(["整机", "CPU"]) && memory.Notes.Any(n => n.Contains("内存"))
            && measured.Rows[0].Cells.SequenceEqual(["180 W", "—", "40.0 W"]) && !none.HasValue && PowerText.NoPower(none.Reason).Length > 0
            && recovered.Sum && recovered.Rows[0].Cells.SequenceEqual(["150 W", "110 W", "40.0 W"]));
    }

    private static void Batteries(Action<string, bool> check)
    {
        var empty = BatteryModel.Build(new BatteryInputs([]));
        var onBattery = BatteryModel.Build(new BatteryInputs([Cell(40_000, 60_000, 66_000, -23_400, discharging: true)], AcOnline: false, WindowsRemaining: TimeSpan.FromMinutes(110)));
        var computed = BatteryModel.Build(new BatteryInputs([Cell(40_000, 60_000, 66_000, -20_000, discharging: true)], AcOnline: false)).OrDefault!;
        var plugged = BatteryModel.Build(new BatteryInputs([Cell(40_000, 60_000, 66_000, 31_000, charging: true)], AcOnline: true)).OrDefault!;
        check("Battery: desktop unavailable, discharging (Windows vs computed time, health), and charging time-to-full",
            !empty.HasValue && empty.Reason == BatteryModel.NoBattery
            && onBattery.TryGet(out var b) && Math.Abs(b.Percent - 66.667) < .01 && b.State == BatteryState.Discharging && Math.Abs(b.Watts - 23.4) < 1e-9
            && b.TimeLeft == TimeSpan.FromMinutes(110) && b.Health is { } h && Math.Abs(h - 60_000.0 / 66_000) < 1e-9
            && computed.TimeLeft is { } left && Math.Abs(left.TotalHours - 2) < 1e-9
            && plugged.State == BatteryState.Charging && plugged.TimeLeft is null && plugged.TimeToFull is { } toFull && Math.Abs(toFull.TotalHours - 20.0 / 31) < 1e-9);

        var limited = BatteryModel.Build(new BatteryInputs([Cell(48_000, 60_000, 66_000, 0)], AcOnline: true)).OrDefault!;
        check("Battery: full vs charge-limited PluggedIn, noise-floor idle rate, >2-day cap, and health clamped at 100%",
            BatteryModel.Build(new BatteryInputs([Cell(59_000, 60_000, 66_000, 0)], AcOnline: true)).OrDefault is { State: BatteryState.Full }
            && limited is { State: BatteryState.PluggedIn, TimeToFull: null, TimeLeft: null, HasRate: false }
            && BatteryModel.Build(new BatteryInputs([Cell(30_000, 60_000, 66_000, -300)], AcOnline: false)).OrDefault is { TimeLeft: null, HasRate: false, State: BatteryState.Discharging }
            && BatteryModel.Build(new BatteryInputs([Cell(50_000, 60_000, 66_000, -600, discharging: true)], AcOnline: false)).OrDefault is { TimeLeft: null }
            && BatteryModel.Build(new BatteryInputs([Cell(50_000, 70_000, 66_000, 0)], AcOnline: true)).OrDefault is { Health: 1 });

        var two = BatteryModel.Build(new BatteryInputs([Cell(15_000, 30_000, 33_000, -4_000, discharging: true), Cell(60_000, 60_000, 66_000, -6_000, discharging: true)], AcOnline: false)).OrDefault!;
        var partialInputs = new BatteryInputs([new BatteryCell("a", 20_000, 40_000, 50_000, -10_000, Discharging: true), new BatteryCell("b", 20_000, 40_000, null, null, Discharging: true)], AcOnline: false);
        var partial = BatteryModel.Build(partialInputs).OrDefault!;
        check("Battery: multi-battery weighted totals and missing-cell-rate/design guard",
            two.Count == 2 && Math.Abs(two.Percent - 83.333) < .01 && Math.Abs(two.Watts - 10) < 1e-9 && two.TimeLeft is { } both && Math.Abs(both.TotalHours - 7.5) < 1e-9
            && partial.Health is null && partial.DesignWh is null && !partial.HasRate && partial.TimeLeft is null && Math.Abs(partial.Percent - 50) < 1e-9
            && !BatteryModel.Discharge(partialInputs, BatteryModel.Build(partialInputs)).HasValue
            && BatteryModel.Build(partialInputs with { WindowsRemaining = TimeSpan.FromMinutes(200) }).OrDefault is { TimeLeft: { TotalMinutes: 200 } });

        var bare = BatteryModel.Build(new BatteryInputs([new BatteryCell("system", null, null, null, null)], AcOnline: false, WindowsPercent: 55)).OrDefault!;
        var flagged = BatteryModel.Build(new BatteryInputs([new BatteryCell("system", null, null, null, null, false, true)], AcOnline: false, WindowsPercent: 40, WindowsRemaining: TimeSpan.FromMinutes(90))).OrDefault!;
        var charging = BatteryModel.Build(new BatteryInputs([new BatteryCell("system", null, null, null, null, true, false)], AcOnline: true, WindowsPercent: 40)).OrDefault!;
        var inputs = new BatteryInputs([Cell(40_000, 60_000, 66_000, -23_400, discharging: true)], AcOnline: false);
        var weak = new BatteryInputs([Cell(40_000, 60_000, 66_000, -23_400, discharging: true)], AcOnline: true);
        check("Battery: percent-only fallback, discharge-only-off-AC rule, low-charge alert, and power mode GUIDs",
            Math.Abs(bare.Percent - 55) < 1e-9 && bare.Health is null && !BatteryModel.Build(new BatteryInputs([new BatteryCell("system", null, null, null, null)])).HasValue
            && flagged is { State: BatteryState.Discharging } && flagged.TimeLeft == TimeSpan.FromMinutes(90) && charging.State == BatteryState.Charging
            && BatteryModel.Discharge(inputs, BatteryModel.Build(inputs)).OrDefault is { } w && Math.Abs(w - 23.4) < 1e-9
            && !BatteryModel.Discharge(new BatteryInputs([Cell(40_000, 60_000, 66_000, 31_000, charging: true)], AcOnline: true), plugged.AsReading()).HasValue
            && !BatteryModel.Discharge(weak, BatteryModel.Build(weak)).HasValue
            && BatteryModel.Level(new BatterySample(5, BatteryState.Discharging, 1), 15) == MemoryLevel.Critical
            && BatteryModel.Level(new BatterySample(5, BatteryState.Charging, 1), 15) == MemoryLevel.Normal
            && BatteryModel.ModeOf(Guid.Parse("961cc777-2547-4f9d-8174-7d86181b8a7a")) == PowerMode.BestEfficiency && BatteryModel.ModeOf(Guid.Empty) == PowerMode.Balanced
            && BatteryModel.ModeOf(Guid.Parse("ded574b5-45a0-4f42-8737-46345c09c238")) == PowerMode.BestPerformance
            && BatteryModel.ModeOf(Guid.Parse("3af9b8d9-7c97-431d-ad78-34a8bfea439f")) == PowerMode.BetterPerformance && BatteryModel.ModeOf(Guid.NewGuid()) == PowerMode.Unknown);
    }

    private static Reading<BatterySample> AsReading(this BatterySample sample) => sample;

    private static void AdmissionAndReadings(Action<string, bool> check)
    {
        var all = CompactMonitor.Normalize(null);
        foreach (var reading in all) reading.Visible = reading.Item is CompactMonitorItems.Power or CompactMonitorItems.Charge;
        var admission = new StripAdmission();
        const CompactMonitorItems Both = CompactMonitorItems.Power | CompactMonitorItems.Charge;
        bool awaitsOk = admission.Awaits(all, null, SensorStates.Unknown) && !admission.Awaits(all, null, SensorStates.Unknown with { Power = SensorState.None, Charge = SensorState.None });
        var snapshot = MonitorSnapshot.Empty(4, "t") with { Power = new PowerSample(30, PowerOrigin.Estimated, PowerSource.Components, []) };
        var (hidden1, arriving1) = admission.Update(snapshot, all, SensorStates.Unknown);
        var (hidden2, arriving2) = admission.Update(snapshot with { Battery = new BatterySample(80, BatteryState.Discharging, 1) }, all, SensorStates.Unknown);
        var (hidden3, _) = admission.Update(null, all, SensorStates.Unknown with { Power = SensorState.None, Charge = SensorState.None });
        check("Power/Charge strip admission: awaits hardware, joins independently on first figure, and leaves when None",
            awaitsOk && (hidden1 & Both) == CompactMonitorItems.Charge && arriving1 == CompactMonitorItems.Power
            && (hidden2 & Both) == CompactMonitorItems.None && arriving2 == CompactMonitorItems.Charge && (hidden3 & Both) == Both);

        var table = CompactMonitor.Normalize(null);
        var saved = CompactMonitor.Normalize(table.Where(reading => reading.Item != CompactMonitorItems.Power && reading.Item != CompactMonitorItems.Charge));
        var settings = new DeckSettings();
        settings.CompactReadings.First(reading => reading.Item == CompactMonitorItems.Power).Visible = true;
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck-Tests-power-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        DeckSettings copy;
        try { var store = new SettingsStore(folder); store.Save(settings); copy = new SettingsStore(folder).Load(); }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        check("Power/Charge readings: pre-power tables add them hidden, visibility round-trips, and layout adapts power lines",
            saved.Count == table.Count && saved.Where(reading => reading.Item is CompactMonitorItems.Power or CompactMonitorItems.Charge).All(reading => !reading.Visible)
            && copy.CompactReadings.First(reading => reading.Item == CompactMonitorItems.Power).Visible && (CompactMonitor.Shown(copy.CompactReadings) & CompactMonitorItems.Power) != 0 && copy.MonitorPower
            && MonitorLayout.For(700, 400, true, 2, power: 2).PowerLines == 2 && MonitorLayout.For(620, 100, true, 2, power: 2).PowerLines == 0);
    }

    // Power gauge colors have enough contrast against the surface, including in high contrast mode.
    private static void Looks(Action<string, bool> check)
    {
        var palettes = ThemeCoverageTests.Palettes().ToList();
        check("Look: high contrast draws with text colors only", PowerLooks.HighContrast.References.All(name => name == "textPrimary") && PowerLooks.For(palettes[0].Palette, highContrast: true) == PowerLooks.HighContrast);

        var failures = new List<string>();
        foreach (var (id, palette) in palettes)
        {
            var look = PowerLooks.For(palette, id.StartsWith("high-contrast", StringComparison.Ordinal));
            foreach (var name in look.References)
            {
                bool token = PowerLook.Tokens.Contains(name);
                if (!token && !PowerLook.Roles.Contains(name)) { failures.Add($"{id}: unknown color {name}"); continue; }
                if (!token) continue;
                if (!palette.Colors.ContainsKey(name)) { failures.Add($"{id}: no token {name}"); continue; }
                double ratio = ThemeCoverageTests.Contrast(palette, name, ["surface"]);
                if (ratio < 3 - .005) failures.Add($"{id}: {name} {ratio:0.00} < 3");
            }
        }
        check("Look: every color a look takes from a theme reads on that theme" + (failures.Count > 0 ? ": " + string.Join("; ", failures) : ""), failures.Count == 0);
    }

    private static void Texts(Action<string, bool> check)
    {
        PowerPart[] parts = [new("cpu", "CPU", 9.1, "RAPL"), new("gpu", "GPU", 7.9, PowerResolver.GpuSource)];
        var estimate = PowerText.Table(Reading<PowerSample>.Of(new PowerSample(17.0, PowerOrigin.Estimated, PowerSource.Components, parts)), null, PowerTrack.None, PowerTrack.None)!;
        var measured = PowerText.Table(Reading<PowerSample>.Of(new PowerSample(23.4, PowerOrigin.Measured, PowerSource.Battery, [parts[0]])), null, PowerTrack.None, PowerTrack.None)!;
        check("Power table: estimated sum shows components, measured omits missing GPU, and unavailable returns null",
            estimate.Sum && estimate.Rows[0].Cells.SequenceEqual(["17.0 W", "9.1 W", "7.9 W"])
            && !measured.Sum && measured.Rows[0].Cells.SequenceEqual(["23.4 W", "9.1 W"])
            && PowerText.Table(Reading<PowerSample>.Unavailable("missing"), null, PowerTrack.None, PowerTrack.None) is null);
        check("Power format: device estimates in hours of use, never days",
            PowerFormat.UseHours(TimeSpan.FromMinutes(192)) == "3 小时 12 分" && PowerFormat.UseHours(TimeSpan.FromMinutes(12)) == "12 分钟"
            && PowerFormat.UseHours(TimeSpan.FromHours(81.2)) == "81 小时" && PowerFormat.UseHours(TimeSpan.FromHours(36.5)) == "37 小时"
            && PowerFormat.UseHours(TimeSpan.FromDays(1)) == "24 小时" && PowerFormat.Duration(TimeSpan.FromHours(36)) == "36 小时");
    }
}
