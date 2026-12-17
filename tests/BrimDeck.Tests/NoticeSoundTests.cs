using System.Text.Json;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Notice sounds: level/group selection, imported file path safety, pace/settings, and built-in synthesizer integrity.
internal static class NoticeSoundTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        ChoiceAndFiles(check);
        ItemsPaceAndSettings(check);
        BuiltIn(check);
    }

    private static void ChoiceAndFiles(Action<string, bool> check)
    {
        check("Sound choice: resolves level defaults, cross-group fallback, catalog uniqueness, and quadratic gain curve",
            NoticeSounds.Of("ding", NoticeLevel.Plain) == "" && NoticeSounds.Of("marimba", NoticeLevel.Silent) == ""
            && NoticeSounds.Of(null, NoticeLevel.Glow) == NoticeSounds.DefaultShort && NoticeSounds.Of(null, NoticeLevel.Persistent) == NoticeSounds.DefaultLoop
            && NoticeSounds.Of("", NoticeLevel.Glow) == "" && NoticeSounds.Of("ding", NoticeLevel.Glow) == "ding"
            && NoticeSounds.Of("chimes", NoticeLevel.Glow) == NoticeSounds.DefaultShort && NoticeSounds.Of("ding", NoticeLevel.Persistent) == NoticeSounds.DefaultLoop
            && NoticeSounds.BuiltIn.Select(s => s.Id).Distinct().Count() == NoticeSounds.BuiltIn.Count
            && NoticeSounds.Gain(0) == 0 && NoticeSounds.Gain(100) == 1 && Math.Abs(NoticeSounds.Gain(50) - .25) < 1e-9 && NoticeSounds.Gain(400) == 1);

        // Regression 47518f24: imported sounds are isolated by group (flash vs stay) and cross-group refs fall back to default.
        check("Sound files: isolates flash/stay groups and blocks path traversal, ADS, and non-audio extensions",
            NoticeSounds.Imported("file:flash/bell.mp3") == (NoticeSoundKind.Short, "bell.mp3")
            && NoticeSounds.Imported("file:stay/我的 铃声.WAV") == (NoticeSoundKind.Loop, "我的 铃声.WAV")
            && NoticeSounds.Of("file:flash/bell.mp3", NoticeLevel.Glow) == "file:flash/bell.mp3"
            && NoticeSounds.Of("file:stay/bell.mp3", NoticeLevel.Persistent) == "file:stay/bell.mp3"
            && NoticeSounds.Of("file:flash/bell.mp3", NoticeLevel.Persistent) == NoticeSounds.DefaultLoop
            && NoticeSounds.Of("file:stay/bell.mp3", NoticeLevel.Glow) == NoticeSounds.DefaultShort
            && new[] { "file:bell.mp3", "file:other/a.wav", "file:Flash/a.wav", "file:flash/..\\secrets.dat", "file:flash/../a.wav",
                       "file:flash/C:\\a.wav", "file:flash/sub/a.wav", "file:flash/a.exe", "file:flash/a.wav:stream", "file:flash/" + new string('a', 130) + ".wav" }
                .All(sound => NoticeSounds.Imported(sound) is null && NoticeSounds.Of(sound, NoticeLevel.Glow) == NoticeSounds.DefaultShort));

        string folder = Path.Combine(Path.GetTempPath(), "BrimDeck-Sounds-" + Guid.NewGuid().ToString("N"));
        try
        {
            bool none = NoticeSounds.Files(folder).Count == 0;
            Directory.CreateDirectory(folder);
            foreach (var name in new[] { "b.wav", "A.mp3", "notes.txt", "c.flac" }) File.WriteAllBytes(Path.Combine(folder, name), []);
            check("Sound files: generates collision-free safe import names and lists audio files only",
                none && NoticeSounds.Files(folder).SequenceEqual(["A.mp3", "b.wav", "c.flac"])
                && NoticeSounds.ImportName(@"C:\Music\bell.mp3", ["Bell.mp3"]) == "bell (2).mp3"
                && NoticeSounds.SafeFileName(NoticeSounds.ImportName(@"C:\Music\" + new string('长', 200) + ".flac", []))
                && NoticeSounds.SafeFileName(NoticeSounds.ImportName(@"C:\Music\.hidden.wav", [])));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static AttentionItem Item(NoticeLevel level, NoticeOrigin origin = NoticeOrigin.Cli, string? sound = null, AttentionKind kind = AttentionKind.Notice)
        => new() { Lane = "a", Kind = kind, Key = "k", Level = level, Style = kind is AttentionKind.Notice or AttentionKind.Summary ? new NoticeStyle { Sound = sound } : null,
            Payload = kind == AttentionKind.Notice ? new Notice { Origin = origin } : null };

    private static void ItemsPaceAndSettings(Action<string, bool> check)
    {
        var attention = new AttentionCoordinator();
        var started = new List<AttentionItem>();
        for (int i = 0; i < 4; i++)
        {
            var item = new AttentionItem { Lane = "a", Kind = AttentionKind.Notice, Key = "n" + i, Group = "g" + i, Level = NoticeLevel.Glow, Style = new NoticeStyle(), Payload = new Notice { Origin = NoticeOrigin.Cli }, Duration = TimeSpan.FromSeconds(6) };
            foreach (var change in attention.Submit(item, T0.AddSeconds(i * 2))) if (change.Started is { } shown) started.Add(shown);
        }
        // Regression 21f48c42: level 2/3 notices play sounds for all origins including Windows apps; subdued/Track/Plain stay silent.
        check("Sound items: plays for all origins at levels 2/3, silences Plain/Track/subdued, and tracks AttentionCoordinator.Open",
            NoticeSounds.For(Item(NoticeLevel.Glow, sound: "ding")) == "ding" && NoticeSounds.For(Item(NoticeLevel.Plain, sound: "ding")) == ""
            && new[] { NoticeOrigin.Windows, NoticeOrigin.Cli, NoticeOrigin.Wsl, NoticeOrigin.Internal }.All(o => NoticeSounds.For(Item(NoticeLevel.Glow, o)) == NoticeSounds.DefaultShort)
            && NoticeSounds.For(Item(NoticeLevel.Lively, kind: AttentionKind.Track)) == "" && NoticeSounds.For(Item(NoticeLevel.Glow, kind: AttentionKind.Summary)) == NoticeSounds.DefaultShort
            && started.Count == 4 && started[3].Subdued && NoticeSounds.For(started[3]) == ""
            && !attention.Open("b") && attention.SetBusy("b", true, T0) is not null && attention.Open("b"));

        var pace = new NoticeSoundPace();
        var settings = new DeckSettings();
        settings.NoticeStyles.Flash.Sound = "ding"; settings.NoticeStyles.Stay.Sound = "file:alarm.mp3"; settings.NoticeSoundVolume = 250;
        var back = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(settings))!; back.Normalize();
        var old = JsonSerializer.Deserialize<DeckSettings>("""{"NoticeStyles":{"Flash":{"Seconds":9},"Stay":{"Liquid":true}}}""")!; old.Normalize();
        check("Sound pace & settings: deduplicates/throttles/yields to loops and preserves sound settings globally",
            pace.Admit("a", false, T0) && !pace.Admit("a", false, T0) && !pace.Admit("c", false, T0.AddSeconds(0.4)) && pace.Admit("c", false, T0.AddSeconds(1.1))
            && !pace.Admit("d", true, T0.AddSeconds(20)) && pace.Admit("a", false, T0.AddMinutes(2))
            && back.NoticeStyles.Flash.Sound == "ding" && back.NoticeSoundVolume == 100
            && old.NoticeStyles.Flash.Sound is null && old.NoticeSoundVolume == NoticeSounds.DefaultVolume
            && !Profiles.IsProfileKey(nameof(DeckSettings.NoticeSoundVolume)));
    }

    private static void BuiltIn(Action<string, bool> check)
    {
        static float Peak(float[] samples) => samples.Max(Math.Abs);
        static float Step(float[] samples, int ear) { float step = 0; for (int i = ear + 2; i < samples.Length; i += 2) step = Math.Max(step, Math.Abs(samples[i] - samples[i - 2])); return step; }
        var bad = new List<string>();
        foreach (var sound in NoticeSounds.BuiltIn)
        {
            var clip = NoticeSoundSynth.Render(sound.Id);
            var samples = clip.ToArray();
            bool sane = samples.Length > 0 && samples.Length % 2 == 0 && samples.All(float.IsFinite) && Peak(samples) is > .3f and <= .8f;
            if (sound.Kind == NoticeSoundKind.Short)
            {
                bool heard = samples.Count(s => Math.Abs(s) > .01f) > samples.Length / 5;
                if (!(sane && heard && !clip.Loop && clip.Seconds is > .25 and < 1.6 && Math.Abs(samples[0]) < .02f && Math.Abs(samples[^1]) < 1e-4f))
                    bad.Add(sound.Id);
            }
            else
            {
                bool seamless = Math.Abs(samples[0] - samples[^2]) <= Step(samples, 0) && Math.Abs(samples[1] - samples[^1]) <= Step(samples, 1);
                var once = NoticeSoundSynth.Render(sound.Id, once: true);
                var played = once.ToArray();
                if (!(sane && clip.Loop && clip.Seconds is >= 1 and <= 8.01 && seamless && !once.Loop && Math.Abs(played[^1]) < 1e-4f && Peak(played) <= .8f))
                    bad.Add(sound.Id);
            }
        }
        check("Built-in sounds: every short/loop clip synthesizes cleanly, loops seamlessly, and unknown id falls back"
            + (bad.Count > 0 ? " (" + string.Join(", ", bad) + ")" : ""),
            bad.Count == 0
            && NoticeSoundSynth.Render("gone").ToArray().AsSpan().SequenceEqual(NoticeSoundSynth.Render(NoticeSounds.BuiltIn[0].Id).ToArray()));
    }
}
