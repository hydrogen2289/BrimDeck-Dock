using BrimDeck.Core;

// The collapsed row's deferred admission (StripAdmission) for drives, ring temperatures, drive letters/activity, and easing presence.
static class StripAdmissionTests
{
    private const CompactMonitorItems Cpu = CompactMonitorItems.Cpu, Gpu = CompactMonitorItems.Gpu, Storage_ = CompactMonitorItems.Storage,
        Later = StripAdmission.Later & ~CompactMonitorItems.Power & ~CompactMonitorItems.Charge & ~CompactMonitorItems.Battery & ~CompactMonitorItems.Frames;
    private const CompactMonitorItems EveryReading = CompactMonitor.Every & ~CompactMonitorItems.Power & ~CompactMonitorItems.Charge & ~CompactMonitorItems.Frames & ~CompactMonitor.Traffic;
    private const SensorState Unknown = SensorState.Unknown, Found = SensorState.Found, None = SensorState.None;
    private const string Heat = StripAdmission.Heat;

    public static void Run(Action<string, bool> check)
    {
        FirstLoadAndMissing(check);
        OnlyDrives(check);
        Temperatures_(check);
        Letters(check);
        Activity(check);
        Presence(check);
    }

    private static List<CompactReading> Readings(CompactMonitorItems shown, bool heat = false)
    {
        var readings = CompactMonitor.Normalize(null);
        foreach (var reading in readings)
        {
            reading.Visible = (shown & reading.Item) != 0;
            if (heat && CompactFigures.Has(reading.Item) && reading.Item != Storage_) reading.Figures = [CompactFigures.Usage, CompactFigures.Temperature];
            else if (reading.Item == Storage_) reading.Figures = [CompactFigures.Space];
        }
        return readings;
    }
    private static SensorStates States(SensorState cpu, SensorState gpu, SensorState storage, SensorState disks = Unknown) => new(cpu, gpu, storage, disks);
    private static readonly string Windows = Storage.WindowsLetter?.ToUpperInvariant() ?? "C:";

    private static MonitorSnapshot Snapshot(double? gpuHeat, bool drive) => MonitorSnapshot.Empty(4, "test") with
    {
        Gpu = new GpuSample(.1, Reading<ulong>.Unavailable("")) { Temperature = gpuHeat },
        Storage = drive ? [new StorageDrive(0, "SSD", [new StorageVolume(Windows, "", 100UL << 30, 40UL << 30)])] : []
    };

    private static (int Rebuilds, List<CompactMonitorItems> Arrivals, CompactMonitorItems Hidden) Run(IReadOnlyList<CompactReading> readings,
        IEnumerable<(MonitorSnapshot? Snapshot, SensorStates States)> ticks)
    {
        var admission = new StripAdmission();
        var (built, layout) = (admission.Hidden & Later, admission.Layout);
        int rebuilds = 0; var arrivals = new List<CompactMonitorItems>();
        foreach (var (snapshot, states) in ticks)
        {
            var (all, arriving) = admission.Update(snapshot, readings, states);
            var hidden = all & Later; arriving &= Later;
            if (hidden == built && admission.Layout == layout) continue;
            rebuilds++; arrivals.Add(arriving); (built, layout) = (hidden, admission.Layout);
        }
        return (rebuilds, arrivals, built);
    }

    private static void FirstLoadAndMissing(Action<string, bool> check)
    {
        var readings = Readings(EveryReading);
        var (rebuilds, arrivals, hidden) = Run(readings, [(null, States(Unknown, Unknown, Unknown)), (Snapshot(null, false), States(Unknown, Unknown, Unknown)),
            (Snapshot(null, false), States(None, Found, Unknown)), (Snapshot(null, true), States(None, Found, Found)), (Snapshot(null, true), States(None, Found, Found))]);
        var flicker = Run(readings, [(Snapshot(null, true), States(None, Found, Found)), (Snapshot(null, false), States(None, Found, Found)), (Snapshot(null, true), States(None, Found, Found))]);
        check("Strip admission: drives stay hidden until first figure, join once, and survive transient gaps",
            (new StripAdmission().Hidden & Later) == Later && rebuilds == 1 && arrivals.Single() == Storage_ && hidden == CompactMonitorItems.None
            && flicker.Rebuilds == 1 && (flicker.Hidden & Later) == CompactMonitorItems.None);

        var heated = Readings(EveryReading, heat: true);
        var none = Run(heated, [(null, States(Unknown, Unknown, Unknown)), (Snapshot(null, false), States(None, Unknown, None)), (Snapshot(null, false), States(None, None, None, None))]);
        var lost = Run(heated, [(Snapshot(48, true), States(None, Found, Found)), (Snapshot(null, true), States(None, None, Found))]);
        check("Strip admission: missing sensors never trigger rebuilds and temperatures leave only when confirmed None",
            none.Rebuilds == 0 && (none.Hidden & Later) == Later && lost.Rebuilds == 2 && (lost.Hidden & Later) == CompactMonitorItems.None);
    }

