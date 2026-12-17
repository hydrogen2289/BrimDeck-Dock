using System.Security.Principal;
using BrimDeck.Core;
using BrimDeck.Native;

// Hardware temperature smoke checks (read-only): ACPI thermal zones, GPU adapter temperatures, and fixed drives / NVMe health log.
internal static class TemperatureChecks
{
    public static void Run(Action<string, bool> check)
    {
        bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        Console.WriteLine($"Temperatures read {(elevated ? "with" : "without")} administrator rights.");
        Zones(check);
        using var pdh = new PdhQuery();
        Adapters(pdh, check);
        Drives(check);
    }

    private static void Zones(Action<string, bool> check)
    {
        using var pdh = new PdhQuery();
        var zones = new ThermalZones(pdh, () => { });
        bool unknownBefore = zones.State == SensorState.Unknown;
        var cpu = zones.Sample(true, 0);
        Thread.Sleep(1100);
        cpu = zones.Sample(true, 1) ?? cpu;
        Console.WriteLine(cpu is { } zone ? $"  CPU {zone.Celsius:0.0} °C from {zone.Zone}" : $"  CPU: no ACPI thermal zone ({zones.State})");
        check("thermal zones: starts Unknown, reports plausible temperature or non-Found state, and removes counters when unwanted",
            unknownBefore && (cpu is null ? zones.State != SensorState.Found : Temperatures.Plausible(cpu.Value.Celsius) is not null && zones.State == SensorState.Found)
            && zones.Sample(false, 3) is null && pdh.Read(@"\Thermal Zone Information(*)\Temperature").Count == 0);
    }

