using System.Text.Json;
using BrimDeck.Core;

// The graphics memory figure of the collapsed row's GPU (CompactFigures.Vram): choices, settings/presets, share, admission, and speech.
static class VramFigureTests
{
    private const CompactMonitorItems Cpu = CompactMonitorItems.Cpu, Gpu = CompactMonitorItems.Gpu, Storage_ = CompactMonitorItems.Storage;
    private const string Usage = CompactFigures.Usage, Temperature = CompactFigures.Temperature, Vram = CompactFigures.Vram;

    public static void Run(Action<string, bool> check)
    {
        ChoiceAndSaved(check);
        Share(check);
        Admission(check);
        Speech(check);
    }

    private static void ChoiceAndSaved(Action<string, bool> check)
    {
        var only = new CompactReading { Item = Gpu, Figures = [Vram] };
        check("VRAM figure: offered only on GPU, normalized in order, dropped on CPU/storage, and off by default",
            CompactFigures.Offered(Gpu).SequenceEqual([Usage, Vram, Temperature]) && !CompactFigures.Offered(Cpu).Contains(Vram) && !CompactFigures.Offered(Storage_).Contains(Vram)
            && CompactFigures.Normalize(Gpu, ["temperature", "vram", "Usage", "VRAM", "x", null])!.SequenceEqual([Usage, Vram, Temperature])
            && CompactFigures.Normalize(Cpu, ["VRAM"]) is null && CompactFigures.Normalize(Cpu, ["VRAM", "Temperature"])!.SequenceEqual([Temperature])
            && !CompactFigures.Shows(new CompactReading { Item = Gpu }, Vram) && CompactFigures.Shows(only, Vram) && !CompactFigures.Shows(only, Usage));

        var old = SettingsMigrations.Read("""{"AppVersion":"1.3.1","CompactReadings":[{"Item":8,"Figures":["Temperature","Usage"],"FiguresInLine":true},{"Item":2,"Figures":["Temperature"]}]}""");
        var gpu = old.CompactReadings.Single(r => r.Item == Gpu);
        var settings = SettingsMigrations.Read("""{"AppVersion":"1.3.1"}""");
        settings.CompactReadings.Single(r => r.Item == Gpu).Figures = [Vram, Usage];
        settings.CompactReadings.Single(r => r.Item == Cpu).Figures = [Vram];
        var again = SettingsMigrations.Read(JsonSerializer.Serialize(settings));
        var table = CompactMonitor.Normalize(null);
        CompactMonitor.Apply(table, CompactMonitorMode.Full);
        bool fullWithoutVram = CompactMonitor.Preset(table) == CompactMonitorMode.Full && !CompactFigures.Shows(table.Single(r => r.Item == Gpu), Vram);
        table.Single(r => r.Item == Gpu).Figures = [Usage, Vram];
        bool customWithVram = CompactMonitor.Preset(table) is null;
        CompactMonitor.Apply(table, CompactMonitorMode.Full);
        check("VRAM figure: pre-VRAM tables stay intact, choice round-trips on GPU only, and Full excludes/resets VRAM",
            gpu.Figures!.SequenceEqual([Usage, Temperature]) && gpu.FiguresInLine && !CompactFigures.Shows(gpu, Vram)
            && again.CompactReadings.Single(r => r.Item == Gpu).Figures!.SequenceEqual([Usage, Vram])
            && again.CompactReadings.Single(r => r.Item == Cpu).Figures is null
            && fullWithoutVram && customWithVram && table.Single(r => r.Item == Gpu).Figures!.SequenceEqual([Usage, Temperature]));
    }

    private static MonitorSnapshot Snapshot(ulong? used, ulong? total, bool noReadings = false) => MonitorSnapshot.Empty(4, "test") with
    {
        Gpu = new GpuSample(.1, used is { } bytes ? bytes : Reading<ulong>.Unavailable("")) { DedicatedTotal = total, NoReadings = noReadings }
    };

    private static void Share(Action<string, bool> check)
    {
        check("VRAM share: computes dedicated share/level on GPU and returns null when missing, asleep, zero-total, or non-GPU",
            CompactFigures.Memory(Gpu, Snapshot(2, 8)) is { Share: .25, Level: MemoryLevel.Normal }
            && CompactFigures.Memory(Gpu, Snapshot(8, 8)) is { Share: 1 } full && full.Level == ReadingLevels.OfShare(1) && full.Level != MemoryLevel.Normal
            && CompactFigures.Memory(Gpu, null) is null && CompactFigures.Memory(Gpu, MonitorSnapshot.Empty(4, "waiting")) is null
            && CompactFigures.Memory(Gpu, Snapshot(null, 8)) is null && CompactFigures.Memory(Gpu, Snapshot(2, null)) is null
            && CompactFigures.Memory(Gpu, Snapshot(2, 0)) is null && CompactFigures.Memory(Gpu, Snapshot(2, 8, noReadings: true)) is null
            && CompactFigures.Memory(Cpu, Snapshot(2, 8)) is null);
    }