    private static void OnlyDrives(Action<string, bool> check)
    {
        var readings = Readings(Storage_);
        var admission = new StripAdmission();
        bool waitsBefore = (Storage_ & ~admission.Hidden) == CompactMonitorItems.None && admission.Awaits(readings, null, States(Unknown, Unknown, Unknown));
        var (hidden, arriving) = admission.Update(Snapshot(null, true), readings, States(None, None, Found));
        var bare = new StripAdmission();
        bare.Update(Snapshot(null, false), readings, States(None, None, None));
        check("Strip admission (drives only): awaits until first figure or None, joins on arrival, and non-deferred items do not wait",
            waitsBefore && (hidden & Later) == CompactMonitorItems.None && arriving == Storage_
            && !admission.Awaits(readings, Snapshot(null, true), States(None, None, Found))
            && !bare.Awaits(readings, null, States(None, None, None))
            && !new StripAdmission().Awaits(Readings(Cpu | CompactMonitorItems.Memory, heat: true), null, States(Unknown, Unknown, Unknown)));
    }

    private static void Temperatures_(Action<string, bool> check)
    {
        var readings = Readings(Cpu | Gpu, heat: true);
        var admission = new StripAdmission();
        admission.Update(Snapshot(null, false), readings, States(Unknown, Unknown, Unknown));
        string before = admission.Layout;
        bool hiddenFirst = !admission.Shows(Cpu, Heat) && !admission.Shows(Gpu, Heat);
        admission.Update(Snapshot(48, false), readings, States(None, Found, Unknown));
        string joined = admission.Layout;
        bool gpuJoined = admission.Shows(Gpu, Heat) && !admission.Shows(Cpu, Heat) && joined != before;
        admission.Update(Snapshot(null, false), readings, States(None, Found, Unknown));
        check("Ring temperatures: wait for first figure, join on GPU only, and hold place across transient misses",
            hiddenFirst && gpuJoined && admission.Shows(Gpu, Heat) && admission.Layout == joined);

        var usageOnly = Readings(Cpu | Gpu);
        var plain = new StripAdmission();
        plain.Update(Snapshot(48, false), usageOnly, States(None, Found, Unknown));
        bool hiddenWhenUnchosen = !plain.Shows(Gpu, Heat);
        usageOnly.Single(r => r.Item == Gpu).Figures = [CompactFigures.Temperature];
        usageOnly.Single(r => r.Item == Gpu).ShowValue = false;
        plain.Update(Snapshot(48, false), usageOnly, States(None, Found, Unknown));
        check("Ring temperatures: omitted when not chosen or when ShowValue is off", hiddenWhenUnchosen && !plain.Shows(Gpu, Heat));
    }

    private static MonitorSnapshot Drives() => MonitorSnapshot.Empty(4, "test") with
    {
        Storage =
        [
            new StorageDrive(0, "SSD", [new StorageVolume("C:", "", 100UL << 30, 60UL << 30), new StorageVolume("D:", "Data", 100UL << 30, 10UL << 30)])
                { SolidState = true, Temperature = new DiskTemperature("SSD", 41) },
            new StorageDrive(1, "HDD", [new StorageVolume("E:", "", 400UL << 30, 100UL << 30)])
        ]
    };

