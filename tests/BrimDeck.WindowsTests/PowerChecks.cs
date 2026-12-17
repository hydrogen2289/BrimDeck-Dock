using System.Diagnostics;
using BrimDeck.Core;
using BrimDeck.Native;

// Machine power and battery smoke checks (read-only): battery plausibility, nvidia-smi lifecycle, multi-package guard, and idle-GPU safety.
internal static class PowerChecks
{
    public static void Run(Action<string, bool> check)
    {
        Battery(check);
        Power(check);
    }

    private static void Battery(Action<string, bool> check)
    {
        var provider = new BatteryProvider();
        bool unknownBefore = provider.State == SensorState.Unknown;
        var (inputs, sample) = provider.Sample();
        bool system = BatteryProvider.SystemHasBattery;
        Console.WriteLine(sample.TryGet(out var b)
            ? $"  battery {b.Percent:0.0}% {b.State}, rate {b.Watts:0.0} W{(b.HasRate ? "" : " (none)")}, left {b.TimeLeft}, to full {b.TimeToFull}, health {(b.Health is { } h ? h.ToString("0.00") : "?")}, {b.Count} battery(ies), mode {b.Mode}, saver {b.BatterySaver}, mains {b.AcOnline}"
            : $"  battery: none ({sample.Reason}); system says battery: {system}");
        check("battery: transitions from Unknown, agrees with system presence, and explains absence",
            unknownBefore && (sample.HasValue == system || !system && provider.State == SensorState.None)
            && provider.State is SensorState.Found or SensorState.None && (sample.HasValue || sample.Reason.Length > 0));
        if (b is null) return;
        check("battery: percent, health, capacities, state-matched times, and cells are plausible",
            b.Percent is >= 0 and <= 100 && b.Health is null or (>= 0 and <= 1)
            && b.FullWh is null or (> 0 and < 2000) && b.RemainingWh is null or (>= 0 and < 2000)
            && (b.TimeLeft is null || b.State == BatteryState.Discharging) && (b.TimeToFull is null || b.State == BatteryState.Charging)
            && inputs.Cells.Count > 0);
    }

