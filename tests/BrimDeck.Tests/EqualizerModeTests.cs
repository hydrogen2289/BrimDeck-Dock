using System.Text.Json;
using BrimDeck.Core;
using static EqualizerAudio;

// Equalizer settings/migration, Flow mode, Spectrum mode, and live mode switching (EqualizerMode, EqualizerSignal).
internal static class EqualizerModeTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        var store = new SettingsStore(Path.Combine(root, "equalizer-mode"), "0.1.0");
        var saved = store.Load();
        bool fresh = saved.EqualizerMode == EqualizerMode.Flow;
        saved.EqualizerMode = EqualizerMode.Spectrum; store.Save(saved);
        var reread = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        bool number;
        using (var doc = JsonDocument.Parse(File.ReadAllText(store.FilePath))) number = doc.RootElement.GetProperty("EqualizerMode").GetInt32() == 1;
        File.WriteAllText(store.FilePath, """{"AppVersion":"0.1.0","EqualizerMode":7}""");
        var unknown = new SettingsStore(store.DirectoryPath, "0.1.0").Load();
        check("Equalizer mode: defaults to Flow, persists as a number, and falls back on unknown values",
            fresh && number && reread.EqualizerMode == EqualizerMode.Spectrum && unknown.EqualizerMode == EqualizerMode.Flow);

        // Earlier builds kept a separate way and color for the music page; the collapsed equalizer's are kept for both.
        File.WriteAllText(store.FilePath, """{"AppVersion":"1.2.4","EqualizerMode":0,"MusicEqualizerMode":1,"EqualizerColor":2,"MusicPageEqualizerColor":3}""");
        var merged = new SettingsStore(store.DirectoryPath, "1.2.4").Load();
        check("Equalizer mode: legacy music-page mode and color are ignored in favor of the shared settings",
            merged.EqualizerMode == EqualizerMode.Flow && merged.EqualizerColor == ClockColor.Cyan);

        // Switching mode while playing keeps existing bar heights until the next analysis and never rests or jumps.
        {
            const int bars = 5;
            var signal = new EqualizerSignal(Rate); var mode = EqualizerMode.Flow;
            var run = Play(signal, Music, 2.5, bars, mode);
            bool asShown = true, standing = true; double biggestStep = 0, biggestAtSwitch = 0;
            for (int round = 0; round < 4; round++)
            {
                var shown = run[^1].Levels; double clock = run[^1].Time;
                mode = mode == EqualizerMode.Flow ? EqualizerMode.Spectrum : EqualizerMode.Flow;
                var look = new double[bars]; signal.Fill(look, clock, mode);
                asShown &= look.Zip(shown).All(pair => Math.Abs(pair.First - pair.Second) < 1e-9);
                run = Play(signal, Music, .8, bars, mode, clock);
                biggestAtSwitch = Math.Max(biggestAtSwitch, Math.Abs(run[0].Levels.Average() - shown.Average()));
                for (int i = 1; i < run.Count; i++) biggestStep = Math.Max(biggestStep, Math.Abs(run[i].Levels.Average() - run[i - 1].Levels.Average()));
                standing &= run.All(s => s.Levels.Max() > .05);
            }
            check("Equalizer mode: switching between Flow and Spectrum while music plays preserves bars without resting or jumping",
                asShown && standing && biggestStep < .25 && biggestAtSwitch < .35);
        }

        // Flow mode: noise-floor dither, active rise & silence decay, and left-to-right delay propagation.
        var random = new Random(7);
        var dither = Play(new EqualizerSignal(Rate), _ => (float)((random.Next(3) - 1) / 32768d), 4, 5, EqualizerMode.Flow);
        check("Flow: dither from a paused player keeps the bars at the bottom", dither.All(s => s.Levels.All(level => level <= .06)));

        var flowing = new EqualizerSignal(Rate);
        var played = Play(flowing, t => Sine(t, 220, .3) + Hit(t, 60, .5, .7, .08), 4, CompactMusicLayout.MaximumBars, EqualizerMode.Flow);
        double now = played[^1].Time;
        for (int n = 1; n <= 100; n++) flowing.Advance(now + n / 100d);
        var after = new double[1]; flowing.Fill(after, now + 1);
        check("Flow: all bars rise while audio plays and fall when audio stops",
            played[^1].Levels.All(level => level > 0) && played.Max(s => s.Levels[0]) > .2 && after[0] < .05);

        var burst = Play(new EqualizerSignal(Rate), t => t is >= 1 and < 1.2 ? Sine(t, 220, .5) : 0, 3.5, CompactMusicLayout.MaximumBars, EqualizerMode.Flow);
        var peaks = Enumerable.Range(0, CompactMusicLayout.MaximumBars).Select(bar => burst.MaxBy(s => s.Levels[bar]).Time).ToList();
        bool inOrder = peaks.Zip(peaks.Skip(1), (left, right) => right >= left).All(x => x);
        check("Flow: a burst travels from the leftmost bar to the rightmost bar", inOrder && peaks[^1] > peaks[0]);

        // Spectrum mode: frequency separation, bar-count resizing, and stalled capture expiry.
        const int spectrumBars = 8;
        double[] Tone(double hz) => Play(new EqualizerSignal(Rate), t => Sine(t, hz, .5), 1, spectrumBars, EqualizerMode.Spectrum)[^1].Levels;
        var bass = Tone(90); var treble = Tone(7000);
        check("Spectrum: bass and treble tones light opposite halves",
            bass.Max() > 0 && treble.Max() > 0 && Array.IndexOf(bass, bass.Max()) < spectrumBars / 2
            && Array.IndexOf(treble, treble.Max()) >= spectrumBars / 2);

        var spectrum = new EqualizerSignal(Rate);
        var tone = Play(spectrum, t => Sine(t, 440, .5), 1, 5, EqualizerMode.Spectrum);
        var resized = new double[12];
        spectrum.Fill(resized, tone[^1].Time, EqualizerMode.Spectrum);
        var quiet = Play(spectrum, _ => 0, 1.5, resized.Length, EqualizerMode.Spectrum, tone[^1].Time);
        var afterSilence = new double[5];
        spectrum.Fill(afterSilence, quiet[^1].Time, EqualizerMode.Spectrum);
        var stalled = new EqualizerSignal(Rate);
        var last = Play(stalled, t => Sine(t, 440, .5), 1, spectrumBars, EqualizerMode.Spectrum)[^1];
        stalled.Fill(last.Levels, last.Time + 1, EqualizerMode.Spectrum);
        check("Spectrum: resizing keeps live signal, stays silent after quiet, and clears on stalled capture",
            resized.Max() > 0 && afterSilence.All(level => level == 0) && last.Levels.All(level => level == 0));
    }
}