    private static void Letters(Action<string, bool> check)
    {
        var saved = CompactMonitor.Normalize([new CompactReading { Item = Storage_, Sources = ["e:", "c:"] }]);
        var copied = saved.Single(r => r.Item == Storage_).Copy();
        copied.Sources!.Add("F:");
        check("Letters: default Windows volume, normalization, table persistence, deep copy, and tag",
            CompactSources.Of(new CompactReading { Item = Storage_ }).SequenceEqual([Windows])
            && CompactSources.Normalize(Storage_, ["e:", "CPU", "C:", "e:", null, "x"])!.SequenceEqual(["C:", "E:"])
            && CompactSources.Normalize(Storage_, ["GPU"]) is null && CompactSources.Normalize(Cpu, ["C:"]) is null
            && saved.Single(r => r.Item == Storage_).Sources!.SequenceEqual(["C:", "E:"]) && CompactSources.Tag("D:") == "D");

        var snapshot = Drives();
        var states = States(Found, Found, Found, Found);
        check("Letters: share/free level, space vs activity gauge, DriveOf, and missing-state checks",
            CompactSources.Share("D:", snapshot) is { Share: .9, Level: MemoryLevel.Elevated }
            && CompactSources.Share("D:", snapshot, free: true) is { Share: var left, Level: MemoryLevel.Elevated } && Math.Abs(left - .1) < 1e-9
            && CompactSources.Share("F:", snapshot) is null && CompactSources.Gauge("D:", snapshot, DriveGauge.Space) is { Share: .9 }
            && CompactSources.Gauge("D:", snapshot, DriveGauge.Activity) is null
            && CompactSources.DriveOf("C:", snapshot) == 0 && CompactSources.DriveOf("E:", snapshot) == 1 && CompactSources.DriveOf("F:", snapshot) is null
            && CompactSources.Missing("F:", snapshot, states) && !CompactSources.Missing("E:", snapshot, states)
            && !CompactSources.Missing("F:", snapshot, States(Found, Found, Unknown))
            && CompactSources.GaugeMissing("C:", snapshot, states with { DiskActivity = None }, DriveGauge.Activity)
            && !CompactSources.GaugeMissing("C:", snapshot, states with { DiskActivity = None }, DriveGauge.Space));

        var readings = Readings(Storage_);
        var drives = readings.Single(r => r.Item == Storage_);
        drives.Sources = ["C:", "E:", "D:", "F:"];
        var admission = new StripAdmission();
        admission.Update(snapshot, readings, states);
        bool grouped = admission.Letters(drives).SequenceEqual(["C:", "D:", "E:"]) && admission.DriveOf("D:") == 0 && admission.DriveOf("F:") is null;
        string layout = admission.Layout;
        drives.Gauge = DriveGauge.Activity;
        bool waitsBusy = admission.Letters(drives).Count == 0;
        admission.Update(snapshot, readings, states);
        bool rebuilt = admission.Layout != layout;
        drives.Gauge = DriveGauge.Space;
        drives.Sources = ["F:"];
        check("Letters: groups letters by drive, waits/rebuilds on gauge change, and drops removed letters",
            grouped && waitsBusy && rebuilt && admission.Letters(drives).Count == 0);
    }

