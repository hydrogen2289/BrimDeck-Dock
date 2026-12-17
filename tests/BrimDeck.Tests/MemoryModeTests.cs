using System.Text.Json;
using BrimDeck.Core;

// The three memory modes (MemoryPlan) and the switch they replaced (SettingsMigrations.MemoryModeFromSwitch).
internal static class MemoryModeTests
{
    public static void Run(Action<string, bool> check)
    {
        check("Memory modes: a new file takes the balanced mode", new DeckSettings().MemoryMode == MemoryMode.Balanced
            && SettingsMigrations.Read("""{"AppVersion":"1.3.0"}""").MemoryMode == MemoryMode.Balanced);
        check("Memory modes: freeing memory when idle becomes the saver mode",
            SettingsMigrations.Read("""{"AppVersion":"1.3.0","TrimMemoryWhenIdle":true}""").MemoryMode == MemoryMode.Saver
            && SettingsMigrations.Read("""{"AppVersion":"1.2.5","TrimMemoryWhenIdle":true}""").MemoryMode == MemoryMode.Saver);
        check("Memory modes: the switch turned off becomes the balanced mode",
            SettingsMigrations.Read("""{"AppVersion":"1.3.0","TrimMemoryWhenIdle":false}""").MemoryMode == MemoryMode.Balanced);
        check("Memory modes: a saved mode wins over the old switch written beside it",
            SettingsMigrations.Read("""{"AppVersion":"1.3.0","TrimMemoryWhenIdle":true,"MemoryMode":2}""").MemoryMode == MemoryMode.Smooth);
        check("Memory modes: an unknown mode falls back to balanced",
            SettingsMigrations.Read("""{"AppVersion":"1.3.0","MemoryMode":9}""").MemoryMode == MemoryMode.Balanced);

        var smooth = new DeckSettings { MemoryMode = MemoryMode.Smooth };
        var written = JsonSerializer.Serialize(smooth);
        var again = SettingsMigrations.Read(written);
        check("Memory modes: the mode is saved, and the old switch written to match it for older versions",
            again.MemoryMode == MemoryMode.Smooth && written.Contains("\"TrimMemoryWhenIdle\":false")
            && JsonSerializer.Serialize(new DeckSettings { MemoryMode = MemoryMode.Saver }).Contains("\"TrimMemoryWhenIdle\":true"));

        var (saver, balanced, fluent) = (MemoryPlan.For(MemoryMode.Saver), MemoryPlan.For(MemoryMode.Balanced), MemoryPlan.For(MemoryMode.Smooth));
        check("Memory modes: Saver/Balanced trim on idle and scale linger/release/cache aggressiveness across modes",
            saver.TrimWhenIdle && balanced.TrimWhenIdle && !fluent.TrimWhenIdle
            && saver.TrimAfter < balanced.TrimAfter && saver.TrimEvery < balanced.TrimEvery
            && saver.ReadingsLinger < balanced.ReadingsLinger && balanced.ReadingsLinger < fluent.ReadingsLinger && fluent.ReadingsLinger <= TimeSpan.FromMinutes(1)
            && saver.ReleaseAfter >= TimeSpan.FromSeconds(30) && saver.ReleaseAfter < balanced.ReleaseAfter && balanced.ReleaseAfter < fluent.ReleaseAfter
            && saver.MediaLinger == TimeSpan.Zero && saver.MediaLinger < balanced.MediaLinger && balanced.MediaLinger < fluent.MediaLinger
            && saver.RecentCovers < balanced.RecentCovers && balanced.RecentCovers < fluent.RecentCovers);
        check("Memory modes: only Smooth, which does not trim, checks the heap for unused room while collapsed",
            fluent.TidyEvery is { } tidy && tidy > TimeSpan.Zero && saver.TidyEvery is null && balanced.TidyEvery is null
            && fluent.IdleRelease == TimeSpan.FromMinutes(10) && saver.IdleRelease is null && balanced.IdleRelease is null);

        // TrimDue schedule: initial startup trim in all modes, smooth stops after, quiet stretch after use, periodic repeat when idle.
        var used = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        check("Memory modes: initial startup trim runs once in every mode and Smooth stops trimming afterward",
            saver.TrimDue(used, null) == used + saver.TrimAfter && balanced.TrimDue(used, null) == used + MemoryPlan.OwedAfter
            && fluent.TrimDue(used, null) == used + MemoryPlan.OwedAfter && saver.TrimAfter < MemoryPlan.OwedAfter && MemoryPlan.OwedAfter < balanced.TrimAfter
            && fluent.TrimDue(used, used) is null && fluent.TrimDue(used.AddHours(1), used) is null);
        check("Memory modes: TrimDue waits the quiet stretch after use and repeats every period while idle",
            balanced.TrimDue(used, used.AddHours(-1)) == used + balanced.TrimAfter && saver.TrimDue(used, used.AddHours(-1)) == used + saver.TrimAfter
            && balanced.TrimDue(used, used.AddMinutes(4)) == used.AddMinutes(4) + balanced.TrimEvery
            && saver.TrimDue(used, used.AddMinutes(4)) == used.AddMinutes(4) + saver.TrimEvery
            && balanced.TrimDue(used.AddMinutes(13), used.AddMinutes(4)) == used.AddMinutes(13) + balanced.TrimAfter);
        check("Memory modes: the clean-up times stay as measured (45 s / 2 min, 3 min / 5 min, heap check 3 min above 12 MB, owed 1 min)",
            saver.TrimAfter == TimeSpan.FromSeconds(45) && saver.TrimEvery == TimeSpan.FromMinutes(2)
            && balanced.TrimAfter == TimeSpan.FromMinutes(3) && balanced.TrimEvery == TimeSpan.FromMinutes(5)
            && fluent.TidyEvery == TimeSpan.FromMinutes(3) && MemoryPlan.TidyAbove == 12L << 20 && MemoryPlan.OwedAfter == TimeSpan.FromMinutes(1));

        // The unseen state (the display off or the session locked): nothing scheduled while it lasts, the repeat counted from the return.
        var never = DateTime.MinValue;
        var trimmed = used.AddMinutes(4);
        check("Memory modes: while the screen is seen, NextTrim is TrimDue in every mode",
            new[] { saver, balanced, fluent }.All(plan =>
                plan.NextTrim(used, null, never, unseen: false) == plan.TrimDue(used, null)
                && plan.NextTrim(used, trimmed, never, unseen: false) == plan.TrimDue(used, trimmed)));
        check("Memory modes: while the screen is unseen no clean-up is scheduled, owed or repeated, in any mode",
            new[] { saver, balanced, fluent }.All(plan =>
                plan.NextTrim(used, null, never, unseen: true) is null && plan.NextTrim(used, trimmed, never, unseen: true) is null));
        var back = trimmed.AddMinutes(30);
        check("Memory modes: back from unseen, the repeat counts TrimEvery from the return, and an owed clean-up is not held back",
            saver.NextTrim(used, trimmed, back, unseen: false) == back + saver.TrimEvery
            && balanced.NextTrim(used, trimmed, back, unseen: false) == back + balanced.TrimEvery
            && balanced.NextTrim(back.AddMinutes(4), trimmed, back, unseen: false) == back.AddMinutes(4) + balanced.TrimAfter
            && saver.NextTrim(used, null, back, unseen: false) == used + saver.TrimAfter
            && fluent.NextTrim(used, trimmed, back, unseen: false) is null);
        var released = used.AddMinutes(10);
        check("Memory modes: going unseen releases once, not again after a return with nothing used since",
            MemoryPlan.ReleasesWhenUnseen(used, null, null)
            && MemoryPlan.ReleasesWhenUnseen(used, trimmed, null)
            && MemoryPlan.ReleasesWhenUnseen(used, trimmed, released)
            && !MemoryPlan.ReleasesWhenUnseen(used, released, released)
            && MemoryPlan.ReleasesWhenUnseen(released.AddMinutes(1), released, released)
            && MemoryPlan.ReleasesWhenUnseen(used, released.AddMinutes(2), released));

        check("Memory modes: Saver polls collapsed row every 2s, drops monitor extras, and Smooth enables caches/warm-up",
            saver.ReadingSeconds(pageOpen: false) == 2 && saver.ReadingSeconds(pageOpen: true) == 1
            && balanced.ReadingSeconds(pageOpen: false) == 1 && balanced.ReadingSeconds(pageOpen: true) == 1
            && fluent.ReadingSeconds(pageOpen: false) == 1 && fluent.ReadingSeconds(pageOpen: true) == 1
            && !saver.LingerExtras && balanced.LingerExtras && fluent.LingerExtras && saver.PointerFarMilliseconds > balanced.PointerFarMilliseconds
            && fluent.KeepCaches && fluent.WarmAtStart && !balanced.KeepCaches && !balanced.WarmAtStart
            && !saver.KeepCaches && !saver.WarmAtStart);

        // The motion: Balanced draws what the app drew before the modes set it, Saver no more and Smooth no less.
        check("Memory modes: Balanced keeps the motion the app had (lyric 30/60, bars 15/30, glides 30, 3 laps, spinner 30, smoothing 10)",
            balanced is { RowKaraokeFrames: 30, PageKaraokeFrames: 60, RowBarsFrames: 15, PageBarsFrames: 30, GlideFrames: 30, ScrollLaps: 3,
                CarouselGlides: true, AgentFrames: 30, Smoothing: CompactSmoothing.Ten, CollapsedSeconds: 1 });
        check("Memory modes: Saver and Smooth take the chosen motion",
            saver is { RowKaraokeFrames: 15, PageKaraokeFrames: 30, RowBarsFrames: 15, PageBarsFrames: 15, GlideFrames: 30, ScrollLaps: 1,
                CarouselGlides: false, AgentFrames: 15, Smoothing: CompactSmoothing.Off, CollapsedSeconds: 2 }
            && fluent is { RowKaraokeFrames: 60, PageKaraokeFrames: 60, RowBarsFrames: 30, PageBarsFrames: 60, GlideFrames: 60, ScrollLaps: 3,
                CarouselGlides: true, AgentFrames: 60, Smoothing: CompactSmoothing.Thirty, CollapsedSeconds: 1 });
        static int[] Rates(MemoryPlan plan) => [plan.RowKaraokeFrames, plan.PageKaraokeFrames, plan.RowBarsFrames, plan.PageBarsFrames, plan.GlideFrames, plan.AgentFrames, (int)plan.Smoothing];
        int[] slow = Rates(saver), middle = Rates(balanced), fast = Rates(fluent);
        check("Memory modes: no frame rate of Saver is above Balanced's, nor of Balanced above Smooth's",
            Enumerable.Range(0, middle.Length).All(i => slow[i] <= middle[i] && middle[i] <= fast[i])
            && saver.ScrollLaps <= balanced.ScrollLaps && balanced.ScrollLaps <= fluent.ScrollLaps
            && saver.CollapsedSeconds >= balanced.CollapsedSeconds && balanced.CollapsedSeconds >= fluent.CollapsedSeconds);
        check("Memory modes: every row clock rate is 60 or a whole fraction of it, so the steps share frames",
            new[] { saver, balanced, fluent }.SelectMany(Rates).Where(rate => rate > 0).All(rate => 60 % rate == 0));

        // The two settings the mode replaced: a file that still holds them reads as before, with the values left out.
        var old = SettingsMigrations.Read("""{"AppVersion":"1.3.0","MemoryMode":0,"MonitorInterval":2,"CompactSmoothing":30,"MonitorPalette":1}""");
        var profiled = Profiles.With(new DeckSettings(), new System.Text.Json.Nodes.JsonObject { ["CompactSmoothing"] = 0, ["MonitorPalette"] = 1 });
        check("Memory modes: the removed interval and smoothing settings are ignored when read",
            typeof(DeckSettings).GetProperty("MonitorInterval") is null && typeof(DeckSettings).GetProperty("CompactSmoothing") is null
            && old is { MemoryMode: MemoryMode.Saver, MonitorPalette: MonitorPalette.Graphite }
            && !JsonSerializer.Serialize(old).Contains("MonitorInterval") && !JsonSerializer.Serialize(old).Contains("CompactSmoothing")
            && profiled.MonitorPalette == MonitorPalette.Graphite && !Profiles.GlobalKeys.Contains("MonitorInterval"));
    }
}