    private static void Adapters(PdhQuery pdh, Action<string, bool> check)
    {
        const string Memory = @"\GPU Adapter Memory(*)\Dedicated Usage";
        pdh.Add(Memory); pdh.Collect();
        var keys = pdh.Read(Memory).Select(item => item.Instance).Select(instance => instance.IndexOf("_phys", StringComparison.Ordinal) is var end and > 0 ? instance[..end] : instance)
            .Where(key => AdapterLuid.Parse(key) is not null).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        using var temperatures = new GpuTemperatures(() => { });
        var names = keys.ToDictionary(key => key, key => key, StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        bool perAdapterOk = true;
        foreach (var key in keys)
        {
            var first = temperatures.Read(key, key, 0);
            var soon = temperatures.Read(key, key, 1);
            Console.WriteLine(first is { } celsius ? $"  GPU {key}: {celsius:0.0} °C" : $"  GPU {key}: no temperature");
            perAdapterOk &= (first is null || Temperatures.Plausible(first.Value) is not null) && (first is not null || soon is null);
            if (first is not null) found.Add(key);
        }
        bool fallbackOk = true;
        if (keys.Count > 0)
        {
            var readings = keys.Select(shown => temperatures.ReadFor(shown, keys, names, 2)).ToList();
            fallbackOk &= found.Count == 0
                ? readings.All(reading => reading is null) && temperatures.State != SensorState.Found
                : readings.All(reading => reading is { } r && found.Contains(r.Adapter)) && temperatures.State == SensorState.Found;
            var without = keys.Except(found).ToList();
            if (found.Count > 0 && without.Count > 0)
                fallbackOk &= without.All(shown => temperatures.ReadFor(shown, keys, names, 3)?.Adapter == temperatures.ReadFor(without[0], keys, names, 3)?.Adapter);
            // Powered-down discrete adapters are never queried for another adapter's sake.
            fallbackOk &= without.All(w => temperatures.ReadFor(w, [w], names, 10) is null);
        }
        check("graphics adapters: plausible readings, backoff on missing sensors, sticky fallback, idle isolation, and unknown-key rejection",
            perAdapterOk && fallbackOk
            && temperatures.Read("luid_0x7FFFFFFF_0x7FFFFFFF", "unknown", 0) is null && temperatures.Read("not an adapter", "unknown", 0) is null);
        Console.WriteLine($"  {keys.Count} adapter(s) listed, {found.Count} with a temperature");
    }

    private static void Drives(Action<string, bool> check)
    {
        var volumes = StorageReader.Volumes();
        foreach (var (volume, disk) in volumes)
            Console.WriteLine($"  Volume {volume.Letter} \"{volume.Label}\": {volume.Used / 1073741824d:0.0} / {volume.Total / 1073741824d:0.0} GB on drive {disk?.ToString() ?? "?"}");
        check("volumes: each fixed volume has valid letter and free <= total",
            volumes.All(item => item.Volume.Letter.EndsWith(':') && item.Volume.Total > 0 && item.Volume.Free <= item.Volume.Total));

        var reader = new StorageReader();
        bool asyncFirst = reader.Drives == SensorState.Unknown && reader.Temperatures == SensorState.Unknown && reader.Count == -1 && reader.Sample(0, true).Count == 0;
        reader.Pending.Wait();
        var drives = reader.Sample(1, true);
        foreach (var drive in drives)
            Console.WriteLine($"  Drive {drive.Number} {drive.Model}: {drive.Letters}, {drive.Used / 1073741824d:0.0} / {drive.Total / 1073741824d:0.0} GB"
                + (drive.Temperature is { } heat ? $", {heat.Celsius:0} °C" : ", no temperature"));
        var placed = volumes.Where(item => item.Disk is not null && item.Volume.Total >= Storage.SmallestVolume).ToList();
        check("drives: async first sample, accurate physical grouping/order, size floor, and Windows drive inclusion",
            asyncFirst && reader.Count == drives.Count && reader.Drives == (drives.Count > 0 ? SensorState.Found : SensorState.None)
            && drives.SelectMany(d => d.Volumes).Select(v => v.Letter).Distinct(StringComparer.OrdinalIgnoreCase).Count() == drives.Sum(d => d.Volumes.Count)
            && drives.All(d => d.Volumes.Select(v => v.Letter).SequenceEqual(d.Volumes.Select(v => v.Letter).Order(StringComparer.OrdinalIgnoreCase)))
            && drives.All(d => d.Number < 0 || d.Volumes.All(v => placed.Any(p => p.Volume.Letter == v.Letter && p.Disk == d.Number)))
            && drives.SelectMany(d => d.Volumes).All(v => v.Total >= Storage.SmallestVolume)
            && (drives.Count == 0 || Storage.System(drives, Storage.WindowsLetter)?.Volumes.Any(v => v.Letter.Equals(Storage.WindowsLetter, StringComparison.OrdinalIgnoreCase)) == true));

        // Regression #151: NVMe health log fallback agrees with temperature property where both exist.
        bool healthAgree = drives.Where(d => d.Number >= 0 && d.Temperature is not null).All(d =>
        {
            var logged = StorageReader.HealthLog(d.Number);
            Console.WriteLine($"  Drive {d.Number} health log: {logged?.ToString("0") ?? "none"} °C");
            return logged is not { } c || Math.Abs(c - d.Temperature!.Celsius) <= 3;
        });
        check("drives: temperatures plausible/ordered, NVMe health log agrees, and state reflects findings",
            drives.All(d => d.Temperature is not { } h || Temperatures.Plausible(h.Celsius) is not null && h.Number == d.Number && (h.Warning is not { } w || h.Critical is not { } c || w <= c))
            && healthAgree && reader.Temperatures == (drives.Any(d => d.Temperature is not null) ? SensorState.Found : SensorState.None));

        bool plainOff = reader.Sample(2, false) is var plain && plain.Count == drives.Count && plain.All(d => d.Temperature is null);
        bool staleDropped = reader.Sample(1e9, true).All(d => d.Temperature is null);
        reader.Pending.Wait();
        reader.Rest();
        bool pausedKept = reader.Sample(3, true).Count == drives.Count;
        reader.Pending.Wait();
        bool resumed = reader.Sample(4, true).Count == drives.Count;
        var early = new StorageReader(); early.Start(true); early.Start(true); early.Pending.Wait();
        check("drives: temperature toggle, stale expiry, Rest/resume lifecycle, and deduplicated early Start",
            plainOff && staleDropped && pausedKept && resumed && early.Sample(0, true).Count == drives.Count);
    }
}