    private static List<CompactReading> Readings(string[]? figures, bool value = true)
    {
        var readings = CompactMonitor.Normalize(null);
        foreach (var reading in readings)
        {
            reading.Visible = reading.Item == Gpu;
            if (reading.Item == Gpu) { reading.Figures = figures is null ? null : [.. figures]; reading.ShowValue = value; }
        }
        return readings;
    }
    private static SensorStates States(SensorState gpu) => new(SensorState.None, gpu, SensorState.Unknown, SensorState.Unknown);

    private static void Admission(Action<string, bool> check)
    {
        var readings = Readings([Usage, Vram]);
        var admission = new StripAdmission();
        admission.Update(MonitorSnapshot.Empty(4, "waiting"), readings, States(SensorState.Unknown));
        string before = admission.Layout;
        bool waitsFirst = !admission.Shows(Gpu, StripAdmission.VideoMemory);
        admission.Update(Snapshot(2, 8), readings, States(SensorState.Found));
        string joined = admission.Layout;
        bool joins = admission.Shows(Gpu, StripAdmission.VideoMemory) && joined != before && !admission.Shows(Gpu, StripAdmission.Heat);
        admission.Update(Snapshot(null, 8), readings, States(SensorState.Found));
        check("VRAM admission: waits for first figure, joins once, and survives transient misses",
            waitsFirst && joins && admission.Shows(Gpu, StripAdmission.VideoMemory) && admission.Layout == joined);

        // Regression #284: VRAM shows even when GPU temperature sensor is unavailable, stays while asleep, and leaves when adapter lacks dedicated VRAM.
        var noHeat = new StripAdmission();
        noHeat.Update(Snapshot(2, 8), Readings([Usage, Vram, Temperature]), States(SensorState.None));
        bool showsWithoutHeat = noHeat.Shows(Gpu, StripAdmission.VideoMemory) && !noHeat.Shows(Gpu, StripAdmission.Heat);
        noHeat.Update(Snapshot(2, 8, noReadings: true), Readings([Usage, Vram, Temperature]), States(SensorState.None));
        bool keepsWhileAsleep = noHeat.Shows(Gpu, StripAdmission.VideoMemory);
        var gone = new StripAdmission();
        gone.Update(Snapshot(2, 8), readings, States(SensorState.Found));
        gone.Update(Snapshot(null, null), readings, States(SensorState.Found));
        var integrated = new StripAdmission();
        integrated.Update(Snapshot(null, null), readings, States(SensorState.Found));
        check("VRAM admission: independent of GPU temperature, holds while asleep, and absent/removed for adapters without dedicated VRAM",
            showsWithoutHeat && keepsWhileAsleep && !gone.Shows(Gpu, StripAdmission.VideoMemory) && gone.Layout == before
            && !integrated.Shows(Gpu, StripAdmission.VideoMemory) && integrated.Layout == before
            && CompactFigures.MemoryMissing(Snapshot(null, null)) && CompactFigures.MemoryMissing(Snapshot(null, 0))
            && !CompactFigures.MemoryMissing(Snapshot(null, 8)) && !CompactFigures.MemoryMissing(Snapshot(null, 8, noReadings: true))
            && !CompactFigures.MemoryMissing(null));

        var plain = new StripAdmission(); plain.Update(Snapshot(2, 8), Readings(null), States(SensorState.Found));
        var hidden = new StripAdmission(); hidden.Update(Snapshot(2, 8), Readings([Vram], value: false), States(SensorState.Found));
        var cpuOnly = Readings([Usage]); cpuOnly.Single(r => r.Item == Cpu).Figures = [Vram];
        var wrong = new StripAdmission(); wrong.Update(Snapshot(2, 8), cpuOnly, States(SensorState.Found));
        check("VRAM admission: omitted when unchosen, ShowValue is off, or on CPU",
            !plain.Shows(Gpu, StripAdmission.VideoMemory) && !hidden.Shows(Gpu, StripAdmission.VideoMemory) && !wrong.Shows(Cpu, StripAdmission.VideoMemory));
    }

    private static void Speech(Action<string, bool> check)
    {
        check("GPU accessibility includes the memory percentage only when available",
            MonitorSpeech.StripGpu(.12, .18).Contains("18%") && MonitorSpeech.StripGpu(.12, null).Count(c => c == '%') == 1);
    }
}
