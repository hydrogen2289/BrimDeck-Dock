using System.Text.Json;
using BrimDeck.Core;

internal static class UsageLogTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        var now = DateTimeOffset.Now;
        var codexRoot = Path.Combine(root, "codex"); var sessions = Path.Combine(codexRoot, "sessions"); Directory.CreateDirectory(sessions);
        string Event(DateTimeOffset timestamp, long total, long input, long cache, long output) => JsonSerializer.Serialize(new
        {
            timestamp, type = "event_msg", payload = new { type = "token_count", info = new
            { total_token_usage = new { total_tokens = total }, last_token_usage = new { input_tokens = input, cached_input_tokens = cache, cache_write_input_tokens = 10, output_tokens = output, reasoning_output_tokens = 5 } },
            rate_limits = new { limit_id = "codex", primary = new { used_percent = 10, window_minutes = 10080, resets_at = now.AddDays(1).ToUnixTimeSeconds() } } }
        });
        var first2 = Event(now.AddMinutes(-5), 120, 100, 80, 20);
        var duplicate = Event(now.AddMinutes(-4), 120, 100, 80, 20);
        var second = Event(now.AddMinutes(-3), 250, 110, 90, 20);
        string context = """{"type":"turn_context","payload":{"model":"gpt-6-astra"}}""";
        var quotaOnly = JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-4), type = "event_msg", payload = new { type = "token_count", info = (object?)null } });
        File.WriteAllLines(Path.Combine(sessions, "session.jsonl"), [context, first2, duplicate, quotaOnly, duplicate, second, "{\"type\":\"token_count\",broken"]);
        File.WriteAllLines(Path.Combine(sessions, "fork.jsonl"), [context, first2]);
        var logs = new LogReader();
        var parsed = logs.Read(ProviderId.Codex, codexRoot, now);
        check("Codex logs deduplicate snapshots/forks across quota-only events, keep disjoint tokens & model, and report malformed lines",
            parsed.Entries.Count == 2 && parsed.Entries.Sum(x => x.Output) == 40 && parsed.Entries.Sum(x => x.Total) == 270
            && parsed.Entries.All(x => x.Model == "gpt-6-astra") && !parsed.UsageComplete
            && logs.Read(ProviderId.Codex, codexRoot, now).Entries.Count == 2);

        var older = Event(now.AddDays(-45), 90, 30, 10, 5);
        var oldFile = Path.Combine(sessions, "older.jsonl");
        File.WriteAllLines(oldFile, [context, older]);
        File.SetLastWriteTimeUtc(oldFile, now.AddDays(-45).UtcDateTime);
        bool skippedOld = logs.Read(ProviderId.Codex, codexRoot, now).Entries.Count == 2;
        bool customOld = logs.Read(ProviderId.Codex, codexRoot, now, now.LocalDateTime.Date.AddDays(-60)).Entries.Count == 3;
        File.AppendAllText(Path.Combine(sessions, "fork.jsonl"), Event(now.AddDays(-40), 80, 25, 10, 5) + Environment.NewLine);
        _ = logs.Read(ProviderId.Codex, codexRoot, now);
        bool reparsedEarlier = logs.Read(ProviderId.Codex, codexRoot, now, now.LocalDateTime.Date.AddDays(-60)).Entries.Count == 4;
        File.AppendAllText(Path.Combine(sessions, "session.jsonl"), Event(now.AddMinutes(-1), 370, 100, 80, 20) + Environment.NewLine);
        check("LogReader honors 30-day cutoff, custom earlier dates (including cached files), and invalidates cache on append",
            skippedOld && customOld && reparsedEarlier && logs.Read(ProviderId.Codex, codexRoot, now).Entries.Count == 3);

        var before = logs.Read(ProviderId.Codex, codexRoot, now);
        File.AppendAllLines(Path.Combine(sessions, "session.jsonl"), [context, quotaOnly]);
        check("quota-only writes reuse the merged token history", ReferenceEquals(before.Entries, logs.Read(ProviderId.Codex, codexRoot, now).Entries));
        var recent = Event(now.AddSeconds(-5), 500, 100, 50, 40);
        File.AppendAllLines(Path.Combine(sessions, "session.jsonl"), [recent]);
        File.AppendAllLines(Path.Combine(sessions, "fork.jsonl"), [recent, Event(now.AddSeconds(-8), 450, 110, 80, 35)]);
        var tail = logs.Read(ProviderId.Codex, codexRoot, now);
        check("merged tail preserves published lists, deduplicates forks and orders concurrent appends",
            before.Entries.Count == 3 && tail.Entries.Count == 5 && tail.Entries[^2].Output == 35 && tail.Entries[^1].Output == 40);
        File.AppendAllLines(Path.Combine(sessions, "fork.jsonl"), [second, Event(now.AddSeconds(5), 600, 200, 20, 60)]);
        check("late duplicates and future records fall back to a complete merge",
            logs.Read(ProviderId.Codex, codexRoot, now).Entries.Count == 5 && logs.Read(ProviderId.Codex, codexRoot, now.AddSeconds(6)).Entries.Count == 6);

        var claudeRoot = Path.Combine(root, "claude"); var projects = Path.Combine(claudeRoot, "projects"); Directory.CreateDirectory(projects);
        string ClaudeEvent(long output) => JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-1), type = "assistant", message = new { id = "same-message", model = "claude-sonnet-4-6", usage = new { input_tokens = 100, cache_read_input_tokens = 200, cache_creation_input_tokens = 30, cache_creation = new { ephemeral_1h_input_tokens = 10 }, output_tokens = output } } });
        File.WriteAllLines(Path.Combine(projects, "session.jsonl"), [ClaudeEvent(10), ClaudeEvent(40)]);
        var claude = logs.Read(ProviderId.Claude, claudeRoot, now);
        check("Claude streamed messages deduplicate to final counts and separate 1h cache writes",
            claude.Entries.Count == 1 && claude.Entries.Single() is { Total: 370, CacheWrite: 20, CacheWriteHour: 10 });

        // Oversized line boundaries: over-limit counted once when complete, non-usage dropped quietly, split "usage" key, exact limit.
        string Padded(string id, int padding) => JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-1), type = "assistant", pad = new string('x', padding),
            message = new { id, model = "claude-sonnet-4-6", usage = new { input_tokens = 1, output_tokens = 1 } } });
        var longRoot = Path.Combine(root, "long-lines"); var longProjects = Path.Combine(longRoot, "projects"); Directory.CreateDirectory(longProjects);
        var longFile = Path.Combine(longProjects, "session.jsonl");
        File.WriteAllLines(longFile, [Padded("before", 10), Padded("too-long", 20_000), Padded("after", 10)]);
        var smallReader = new LogReader(4096);
        var skippedRead = smallReader.Read(ProviderId.Claude, longRoot, now);
        File.AppendAllText(longFile, Padded("unfinished", 20_000)[..15_000]);
        var unfinished = smallReader.Read(ProviderId.Claude, longRoot, now);
        File.AppendAllText(longFile, Padded("unfinished", 20_000)[15_000..] + "\n" + Padded("last", 10) + "\n");
        var finished = smallReader.Read(ProviderId.Claude, longRoot, now);
        File.WriteAllLines(Path.Combine(longProjects, "large.jsonl"), [Padded("large", 3_000_000)]);
        check("Oversized usage lines skip cleanly, count once when complete, and lines under default limit read whole",
            skippedRead.Entries.Select(e => e.Key).SequenceEqual(["claude:before", "claude:after"]) && skippedRead.UsageNote.Contains("1 处记录未能读取")
            && unfinished.Entries.Count == 2 && unfinished.UsageNote.Contains("1 处记录未能读取")
            && finished.Entries.Count == 3 && finished.Entries.Any(e => e.Key == "claude:last") && finished.UsageNote.Contains("2 处记录未能读取")
            && new LogReader().Read(ProviderId.Claude, longRoot, now).Entries.Any(e => e.Key == "claude:large"));

        // The overflow buffer is shared by files, but only bytes read from this file belong to its line.
        var otherFile = Path.Combine(longProjects, "other.jsonl");
        File.WriteAllText(otherFile, Padded("other", 200_000) + "\n" + Padded("pending", 150_000));
        var shared = new LogReader();
        var firstPass = shared.Read(ProviderId.Claude, longRoot, now);
        File.AppendAllText(otherFile, "\n");
        var secondPass = shared.Read(ProviderId.Claude, longRoot, now);
        check("Large lines in separate logs keep their own bytes and resume only once at the last newline",
            firstPass.Entries.Any(e => e.Key == "claude:large") && firstPass.Entries.Any(e => e.Key == "claude:other")
            && firstPass.Entries.All(e => e.Key != "claude:pending")
            && secondPass.Entries.Count(e => e.Key == "claude:pending") == 1 && secondPass.UsageComplete);

        var quietRoot = Path.Combine(root, "quiet-lines"); Directory.CreateDirectory(Path.Combine(quietRoot, "projects"));
        File.WriteAllLines(Path.Combine(quietRoot, "projects", "session.jsonl"),
            [Padded("q1", 10), JsonSerializer.Serialize(new { type = "user", content = new string('x', 20_000) }), Padded("q2", 10)]);
        var quiet = new LogReader(4096).Read(ProviderId.Claude, quietRoot, now);
        // "usage" split across 4096-byte boundary.
        File.WriteAllLines(Path.Combine(quietRoot, "projects", "session.jsonl"),
            ["{\"p\":\"" + new string('x', 4084) + "\",\"usage\":1,\"q\":\"" + new string('y', 10_000) + "\"}"]);
        var split = new LogReader(4096).Read(ProviderId.Claude, quietRoot, now);
        string near = Padded("near", 4_700), over = Padded("over", 5_900);
        File.WriteAllLines(Path.Combine(quietRoot, "projects", "session.jsonl"), [near, over]);
        var exact = new LogReader(5000).Read(ProviderId.Claude, quietRoot, now);
        check("Oversized non-usage lines drop quietly, split usage keys are detected, and exact line limit is enforced",
            quiet.Entries.Count == 2 && quiet.UsageComplete
            && !split.UsageComplete
            && near.Length < 5000 && over.Length is > 5000 and < 8192 && exact.Entries.Select(e => e.Key).SequenceEqual(["claude:near"]) && !exact.UsageComplete);

        // WSL home discovery & opt-in reading, plus missing source.
        var wslRoot = Path.Combine(root, "wsl-distribution");
        var wslClaude = Path.Combine(wslRoot, "home", "dev", ".claude"); Directory.CreateDirectory(Path.Combine(wslClaude, "projects"));
        Directory.CreateDirectory(Path.Combine(wslRoot, "home", "dev", ".codex")); Directory.CreateDirectory(Path.Combine(wslRoot, "home", "guest"));
        var wslHomes = WslLocations.Homes("Test", wslRoot);
        File.WriteAllLines(Path.Combine(wslClaude, "projects", "wsl.jsonl"), [JsonSerializer.Serialize(new { timestamp = now.AddMinutes(-2), type = "assistant", message = new { id = "wsl-message", model = "claude-sonnet-4-6", usage = new { input_tokens = 7, output_tokens = 3 } } })]);
        var withWsl = logs.Read(ProviderId.Claude, [wslHomes[0].Claude], now, null, "WSL");
        check("WSL homes filter to Claude/Codex users, read opt-in only, and missing folders stay unavailable",
            wslHomes.Count == 1 && wslHomes[0].Claude == wslClaude && wslHomes[0].Codex.EndsWith(".codex")
            && withWsl.Entries.Count == 1 && withWsl.Entries.Single().Total == 10 && withWsl.UsageNote.StartsWith("WSL")
            && logs.Read(ProviderId.Claude, claudeRoot, now).Entries.Count == 1
            && !logs.Read(ProviderId.Claude, Path.Combine(root, "missing"), now).UsageAvailable);

        FutureClockRecords(root, check);
    }

    // Future-timestamped records defer until their clock time arrives (merged from LogClockTests).
    private static void FutureClockRecords(string root, Action<string, bool> check)
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        var start = new DateTimeOffset(now.Date.AddDays(-29));
        Func<DateTimeOffset, string, int, string> claude = (time, id, output) => JsonSerializer.Serialize(new { type = "assistant", timestamp = time, requestId = id,
            message = new { id, model = "claude-opus-5-5", usage = new { input_tokens = 10, output_tokens = output } } }) + "\n";
        Func<DateTimeOffset, string, int, string> kimi = (time, id, output) => JsonSerializer.Serialize(new { type = "usage.record", agentId = id, model = "kimi-code/k3.1-pro", usageScope = "turn",
            usage = new { inputOther = 10, output, inputCacheRead = 0, inputCacheCreation = 0 }, time = time.ToUnixTimeMilliseconds() }) + "\n";
        Func<DateTimeOffset, string, int, string> dsh = (time, id, output) => JsonSerializer.Serialize(new { type = "assistant/message", time = time.ToUnixTimeMilliseconds(), data = new {
            message = new { id, source = new { model = "deepseek-flash" } }, usage = new { inputTokens = 10, outputTokens = output, cacheReadTokens = 0, cacheWriteTokens = 0 } } }) + "\n";
        var logs = new LogReader();
        var kimiLogs = new KimiSessions();
        var dshLogs = new DshSessions();
        Func<string, DateTimeOffset, List<TokenEntry>> readClaude = (home, at) => logs.Read(ProviderId.Claude, home, at).Entries;
        (string Name, string File, Func<DateTimeOffset, string, int, string> Line, Func<string, DateTimeOffset, List<TokenEntry>> Read)[] sources =
        [
            ("Claude", Path.Combine("projects", "p", "session.jsonl"), claude, readClaude),
            ("Kimi", Path.Combine("sessions", "w", "s", "agents", "main", "wire.jsonl"), kimi,
                (home, at) => { var s = new ProviderSnapshot(ProviderId.Kimi); kimiLogs.Read(s, home, start, at); return s.Entries; }),
            ("DSH", Path.Combine("sessions", "p", "s", "session.v1.jsonl"), dsh,
                (home, at) => { var s = new ProviderSnapshot(ProviderId.Dsh); dshLogs.Read(s, home, start, at); return s.Entries; }),
        ];
        bool allDeferred = true;
        foreach (var (name, path, line, read) in sources)
        {
            var home = Path.Combine(root, "log-clock-" + name);
            var file = Path.Combine(home, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, line(now.AddMinutes(-9), "a", 5) + line(now.AddSeconds(2), "b", 5) + line(now.AddSeconds(60), "c", 5) + line(now.AddYears(50), "d", 5));
            var first = read(home, now);
            bool sameBeforeDue = first.Count == 1 && ReferenceEquals(first, read(home, now.AddSeconds(1)));
            bool joinedWhenDue = read(home, now.AddSeconds(2)).Count == 2 && read(home, now.AddSeconds(61)).Count == 3;
            var kept = read(home, now.AddSeconds(120));
            allDeferred &= sameBeforeDue && joinedWhenDue
                && kept.Count == 3 && !kept.Exists(entry => entry.Time > now.AddSeconds(120)) && ReferenceEquals(kept, read(home, now.AddSeconds(180)));
        }
        check("Claude/Kimi/DSH defer future-timestamped records until due without re-merging far-future lines", allDeferred);

        var replyHome = Path.Combine(root, "log-clock-reply");
        var reply = Path.Combine(replyHome, "projects", "p", "session.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(reply)!);
        File.WriteAllText(reply, claude(now.AddMinutes(-1), "r", 5));
        bool counted = readClaude(replyHome, now) is [{ Output: 5 }];
        File.AppendAllText(reply, claude(now.AddSeconds(2), "r", 50));
        readClaude(replyHome, now);
        check("Claude streamed reply whose fuller line is ahead of read updates once its time arrives",
            counted && readClaude(replyHome, now.AddSeconds(3)) is [{ Output: 50 }]);
    }
}
