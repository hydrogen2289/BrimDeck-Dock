using BrimDeck.Core;

// Multi-GPU identity across restarts, removal/reconnect, legacy key migration, sleeping/no-reading adapters, and DXGI backoff (#83).
internal static class GpuIdentityTests
{
    private const uint Nvidia = 0x10DE, Rtx4060 = 0x2882, Subsystem = 0x16F310DE;

    public static void Run(Action<string, bool> check)
    {
        Keys(check);
        RestartsAndRemoval(check);
        Migration(check);
        SettingsChoice(check);
        WithoutReadings(check);
        Descriptions(check);
    }

    private static GpuAdapter Card(ulong luid, string? location) => new(luid, "NVIDIA GeForce RTX 4060", Nvidia, Rtx4060, Subsystem, 8UL << 30, GpuKind.Discrete) { Location = location };

    private static List<GpuSample> Samples(params GpuAdapter[] adapters)
    {
        var keyed = GpuReadings.Keyed(adapters).ToDictionary(adapter => adapter.Luid);
        var totals = adapters.ToDictionary(adapter => adapter.Luid, _ => new GpuTotals());
        return GpuReadings.Samples(totals, keyed, described: true, "none");
    }
    private static string? LocationOf(IReadOnlyList<GpuSample> gpus, string key, string? name) => GpuChoice.Saved(gpus, key, name) is { } gpu
        ? gpu.Key[(gpu.Key.IndexOf('@') + 1)..] : null;

    // #83 review: disconnected card must not match twin card in settings list; monitor falls back to auto.
    private static void SettingsChoice(Action<string, bool> check)
    {
        var both = Samples(Card(0x1000, "1:0.0"), Card(0x2000, "2:0.0"));
        string chosen = both.Single(gpu => gpu.Key.EndsWith("@1:0.0")).Key;
        var left = Samples(Card(0x2000, "2:0.0"));
        check("GPU identity: disconnected card is not matched to twin in settings, monitor falls back to auto, and connected card matches",
            GpuChoice.Find(left.Select(gpu => (gpu.Key, gpu.LegacyKey, gpu.Name, gpu.Luid)).ToList(), option => option, chosen, "NVIDIA GeForce RTX 4060") == -1
            && GpuChoice.Resolve(left, chosen, "NVIDIA GeForce RTX 4060", 0, out bool automatic)?.Luid == 0x2000 && automatic
            && GpuChoice.Find(both.Select(gpu => (gpu.Key, gpu.LegacyKey, gpu.Name, gpu.Luid)).ToList(), option => option, chosen, "NVIDIA GeForce RTX 4060") is var at and >= 0 && both[at].Key == chosen);
    }

    // #83 review: sleeping card without readings stays listed and selectable while auto prefers a card with readings.
    private static void WithoutReadings(Action<string, bool> check)
    {
        var cards = new[] { Card(0x1000, "1:0.0"), Card(0x2000, "2:0.0") with { Name = "Intel UHD Graphics", VendorId = 0x8086, DeviceId = 0x9A49, DedicatedTotal = 128UL << 20, Kind = GpuKind.Integrated } };
        var keyed = GpuReadings.Keyed(cards).ToDictionary(adapter => adapter.Luid);
        var gpus = GpuReadings.Samples(new Dictionary<ulong, GpuTotals> { [0x2000] = new GpuTotals() }, keyed, described: true, "none");
        string asleep = gpus.Single(gpu => gpu.Luid == 0x1000).Key;
        var none = GpuReadings.Samples(new Dictionary<ulong, GpuTotals>(), keyed, described: true, "none");
        check("GPU identity: sleeping card is marked NoReadings, auto prefers active card, explicit choice stays on sleeping card, and all-unreadable still picks one",
            gpus.Count == 2 && gpus.Single(gpu => gpu.Luid == 0x1000).NoReadings && !gpus.Single(gpu => gpu.Luid == 0x2000).NoReadings
            && GpuChoice.Auto(gpus, 0)?.Luid == 0x2000
            && GpuChoice.Resolve(gpus, asleep, "NVIDIA GeForce RTX 4060", 0, out bool automatic)?.Luid == 0x1000 && !automatic
            && none.Count == 2 && GpuChoice.Auto(none, 0) is not null);
    }

    private static void Keys(Action<string, bool> check)
    {
        var gpus = Samples(Card(0x1000, "1:0.0"), Card(0x2000, "2:0.0"));
        var without = Samples(Card(0x1000, null), Card(0x2000, null));
        check("GPU identity: PCI location keys distinguish twin cards alongside legacy keys and validate PCI bounds",
            gpus.Select(gpu => gpu.Key).OrderBy(key => key).SequenceEqual(["10DE:2882:16F310DE@1:0.0", "10DE:2882:16F310DE@2:0.0"])
            && gpus.Select(gpu => gpu.LegacyKey).OrderBy(key => key).SequenceEqual(["10DE:2882:16F310DE", "10DE:2882:16F310DE#2"])
            && without.Select(gpu => gpu.Key).OrderBy(key => key).SequenceEqual(["10DE:2882:16F310DE", "10DE:2882:16F310DE#2"])
            && GpuReadings.Location(1, 0, 0) == "1:0.0" && GpuReadings.Location(0, 2, 1) == "0:2.1"
            && GpuReadings.Location(uint.MaxValue, 0xFFFF, 0xFFFF) is null && GpuReadings.Location(0, 32, 0) is null && GpuReadings.Location(0, 0, 8) is null);
    }

