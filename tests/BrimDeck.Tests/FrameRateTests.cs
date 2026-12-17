using BrimDeck.Core;

// The foreground program's frame rate reading: table/presets, figures, settings round-trip, strip admission, colors and layout.
static class FrameRateTests
{
    private const CompactMonitorItems Frames = CompactMonitorItems.Frames;

    public static void Run(Action<string, bool> check)
    {
        Table(check);
        Admission(check);
        Colors(check);
        Layout(check);
    }

    private static void Layout(Action<string, bool> check)
    {
        check("Frames show only when enabled and the page has enough room",
            MonitorLayout.For(700, 400, true, 2, 1, frames: true).FrameLine
            && !MonitorLayout.For(700, 400, true, 2, 1, frames: false).FrameLine
            && !MonitorLayout.For(480, 120, false, 2, 1, frames: true).FrameLine);
    }

    private static void Table(Action<string, bool> check)
    {
        var table = CompactMonitor.Normalize(null);
        bool hiddenLast = table[^1].Item == Frames && !table[^1].Visible;

        var full = CompactMonitor.Normalize(null);
        full.First(reading => reading.Item == Frames).Figures = [];
        CompactMonitor.Apply(full, CompactMonitorMode.Full);
        bool fullShowsIcon = full.First(reading => reading.Item == Frames) is { Visible: true } shownFrames
            && CompactFrames.Shows(shownFrames, CompactFrames.Icon) && CompactMonitor.Preset(full) == CompactMonitorMode.Full;
        full.First(reading => reading.Item == Frames).Figures = [];
        bool brokenPreset = CompactMonitor.Preset(full) is null;
        CompactMonitor.Apply(full, CompactMonitorMode.Brief);
        check("Frame rate: hidden last by default; Full enables it with icon, Brief hides it",
            hiddenLast && fullShowsIcon && brokenPreset && !full.First(reading => reading.Item == Frames).Visible);

        var plain = CompactMonitor.Normalize(null).First(reading => reading.Item == Frames);
        var parts = CompactMonitor.Normalize([new CompactReading { Item = Frames, Figures = [" name ", "Icon", "Usage", "Icon"] }]).First(reading => reading.Item == Frames);
        var bare = CompactMonitor.Normalize([new CompactReading { Item = Frames, Figures = [] }]).First(reading => reading.Item == Frames);
        check("Frame rate: defaults to icon, normalizes legacy/unknown figure names, and respects explicit empty choice",
            CompactFrames.Of(plain).SequenceEqual([CompactFrames.Icon]) && parts.Figures is ["Icon"]
            && bare.Figures is [] && !CompactFrames.Shows(bare, CompactFrames.Icon));

        var settings = new DeckSettings { MonitorFrames = true };
        settings.CompactReadings.First(reading => reading.Item == Frames).Visible = true;
        settings.CompactReadings.First(reading => reading.Item == Frames).Figures = [];
        var folder = Path.Combine(Path.GetTempPath(), "BrimDeck-Tests-frames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        DeckSettings copy;
        try { new SettingsStore(folder).Save(settings); copy = new SettingsStore(folder).Load(); }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        var kept = copy.CompactReadings.First(reading => reading.Item == Frames);
        var width = CompactMonitor.Widths(CompactMonitorItems.None, 16, _ => 0, 16, 40, 30, frames: 47);
        check("Frame rate: settings round-trip and width/fit priority",
            kept.Visible && kept.Figures is [] && copy.MonitorFrames && (CompactMonitor.Shown(copy.CompactReadings) & Frames) != 0
            && width(Frames) == 47 && CompactMonitor.Fit(CompactMonitorItems.Cpu | Frames, width, 6, 16 + 6 + 47 - 1) == CompactMonitorItems.Cpu);
    }

    private static void Admission(Action<string, bool> check)
    {
        var all = CompactMonitor.Normalize(null);
        foreach (var reading in all) reading.Visible = reading.Item == Frames;
        var admission = new StripAdmission();
        check("Frame rate: waits hidden while unknown and stops awaiting once confirmed None",
            (admission.Hidden & Frames) != 0 && admission.Awaits(all, null, SensorStates.Unknown)
            && !admission.Awaits(all, null, SensorStates.Unknown with { Frames = SensorState.None }));

        var none = MonitorSnapshot.Empty(4, "t");
        var (waiting, _) = admission.Update(none, all, SensorStates.Unknown with { Frames = SensorState.Found });
        var (hidden, arriving) = admission.Update(none with { Frames = new FrameSample(0, "Explorer") }, all, SensorStates.Unknown with { Frames = SensorState.Found });
        var (stays, _) = admission.Update(none, all, SensorStates.Unknown with { Frames = SensorState.Found });
        var (gone, _) = admission.Update(null, all, SensorStates.Unknown with { Frames = SensorState.None });
        check("Frame rate: joins on 0 fps figure, survives transient misses, and leaves when sensor becomes None",
            (waiting & Frames) != 0 && (hidden & Frames) == 0 && arriving == Frames && (stays & Frames) == 0 && (gone & Frames) != 0);
    }

    private static void Colors(Action<string, bool> check)
    {
        var sea = MonitorColors.For(MonitorPalette.Sea);
        var custom = new MonitorCustomColors { Base = MonitorPalette.Sea };
        custom.Set(MonitorRole.Frames, "#123456");
        check("Frame rate: defaults to GPU color and supports custom override",
            sea[MonitorRole.Frames] == sea.Gpu && custom.Changed && custom.Over(sea)[MonitorRole.Frames] == "#123456" && custom.Over(sea).Gpu == sea.Gpu);
    }
}