    private static void Activity(Action<string, bool> check)
    {
        static MonitorSnapshot Busy(bool read) => Drives() with
        {
            Storage = [.. Drives().Storage.Select(drive => drive with { Activity = read ? new DiskActivity(.3, 2_000_000, 1_000_000) : null }),
                new StorageDrive(-1, "", [new StorageVolume("G:", "", 100UL << 30, 50UL << 30)])]
        };
        var readings = Readings(Storage_);
        var drives = readings.Single(r => r.Item == Storage_);
        drives.Figures = null;
        drives.Sources = ["C:", "D:", "E:", "G:"];
        var found = States(Found, Found, Found, Found) with { DiskActivity = Found };
        var admission = new StripAdmission();
        admission.Update(Busy(false), readings, found);
        bool spaceFirst = !admission.Shows(Storage_, "C:" + StripAdmission.Rates) && admission.Letters(drives).SequenceEqual(["C:", "D:", "E:", "G:"]);
        admission.Update(Busy(true), readings, found);
        check("Drive rates: space boxes show immediately; rates join once per physical drive and never for spanned volumes",
            spaceFirst && admission.Shows(Storage_, "C:" + StripAdmission.Rates) && !admission.Shows(Storage_, "D:" + StripAdmission.Rates)
            && admission.Shows(Storage_, "E:" + StripAdmission.Rates) && !admission.Shows(Storage_, "G:" + StripAdmission.Rates)
            && CompactSources.Activity("D:", Busy(true)) is { Busy: .3 } && CompactSources.Activity("G:", Busy(true)) is null);

        // Regressions: interleaved letters on same disk stay grouped; losing disk identity clears old mapping without harming other disks.
        var volumes = Busy(true).Storage.SelectMany(drive => drive.Volumes).ToDictionary(volume => volume.Letter);
        var interleaved = Busy(true) with { Storage = [new(0, "SSD", [volumes["C:"], volumes["E:"]]), new(1, "HDD", [volumes["D:"]]), new(-1, "", [volumes["G:"]])] };
        admission.Update(interleaved, readings, found);
        bool interleavedOk = admission.LetterGroups(drives).Select(group => string.Join(",", group)).SequenceEqual(["C:,E:", "D:", "G:"]);
        var spanning = Busy(true) with { Storage = [new(-1, "", [volumes["C:"], volumes["G:"]]), new(0, "SSD", [volumes["D:"]]) { Activity = new(.3, 2_000_000, 1_000_000) }] };
        admission.Update(spanning, readings, found);
        check("Drive groups: interleaved disk letters group by first letter and losing disk identity leaves other disks intact",
            interleavedOk && admission.DriveOf("C:") is null && admission.Shows(Storage_, "D:" + StripAdmission.Rates)
            && admission.LetterGroups(drives).Select(group => string.Join(",", group)).SequenceEqual(["C:", "D:", "G:"]));

        drives.Gauge = DriveGauge.Activity;
        var busy = new StripAdmission();
        busy.Update(Busy(false), readings, found);
        bool awaitsBusy = busy.Letters(drives).Count == 0 && busy.Awaits(readings, Busy(false), found);
        busy.Update(Busy(true), readings, found);
        bool busyShown = busy.Shows(Storage_, "C:" + StripAdmission.Busy) && busy.Shows(Storage_, "D:" + StripAdmission.Busy) && !busy.Shows(Storage_, "D:")
            && busy.Letters(drives).SequenceEqual(["C:", "D:", "E:"]);
        var missing = States(Found, Found, Found, Found) with { DiskActivity = None };
        var none = new StripAdmission();
        none.Update(Busy(false), readings, missing);
        bool noneStopped = none.Letters(drives).Count == 0 && !none.Awaits(readings, Busy(false), missing);
        drives.Gauge = DriveGauge.Space;
        var spaces = new StripAdmission();
        spaces.Update(Busy(false), readings, missing);
        check("Busy boxes: wait for counters, show per non-spanned letter, stop awaiting when None, while space boxes still show",
            awaitsBusy && busyShown && noneStopped
            && spaces.Letters(drives).Count == 4 && !spaces.Shows(Storage_, "C:" + StripAdmission.Rates));
    }

    private static void Presence(Action<string, bool> check)
    {
        var shown = Cpu | CompactMonitorItems.Memory;
        var presence = new StripPresence();
        presence.Set(shown, shown, motion: true);
        double now = Eased.Now;
        bool initial = presence.At(Cpu, now) == 1 && !presence.Moving(now) && presence.At(Storage_, now) == 0;
        presence.Arrive(Storage_);
        bool moving = presence.Set(shown | Storage_, shown | Storage_, motion: true);
        now = Eased.Now;
        bool easing = moving && presence.At(Storage_, now) < .5 && presence.Moving(now) && presence.At(Cpu, now) == 1
            && presence.At(Storage_, now + Eased.Seconds * 2) == 1;
        presence.Set(shown | Storage_, shown | Storage_, motion: true);
        check("Strip presence: arriving reading eases in once and reaches 1 without restarting on later arranges",
            initial && easing && presence.At(Storage_, Eased.Now + Eased.Seconds * 2) == 1);

        var chosen = new StripPresence(); chosen.Set(shown, shown, motion: true); chosen.Set(shown | Storage_, shown | Storage_, motion: true);
        var still = new StripPresence(); still.Set(shown, shown, motion: false); still.Arrive(Storage_); still.Set(shown | Storage_, shown | Storage_, motion: false);
        var crowded = new StripPresence(); crowded.Set(shown, shown, motion: true); crowded.Arrive(Storage_); crowded.Set(shown | Storage_, shown, motion: true);
        check("Strip presence: settings-chosen or motion-off items appear immediately, and crowded arrivals stay hidden",
            chosen.At(Storage_, Eased.Now) == 1 && !chosen.Moving(Eased.Now)
            && still.At(Storage_, Eased.Now) == 1 && !still.Moving(Eased.Now)
            && crowded.At(Storage_, Eased.Now + Eased.Seconds * 2) == 0);
    }
}