    // The NVIDIA helper (nvidia-smi) runs only while an adapter works and power is wanted, and backs off after external termination.
    private static void Helper(List<GpuSample> adapters, Reading<double> discharge, bool battery, Action<string, bool> check)
    {
        int self = Environment.ProcessId;
        List<int> Own() => [.. ProcessSnapshot.Read().Where(entry => entry.Value.Parent == self
            && string.Equals(entry.Value.File, "nvidia-smi.exe", StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Key)];
        int Running() => Own().Count;
        using var pdh = new PdhQuery();
        using var provider = new PowerProvider(pdh, () => { });
        var idle = adapters.Select(adapter => adapter with { Usage = 0, EngineUsage = 0 }).ToList();
        double clock = 200;
        for (int i = 0; i < 3; i++) { provider.Sample(provider.Prepare(true), true, clock++, idle, discharge, battery); Thread.Sleep(300); }
        bool idleQuiet = Running() == 0;
        bool Started()
        {
            var waited = Stopwatch.StartNew();
            do { provider.Sample(provider.Prepare(true), true, clock++, adapters, discharge, battery); Thread.Sleep(500); }
            while (Running() != 1 && waited.ElapsedMilliseconds < 8000);
            return Running() == 1;
        }
        check("power helper: stays off while NVIDIA adapter is idle and starts when busy", idleQuiet && Started());

        foreach (var id in Own()) { using var process = Process.GetProcessById(id); process.Kill(); process.WaitForExit(2000); }
        Thread.Sleep(300);
        bool killed = Running() == 0;
        provider.Sample(provider.Prepare(true), true, clock + 5, adapters, discharge, battery);
        Thread.Sleep(300);
        bool backedOff = Running() == 0;
        clock += PowerResolver.RestartSeconds + 5;
        check("power helper: respects restart interval after external kill", killed && backedOff && Started());

        provider.Sample(provider.Prepare(false), false, clock++, adapters, discharge, battery);
        Thread.Sleep(500);
        bool stoppedUnwanted = Running() == 0;
        for (int i = 0; i < 2; i++) { provider.Sample(provider.Prepare(true), true, clock++, adapters, discharge, battery); Thread.Sleep(300); }
        provider.Sample(provider.Prepare(true), true, clock += 20, idle, discharge, battery);
        Thread.Sleep(500);
        check("power helper: stops when unwanted or after adapter goes idle", stoppedUnwanted && Running() == 0);
    }

    private static void Power(Action<string, bool> check)
    {
        using var pdh = new PdhQuery();
        using var provider = new PowerProvider(pdh, () => { });
        bool unknownBefore = provider.State == SensorState.Unknown;
        Console.WriteLine($"  packages: {ProcessorPackages.Count}");
        using var coldPower = new PowerProvider(null, () => { });
        check("power: starts Unknown, detects >=1 processor package, and rejects single-package sensor figure on multi-package machines",
            unknownBefore && ProcessorPackages.Count >= 1
            && !coldPower.Sample(false, true, 1, [], default, false, packages: 2, processorWatts: 55).HasValue
            && coldPower.Sample(false, true, 1, [], default, false, packages: 1, processorWatts: 55).OrDefault is { Watts: 55 });

        var battery = new BatteryProvider();
        var (inputs, sample) = battery.Sample();
        var discharge = BatteryModel.Discharge(inputs, sample);
        var adapters = GpuAdapters.Read().Adapters.Values.Where(adapter => !adapter.Software && adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            .Select(adapter => new GpuSample(.5, Reading<ulong>.Unavailable("")) { Name = adapter.Name, EngineUsage = .5 }).ToList();
        bool quietUnwanted = !provider.Sample(provider.Prepare(false), false, 0, adapters, discharge, sample.HasValue).HasValue;
        provider.Sample(provider.Prepare(true), true, 1, adapters, discharge, sample.HasValue);
        Thread.Sleep(1100);
        provider.Sample(provider.Prepare(true), true, 2, adapters, discharge, sample.HasValue);
        Thread.Sleep(1100);
        var read = provider.Sample(provider.Prepare(true), true, 3, adapters, discharge, sample.HasValue);
        Console.WriteLine(read.TryGet(out var power)
            ? $"  power {power.Watts:0.0} W {power.Origin} from {power.Source}: {string.Join(", ", power.Parts.Select(part => $"{part.Name} {part.Watts:0.0} W ({part.Source})"))}{(power.Missing.Count > 0 ? "; missing: " + string.Join("; ", power.Missing) : "")}"
            : $"  power: none ({read.Reason})");
        bool plausible = read.TryGet(out var p)
            ? PowerResolver.Plausible(p.Watts) && p.Watts > 0 && p.Estimated == (p.Source == PowerSource.Components)
                && p.Parts.All(part => PowerResolver.Plausible(part.Watts) && part.Name.Length > 0 && part.Source.Length > 0)
                && (adapters.Count == 0 || p.Parts.Any(part => part.Source == PowerResolver.GpuSource) || p.Missing.Count > 0)
                && provider.State == SensorState.Found
            : read.Reason.Length > 0 && provider.State != SensorState.Found;
        bool stopsUnwanted = !provider.Sample(provider.Prepare(false), false, 4, [], discharge, false).HasValue;
        check("power: silent when unwanted, plausible with valid parts/state when wanted, and clears when disabled",
            quietUnwanted && plausible && stopsUnwanted);

        if (adapters.Count > 0) Helper(adapters, discharge, sample.HasValue, check);

        var idle = adapters.Select(adapter => adapter with { Usage = 0, EngineUsage = 0 }).ToList();
        using var coldPdh = new PdhQuery();
        using var cold = new PowerProvider(coldPdh, () => { });
        cold.Sample(cold.Prepare(true), true, 100, idle, discharge, false);
        Thread.Sleep(1100);
        var quiet = cold.Sample(cold.Prepare(true), true, 101, idle, discharge, false);
        check("power: an idle NVIDIA adapter is not woken for power reading", !quiet.TryGet(out var q) || q.Parts.All(part => part.Source != PowerResolver.GpuSource));
    }
}