    private static void RestartsAndRemoval(Action<string, bool> check)
    {
        string chosen = "10DE:2882:16F310DE@2:0.0";
        bool restarts = new[] { (0x9000UL, 0x8000UL), (0x0100UL, 0x0200UL) }.All(pair =>
        {
            var after = Samples(Card(pair.Item1, "2:0.0"), Card(pair.Item2, "1:0.0"));
            return LocationOf(after, chosen, "NVIDIA GeForce RTX 4060") == "2:0.0"
                && GpuChoice.Resolve(after, chosen, "NVIDIA GeForce RTX 4060", 0, out bool automatic, out var upgrade)?.Luid == pair.Item1 && !automatic && upgrade is null;
        });
        var otherRemoved = Samples(Card(0x2000, "2:0.0"));
        var chosenRemoved = Samples(Card(0x1000, "1:0.0"));
        var reconnected = Samples(Card(0x1000, "1:0.0"), Card(0x5555, "2:0.0"));
        var moved = Samples(Card(0x1000, "1:0.0"), Card(0x5555, "3:0.0"));
        var movedAlone = Samples(Card(0x5555, "3:0.0"));
        var newDriver = Samples(Card(0x5555, "2:0.0") with { DeviceId = 0x2883 });
        check("GPU identity: survives restarts/LUID changes/reconnection, rejects twin or moved-slot card, and upgrades key on driver DeviceId change",
            restarts && LocationOf(otherRemoved, chosen, "NVIDIA GeForce RTX 4060") == "2:0.0"
            && GpuChoice.Saved(chosenRemoved, chosen, "NVIDIA GeForce RTX 4060") is null
            && GpuChoice.Resolve(chosenRemoved, chosen, "NVIDIA GeForce RTX 4060", 0, out bool autoRemoved, out var upRemoved)?.Luid == 0x1000 && autoRemoved && upRemoved is null
            && GpuChoice.Saved(reconnected, chosen, null)?.Luid == 0x5555
            && GpuChoice.Saved(moved, chosen, "NVIDIA GeForce RTX 4060") is null
            && GpuChoice.Resolve(movedAlone, chosen, "NVIDIA GeForce RTX 4060", 0, out bool autoMoved, out var upMoved)?.Luid == 0x5555 && autoMoved && upMoved is null
            && GpuChoice.Resolve(newDriver, chosen, "NVIDIA GeForce RTX 4060", 0, out _, out var newKey)?.Luid == 0x5555 && newKey == "10DE:2883:16F310DE@2:0.0");
    }

    private static void Migration(Action<string, bool> check)
    {
        var gpus = Samples(Card(0x1000, "1:0.0"), Card(0x2000, "2:0.0"));
        var found = GpuChoice.Resolve(gpus, "10DE:2882:16F310DE#2", "NVIDIA GeForce RTX 4060", 0, out bool automatic, out var upgrade);
        var again = GpuChoice.Resolve(gpus, upgrade, "NVIDIA GeForce RTX 4060", 0, out _, out var none);
        var one = Samples(Card(0x1000, "1:0.0"));
        check("GPU identity: legacy #2, single-card, and LUID keys upgrade once to @location keys",
            found?.Luid == 0x2000 && !automatic && upgrade == "10DE:2882:16F310DE@2:0.0" && again?.Luid == 0x2000 && none is null
            && GpuChoice.Resolve(one, "10DE:2882:16F310DE", null, 0, out _, out var single)?.Luid == 0x1000 && single == "10DE:2882:16F310DE@1:0.0"
            && GpuChoice.Resolve(one, GpuReadings.LuidText(0x1000), null, 0, out _, out var fromLuid)?.Luid == 0x1000 && fromLuid == "10DE:2882:16F310DE@1:0.0");
    }

    private static void Descriptions(Action<string, bool> check)
    {
        var a = Card(0x1000, "1:0.0"); var b = Card(0x2000, "2:0.0");
        IReadOnlyDictionary<ulong, GpuAdapter> Of(params GpuAdapter[] adapters) => GpuReadings.Keyed(adapters).ToDictionary(adapter => adapter.Luid);
        double clock = 0;
        var descriptions = new GpuDescriptions(() => clock < 20 ? (Of(a), true, false) : (Of(a, b), true, true), clock);
        ulong[] both = [0x1000, 0x2000];
        int seconds = 0;
        while (!descriptions.For(both, clock).ContainsKey(0x2000) && seconds < 120) { clock += 1; seconds++; }
        var flaky = new GpuDescriptions(() => clock < 1000 ? (Of(a, b), true, true) : (Of(a), true, false), 0);
        clock = 1000;
        check("GPU descriptions: late card recovers with bounded reads and transient miss retains cached description",
            seconds is >= 20 and <= 20 + (int)GpuDescriptions.FirstPause * 4 && descriptions.Reads <= 6
            && flaky.For([0x1000, 0x2000, 0x3000], clock).ContainsKey(0x2000));

        clock = 0;
        var npu = new GpuDescriptions(() => (Of(a), true, true), clock);
        for (int i = 0; i < 3600; i++) { npu.For([0x1000, 0x9999], clock); clock += 1; }
        clock = 0;
        var late = new GpuDescriptions(() => clock < 30 ? (new Dictionary<ulong, GpuAdapter>(), false, false) : (Of(a, b), true, true), clock);
        int waited = 0;
        while (!late.Described && waited < 300) { late.For(both, clock); clock += 1; waited++; }
        check("GPU descriptions: non-DXGI devices back off and initial DXGI failure recovers when available",
            npu.Reads is > 3 and < 20 && late.Described && waited <= 30 + 40 && late.Adapters.Count == 2);
    }
}
