using BrimDeck.Core;

internal static class OffPeakTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        check("OffPeakPeriod parses colon/full-width/4-digit/hour forms, rejects invalid times, and formats HH:mm",
            OffPeakPeriod.TryParse("8:30", out int a) && a == 510 && OffPeakPeriod.TryParse("08：30", out int b) && b == 510
            && OffPeakPeriod.TryParse("0830", out int c) && c == 510 && OffPeakPeriod.TryParse(" 23 ", out int d) && d == 23 * 60
            && !OffPeakPeriod.TryParse("24:00", out _) && !OffPeakPeriod.TryParse("8:60", out _) && !OffPeakPeriod.TryParse("", out _)
            && OffPeakPeriod.Format(65) == "01:05" && OffPeakPeriod.Format(23 * 60 + 59) == "23:59");

        var day = new DateTime(2026, 10, 27);
        var morning = new OffPeakPeriod { Start = 30, End = 8 * 60 + 30 };
        var night = new OffPeakPeriod { Start = 22 * 60, End = 6 * 60 };
        check("OffPeakPeriod handles half-open ranges, midnight wrap, and whole-day equal bounds",
            morning.Contains(day.AddMinutes(30)) && !morning.Contains(day.AddMinutes(8 * 60 + 30)) && !morning.Contains(day.AddMinutes(29))
            && night.Contains(day.AddHours(23)) && night.Contains(day.AddHours(2)) && !night.Contains(day.AddHours(6))
            && new OffPeakPeriod { Start = 720, End = 720 }.Contains(day.AddHours(1)));

        var entry = new AppEntry { QuotaSource = ProviderId.Codex, OffPeak = [morning, night] };
        var joined = new AppEntry { QuotaSource = ProviderId.Codex, OffPeak = [new OffPeakPeriod { Start = 0, End = 120 }, new OffPeakPeriod { Start = 60, End = 180 }] };
        check("IsOffPeak and NextOffPeakChange merge adjacent/overlapping periods and return null for empty or whole-day",
            entry.IsOffPeak(day.AddHours(3)) && !entry.IsOffPeak(day.AddHours(12))
            && entry.NextOffPeakChange(day.AddHours(3)) == day.AddMinutes(8 * 60 + 30)
            && entry.NextOffPeakChange(day.AddHours(12)) == day.AddHours(22)
            && entry.NextOffPeakChange(day.AddHours(23)) == day.AddDays(1).AddMinutes(8 * 60 + 30)
            && joined.NextOffPeakChange(day.AddMinutes(30)) == day.AddHours(3)
            && new AppEntry().NextOffPeakChange(day) is null
            && new AppEntry { OffPeak = [new OffPeakPeriod { Start = 720, End = 720 }] }.NextOffPeakChange(day) is null);

        var copy = entry.Copy(); copy.OffPeak[0].Start = 0; copy.OffPeak.Add(new OffPeakPeriod());
        var levels = new AppEntry { QuotaSource = ProviderId.Codex, OffPeakWarningColor = "123abc", OffPeakCriticalColor = "nope" };
        levels.Normalize();
        check("Off-peak periods isolate Copy and normalize valid/invalid colors",
            entry.OffPeak.Count == 2 && entry.OffPeak[0].Start == 30 && levels.OffPeakWarningColor == "#123ABC" && levels.OffPeakCriticalColor == "");

        var store = new SettingsStore(Path.Combine(root, "off-peak"), "0.1.0");
        var settings = new DeckSettings();
        var first = settings.Apps[0];
        first.OffPeak = [new OffPeakPeriod { Start = 22 * 60, End = 6 * 60 }]; first.OffPeakColor = "7fd1c4";
        store.Save(settings);
        var loaded = store.Load().Entry(first.InstanceId)!;
        var old = SettingsMigrations.Read("""{"AppVersion":"0.1.0","Apps":[{"QuotaSource":"Codex","OffPeak":null},{"QuotaSource":"Claude","OffPeak":[{"Start":-5,"End":5000}]}]}""", new Version(0, 1, 0), out _);
        check("Off-peak settings round-trip and safely clamp null or out-of-range migrated files",
            loaded.OffPeak.Count == 1 && loaded.OffPeak[0].Start == 22 * 60 && loaded.OffPeak[0].End == 6 * 60 && loaded.OffPeakColor == "#7FD1C4"
            && old.Apps[0].OffPeak.Count == 0 && old.Apps[1].OffPeak[0].Start == 0 && old.Apps[1].OffPeak[0].End == OffPeakPeriod.Day - 1);
    }
}
